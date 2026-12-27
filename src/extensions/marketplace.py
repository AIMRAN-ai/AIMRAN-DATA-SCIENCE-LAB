"""Federated, offline-first marketplace discovery for Aimran extensions.

The marketplace is deliberately a catalog aggregator, not an unrestricted
package installer. External registries provide searchable metadata. Executable
installation is enabled only for sources that publish a verified Aimran
artifact (or a local archive handled by the extension registry).
"""

from __future__ import annotations

import json
import os
import tempfile
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterable
from urllib.parse import quote

import httpx

from src.db.sqlite_schema import init_sqlite
from src.extensions.registry import ExtensionOperation, ExtensionRegistry


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


@dataclass(frozen=True)
class MarketplaceSource:
    id: str
    name: str
    kind: str
    url: str
    enabled: bool = True
    trust: str = "external"
    description: str = ""
    last_sync: str | None = None
    last_error: str | None = None

    def as_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class MarketplaceItem:
    source_id: str
    item_id: str
    version: str
    name: str
    description: str
    category: str
    item_kind: str
    publisher: str
    source_url: str | None
    download_url: str | None
    icon_url: str | None
    license: str | None
    trust: str
    installable: bool
    tags: tuple[str, ...] = ()
    metadata: dict[str, Any] | None = None

    def as_dict(self) -> dict[str, Any]:
        value = asdict(self)
        value["tags"] = list(self.tags)
        return value


_BUILTIN_SOURCES: tuple[MarketplaceSource, ...] = (
    MarketplaceSource(
        "aimran",
        "Aimran Marketplace",
        "aimran_index",
        os.getenv("AIMRAN_MARKETPLACE_URL", ""),
        trust="bundled",
        description="Curated, signed Aimran extension bundles.",
    ),
    MarketplaceSource(
        "mcp",
        "Official MCP Registry",
        "mcp_registry",
        "https://registry.modelcontextprotocol.io/v0.1/servers",
        description="Discover AI/MCP servers for aimran-code.",
    ),
    MarketplaceSource(
        "open-vsx",
        "Open VSX",
        "open_vsx",
        "https://open-vsx.org/api/-/search",
        description="Discover compatible editor extensions.",
    ),
    MarketplaceSource(
        "pypi",
        "PyPI",
        "pypi",
        "https://pypi.org/pypi",
        description="Python package metadata for managed environments.",
    ),
    MarketplaceSource(
        "conda",
        "Conda / conda-forge",
        "package_index",
        "https://api.anaconda.org/search",
        description="Scientific Python, R, and native package discovery.",
    ),
    MarketplaceSource(
        "crates",
        "crates.io",
        "crates_io",
        "https://crates.io/api/v1/crates",
        description="Rust crate metadata for the Rust engine.",
    ),
    MarketplaceSource(
        "nuget",
        "NuGet",
        "nuget",
        "https://azuresearch-usnc.nuget.org/query",
        description=".NET package metadata for bridges and services.",
    ),
    MarketplaceSource(
        "huggingface",
        "Hugging Face Hub",
        "huggingface",
        "https://huggingface.co/api/models",
        description="Model and dataset discovery; artifacts stay governed.",
    ),
)


class MarketplaceService:
    """Source registry, cache, search adapters, and verified install bridge."""

    def __init__(
        self,
        db_path: str | Path,
        *,
        extension_registry: ExtensionRegistry | None = None,
        marketplace_url: str = "",
        timeout: float = 12.0,
    ) -> None:
        self.db_path = Path(db_path)
        init_sqlite(self.db_path, wal=True)
        self.timeout = timeout
        self.extension_registry = extension_registry
        self._configured_sources = tuple(
            MarketplaceSource(
                source.id,
                source.name,
                source.kind,
                marketplace_url if source.id == "aimran" and marketplace_url else source.url,
                source.enabled,
                source.trust,
                source.description,
                source.last_sync,
                source.last_error,
            )
            for source in _BUILTIN_SOURCES
        )
        self._ensure_sources()

    def _connect(self):
        import sqlite3

        conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        return conn

    def _ensure_sources(self) -> None:
        conn = self._connect()
        try:
            for source in self._configured_sources:
                conn.execute(
                    """INSERT INTO marketplace_sources
                       (id, name, kind, url, enabled, trust, description)
                       VALUES (?, ?, ?, ?, ?, ?, ?)
                       ON CONFLICT(id) DO UPDATE SET
                         name=excluded.name, kind=excluded.kind, url=excluded.url,
                         description=excluded.description""",
                    (
                        source.id,
                        source.name,
                        source.kind,
                        source.url,
                        int(source.enabled),
                        source.trust,
                        source.description,
                    ),
                )
            conn.commit()
        finally:
            conn.close()

    def sources(self) -> list[MarketplaceSource]:
        conn = self._connect()
        try:
            rows = conn.execute("SELECT * FROM marketplace_sources ORDER BY name").fetchall()
            return [
                MarketplaceSource(
                    id=row["id"],
                    name=row["name"],
                    kind=row["kind"],
                    url=row["url"],
                    enabled=bool(row["enabled"]),
                    trust=row["trust"],
                    description=row["description"],
                    last_sync=row["last_sync"],
                    last_error=row["last_error"],
                )
                for row in rows
            ]
        finally:
            conn.close()

    def set_source_enabled(self, source_id: str, enabled: bool) -> MarketplaceSource:
        conn = self._connect()
        try:
            cursor = conn.execute(
                "UPDATE marketplace_sources SET enabled=?, updated_at=? WHERE id=?",
                (int(enabled), _now(), source_id),
            )
            if cursor.rowcount == 0:
                raise ValueError(f"Marketplace source '{source_id}' not found")
            conn.commit()
        finally:
            conn.close()
        return next(source for source in self.sources() if source.id == source_id)

    def search(
        self,
        query: str = "",
        *,
        source_ids: Iterable[str] | None = None,
        refresh: bool = False,
        limit: int = 50,
    ) -> dict[str, Any]:
        selected = set(source_ids or ())
        sources = [
            source
            for source in self.sources()
            if source.enabled and (not selected or source.id in selected)
        ]
        network_results: list[MarketplaceItem] = []
        errors: dict[str, str] = {}
        if refresh and query.strip():
            for source in sources:
                if not source.url:
                    continue
                try:
                    network_results.extend(self._refresh_source(source, query.strip(), limit))
                except Exception as exc:
                    errors[source.id] = str(exc)
                    self._set_sync_status(source.id, error=str(exc))

        cached = self._cached_search(query, [source.id for source in sources], limit)
        # Network results are cached by the adapters; merge by source/id/version.
        merged: dict[tuple[str, str, str], MarketplaceItem] = {
            (item.source_id, item.item_id, item.version): item for item in cached
        }
        for item in network_results:
            merged[(item.source_id, item.item_id, item.version)] = item
        result = list(merged.values())[: max(1, min(limit, 200))]
        return {
            "query": query,
            "offline": not bool(network_results),
            "refreshed": bool(refresh and query.strip()),
            "sources": [source.as_dict() for source in sources],
            "results": [item.as_dict() for item in result],
            "errors": errors,
        }

    def install(self, source_id: str, item_id: str, version: str = "") -> ExtensionOperation:
        """Install a cached verified Aimran artifact, never a package metadata hit."""
        if self.extension_registry is None:
            raise RuntimeError("Extension registry is not configured")
        item = self._get_item(source_id, item_id, version)
        if item is None:
            raise ValueError("Marketplace item is not cached; refresh the source first")
        if not item.installable or source_id != "aimran" or not item.download_url:
            raise ValueError(
                "This source is metadata-only. Install a verified "
                "Aimran artifact or use the package manager."
            )
        source = next((source for source in self.sources() if source.id == source_id), None)
        if source is None or not source.url:
            raise ValueError("Aimran Marketplace source is not configured")
        allowed_origin = source.url.split("/", 3)[:3]
        download_origin = item.download_url.split("/", 3)[:3]
        if allowed_origin != download_origin:
            raise ValueError("Artifact URL is outside the configured Aimran Marketplace origin")
        with httpx.Client(timeout=self.timeout, follow_redirects=True) as client:
            response = client.get(item.download_url)
            response.raise_for_status()
            with tempfile.NamedTemporaryFile(suffix=".aimran-extension", delete=False) as handle:
                handle.write(response.content)
                archive = handle.name
        try:
            return self.extension_registry.install(archive)
        finally:
            Path(archive).unlink(missing_ok=True)

    def _refresh_source(
        self, source: MarketplaceSource, query: str, limit: int
    ) -> list[MarketplaceItem]:
        items = self._fetch_source(source, query, limit)
        self._store_items(source, items)
        self._set_sync_status(source.id, error=None)
        return items

    def _fetch_source(
        self, source: MarketplaceSource, query: str, limit: int
    ) -> list[MarketplaceItem]:
        with httpx.Client(
            timeout=self.timeout,
            follow_redirects=True,
            headers={"User-Agent": "Aimran-Data-Science-Lab/3.1"},
        ) as client:
            if source.kind == "pypi":
                response = client.get(f"{source.url.rstrip('/')}/{quote(query)}/json")
            elif source.kind == "crates_io":
                response = client.get(f"{source.url.rstrip('/')}/{quote(query)}")
            elif source.kind == "nuget":
                response = client.get(
                    source.url, params={"q": query, "take": limit, "prerelease": "false"}
                )
            elif source.kind == "huggingface":
                response = client.get(source.url, params={"search": query, "limit": limit})
            elif source.kind == "open_vsx":
                response = client.get(source.url, params={"query": query, "size": limit})
            elif source.kind == "conda":
                response = client.get(source.url, params={"q": query, "limit": limit})
            else:
                response = client.get(source.url, params={"q": query, "limit": limit})
            response.raise_for_status()
            payload = response.json()
        return self._normalize(source, payload, limit)

    def _normalize(
        self, source: MarketplaceSource, payload: Any, limit: int
    ) -> list[MarketplaceItem]:
        if source.kind == "pypi":
            info = payload.get("info", {})
            return (
                [
                    self._item(
                        source,
                        info.get("name", ""),
                        info.get("version", ""),
                        info.get("summary", ""),
                        "python-package",
                        info.get("author", ""),
                        info.get("home_page"),
                        tags=["python", "package"],
                        metadata=info,
                    )
                ]
                if info.get("name")
                else []
            )
        if source.kind == "crates_io":
            crate = payload.get("crate", payload)
            return (
                [
                    self._item(
                        source,
                        crate.get("id", crate.get("name", "")),
                        crate.get("max_version", ""),
                        crate.get("description", ""),
                        "rust-package",
                        crate.get("owner_login", ""),
                        f"https://crates.io/crates/{crate.get('id', '')}",
                        tags=["rust", "package"],
                        metadata=crate,
                    )
                ]
                if crate.get("id") or crate.get("name")
                else []
            )
        if source.kind == "nuget":
            return [
                self._item(
                    source,
                    item.get("id", ""),
                    item.get("version", ""),
                    item.get("description", ""),
                    "dotnet-package",
                    (item.get("authors") or ""),
                    item.get("projectUrl"),
                    tags=["dotnet", "package"],
                    metadata=item,
                )
                for item in (payload.get("data") or [])[:limit]
            ]
        if source.kind == "huggingface":
            return [
                self._item(
                    source,
                    item.get("id", ""),
                    str(item.get("lastModified", "")),
                    item.get("pipeline_tag", "") or "Hugging Face model",
                    "model",
                    item.get("library_name", ""),
                    f"https://huggingface.co/{item.get('id', '')}",
                    tags=["model", "huggingface"],
                    metadata=item,
                )
                for item in (payload if isinstance(payload, list) else [])[:limit]
            ]
        if source.kind == "open_vsx":
            values = (
                payload.get("extensions", payload.get("results", []))
                if isinstance(payload, dict)
                else []
            )
            return [
                self._item(
                    source,
                    f"{item.get('namespace', '')}.{item.get('name', '')}",
                    item.get("version", ""),
                    item.get("description", ""),
                    "editor-extension",
                    item.get("namespace", ""),
                    item.get("url"),
                    item.get("downloadUrl"),
                    item.get("files", {}).get("icon", ""),
                    tags=["editor", "open-vsx"],
                    metadata=item,
                )
                for item in values[:limit]
            ]
        if source.kind == "mcp_registry":
            values = (
                payload.get("servers", payload.get("results", []))
                if isinstance(payload, dict)
                else []
            )
            normalized: list[MarketplaceItem] = []
            for item in values[:limit]:
                server = item.get("server", item)
                name = server.get("name", server.get("id", ""))
                normalized.append(
                    self._item(
                        source,
                        name,
                        server.get("version", ""),
                        server.get("description", ""),
                        "mcp-server",
                        server.get("publisher", ""),
                        server.get("websiteUrl"),
                        tags=["mcp", "ai"],
                        metadata=item,
                    )
                )
            return normalized
        values = payload.get(
            "items", payload.get("results", payload if isinstance(payload, list) else [])
        )
        return [
            self._item(
                source,
                item.get("id", item.get("name", "")),
                item.get("version", ""),
                item.get("description", item.get("summary", "")),
                "extension",
                item.get("publisher", item.get("owner", "")),
                item.get("url"),
                item.get("download_url"),
                tags=[source.id],
                metadata=item,
            )
            for item in values[:limit]
            if isinstance(item, dict)
        ]

    @staticmethod
    def _item(
        source: MarketplaceSource,
        item_id: str,
        version: str,
        description: str,
        item_kind: str,
        publisher: str,
        source_url: str | None,
        download_url: str | None = None,
        icon_url: str | None = None,
        *,
        tags: Iterable[str] = (),
        metadata: dict[str, Any] | None = None,
    ) -> MarketplaceItem:
        return MarketplaceItem(
            source.id,
            str(item_id),
            str(version),
            str(item_id),
            str(description or ""),
            "tool",
            item_kind,
            str(publisher or ""),
            source_url,
            download_url,
            icon_url,
            None,
            source.trust,
            source.kind == "aimran_index",
            tuple(tags),
            metadata or {},
        )

    def _store_items(self, source: MarketplaceSource, items: list[MarketplaceItem]) -> None:
        conn = self._connect()
        try:
            for item in items:
                conn.execute(
                    """INSERT INTO marketplace_items
                       (source_id, item_id, version, name, description, category,
                        item_kind, publisher, source_url, download_url, icon_url,
                        license, trust, installable, tags, metadata, indexed_at)
                       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                       ON CONFLICT(source_id, item_id, version) DO UPDATE SET
                         name=excluded.name, description=excluded.description,
                         source_url=excluded.source_url, download_url=excluded.download_url,
                         icon_url=excluded.icon_url, metadata=excluded.metadata,
                         indexed_at=excluded.indexed_at""",
                    (
                        item.source_id,
                        item.item_id,
                        item.version,
                        item.name,
                        item.description,
                        item.category,
                        item.item_kind,
                        item.publisher,
                        item.source_url,
                        item.download_url,
                        item.icon_url,
                        item.license,
                        item.trust,
                        int(item.installable),
                        json.dumps(list(item.tags)),
                        json.dumps(item.metadata or {}),
                        _now(),
                    ),
                )
            conn.commit()
        finally:
            conn.close()

    def _cached_search(
        self, query: str, source_ids: list[str], limit: int
    ) -> list[MarketplaceItem]:
        conn = self._connect()
        try:
            clauses = []
            params: list[Any] = []
            if source_ids:
                clauses.append("source_id IN (" + ",".join("?" for _ in source_ids) + ")")
                params.extend(source_ids)
            if query.strip():
                clauses.append(
                    "(lower(name) LIKE ? OR lower(description) LIKE ? "
                    "OR lower(item_id) LIKE ? OR lower(tags) LIKE ?)"
                )
                needle = f"%{query.lower()}%"
                params.extend([needle] * 4)
            where = " WHERE " + " AND ".join(clauses) if clauses else ""
            rows = conn.execute(
                f"SELECT * FROM marketplace_items{where} ORDER BY indexed_at DESC LIMIT ?",
                [*params, max(1, min(limit, 200))],
            ).fetchall()
            return [self._row_item(row) for row in rows]
        finally:
            conn.close()

    def _get_item(self, source_id: str, item_id: str, version: str) -> MarketplaceItem | None:
        conn = self._connect()
        try:
            row = conn.execute(
                "SELECT * FROM marketplace_items WHERE source_id=? AND item_id=? "
                "AND (?='' OR version=?) ORDER BY indexed_at DESC LIMIT 1",
                (source_id, item_id, version, version),
            ).fetchone()
            return self._row_item(row) if row else None
        finally:
            conn.close()

    @staticmethod
    def _row_item(row) -> MarketplaceItem:
        return MarketplaceItem(
            row["source_id"],
            row["item_id"],
            row["version"],
            row["name"],
            row["description"],
            row["category"],
            row["item_kind"],
            row["publisher"],
            row["source_url"],
            row["download_url"],
            row["icon_url"],
            row["license"],
            row["trust"],
            bool(row["installable"]),
            tuple(json.loads(row["tags"] or "[]")),
            json.loads(row["metadata"] or "{}"),
        )

    def _set_sync_status(self, source_id: str, *, error: str | None) -> None:
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE marketplace_sources SET last_sync=?, last_error=?, updated_at=? WHERE id=?",
                (_now(), error, _now(), source_id),
            )
            conn.commit()
        finally:
            conn.close()


__all__ = ["MarketplaceItem", "MarketplaceService", "MarketplaceSource"]
