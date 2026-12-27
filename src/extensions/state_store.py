"""SQLite persistence for extension desired/active state."""

from __future__ import annotations

import hashlib
import json
import sqlite3
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from src.db.sqlite_schema import init_sqlite
from src.extensions.catalog import CatalogEntry


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


@dataclass(frozen=True)
class ExtensionState:
    id: str
    version: str
    install_path: str
    data_path: str
    installed_state: str
    desired_enabled: bool
    active_state: str
    trust: str
    checksum: str
    error: str | None = None

    def as_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "version": self.version,
            "install_path": self.install_path,
            "data_path": self.data_path,
            "installed_state": self.installed_state,
            "desired_enabled": self.desired_enabled,
            "active_state": self.active_state,
            "trust": self.trust,
            "checksum": self.checksum,
            "error": self.error,
        }


class ExtensionStateStore:
    """Durable extension state store using the platform's SQLite database."""

    def __init__(self, db_path: str | Path) -> None:
        self.db_path = Path(db_path)
        init_sqlite(self.db_path, wal=True)

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA journal_mode=WAL")
        return conn

    def upsert_catalog(self, entry: CatalogEntry) -> None:
        manifest = entry.manifest
        conn = self._connect()
        try:
            conn.execute(
                """INSERT INTO extension_catalog
                   (id, version, publisher, source, manifest, trust, manifest_hash)
                   VALUES (?, ?, ?, ?, ?, ?, ?)
                   ON CONFLICT(id, version, source) DO UPDATE SET
                     manifest=excluded.manifest, trust=excluded.trust,
                     manifest_hash=excluded.manifest_hash, discovered_at=datetime('now')""",
                (
                    manifest.id,
                    manifest.version,
                    manifest.publisher,
                    entry.source,
                    json.dumps(manifest.to_dict(), sort_keys=True),
                    entry.trust,
                    manifest.manifest_hash(),
                ),
            )
            conn.commit()
        finally:
            conn.close()

    def install(
        self,
        entry: CatalogEntry,
        *,
        install_path: str,
        data_path: str,
        checksum: str,
    ) -> ExtensionState:
        manifest = entry.manifest
        timestamp = _now()
        conn = self._connect()
        try:
            conn.execute(
                """INSERT INTO extension_installations
                   (id, version, install_path, checksum, installed_state,
                    desired_enabled, active_state, data_path,
                    preserve_data_on_uninstall, installed_at, updated_at, error)
                   VALUES (?, ?, ?, ?, 'installed', 0, 'inactive', ?, ?, ?, ?, NULL)
                   ON CONFLICT(id) DO UPDATE SET
                     version=excluded.version, install_path=excluded.install_path,
                     checksum=excluded.checksum, installed_state='installed',
                     active_state='inactive', data_path=excluded.data_path,
                     preserve_data_on_uninstall=excluded.preserve_data_on_uninstall,
                     updated_at=excluded.updated_at, error=NULL""",
                (
                    manifest.id,
                    manifest.version,
                    install_path,
                    checksum,
                    data_path,
                    int(manifest.preserve_data_on_uninstall),
                    timestamp,
                    timestamp,
                ),
            )
            conn.execute("DELETE FROM extension_components WHERE extension_id=?", (manifest.id,))
            for component_id in manifest.component_ids():
                conn.execute(
                    """INSERT INTO extension_components
                       (extension_id, component_id, selected,
                           desired_state, active_state, updated_at)
                       VALUES (?, ?, 0, 'disabled', 'inactive', ?)""",
                    (manifest.id, component_id, timestamp),
                )
            conn.commit()
            return self.get(manifest.id)  # type: ignore[return-value]
        finally:
            conn.close()

    def get(self, extension_id: str) -> ExtensionState | None:
        conn = self._connect()
        try:
            row = conn.execute(
                """SELECT i.*, c.trust FROM extension_installations i
                   LEFT JOIN extension_catalog c ON c.id=i.id AND c.version=i.version
                   WHERE i.id=? ORDER BY c.discovered_at DESC LIMIT 1""",
                (extension_id,),
            ).fetchone()
            return self._to_state(row) if row else None
        finally:
            conn.close()

    def list(self) -> list[ExtensionState]:
        conn = self._connect()
        try:
            rows = conn.execute("""SELECT i.*, COALESCE(c.trust, 'local') AS trust
                   FROM extension_installations i
                   LEFT JOIN extension_catalog c ON c.id=i.id AND c.version=i.version
                   ORDER BY i.id""").fetchall()
            return [self._to_state(row) for row in rows]
        finally:
            conn.close()

    @staticmethod
    def _to_state(row: sqlite3.Row) -> ExtensionState:
        return ExtensionState(
            id=str(row["id"]),
            version=str(row["version"]),
            install_path=str(row["install_path"]),
            data_path=str(row["data_path"]),
            installed_state=str(row["installed_state"]),
            desired_enabled=bool(row["desired_enabled"]),
            active_state=str(row["active_state"]),
            trust=str(row["trust"] or "local"),
            checksum=str(row["checksum"]),
            error=row["error"],
        )

    def set_desired(self, extension_id: str, enabled: bool) -> tuple[str, ExtensionState]:
        current = self.get(extension_id)
        if current is None or current.installed_state != "installed":
            raise ValueError(f"Extension '{extension_id}' is not installed")
        after = dict(current.as_dict())
        after["desired_enabled"] = enabled
        after["active_state"] = (
            "pending_restart" if enabled != current.desired_enabled else current.active_state
        )
        transaction_id = self._record_transaction(
            "extension.enable" if enabled else "extension.disable", current.as_dict(), after
        )
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE extension_installations SET desired_enabled=?, "
                "active_state=?, updated_at=? WHERE id=?",
                (int(enabled), after["active_state"], _now(), extension_id),
            )
            conn.commit()
        finally:
            conn.close()
        return transaction_id, self.get(extension_id)  # type: ignore[return-value]

    def set_active(
        self, extension_id: str, active_state: str, error: str | None = None
    ) -> ExtensionState:
        if active_state not in {
            "inactive",
            "starting",
            "active",
            "healthy",
            "degraded",
            "error",
            "pending_restart",
        }:
            raise ValueError(f"Unknown extension active state '{active_state}'")
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE extension_installations SET "
                "active_state=?, error=?, updated_at=? WHERE id=?",
                (active_state, error, _now(), extension_id),
            )
            conn.commit()
        finally:
            conn.close()
        state = self.get(extension_id)
        if state is None:
            raise ValueError(f"Extension '{extension_id}' is not installed")
        return state

    def set_component(self, extension_id: str, component_id: str, selected: bool) -> ExtensionState:
        """Persist one nested component selection without changing the parent install."""
        if self.get(extension_id) is None:
            raise ValueError(f"Extension '{extension_id}' is not installed")
        conn = self._connect()
        try:
            cursor = conn.execute(
                """UPDATE extension_components
                   SET selected=?, desired_state=?, updated_at=?
                   WHERE extension_id=? AND component_id=?""",
                (
                    int(selected),
                    "enabled" if selected else "disabled",
                    _now(),
                    extension_id,
                    component_id,
                ),
            )
            if cursor.rowcount == 0:
                raise ValueError(f"Component '{component_id}' is not declared by '{extension_id}'")
            conn.commit()
        finally:
            conn.close()
        return self.set_active(extension_id, "pending_restart")

    def uninstall(self, extension_id: str) -> tuple[str, ExtensionState]:
        current = self.get(extension_id)
        if current is None:
            raise ValueError(f"Extension '{extension_id}' is not installed")
        if current.desired_enabled or current.active_state in {
            "active",
            "healthy",
            "starting",
            "pending_restart",
        }:
            raise ValueError("Disable the extension and apply the change before uninstalling it")
        after = dict(current.as_dict())
        after["installed_state"] = "uninstalled"
        after["active_state"] = "inactive"
        after["desired_enabled"] = False
        transaction_id = self._record_transaction("extension.uninstall", current.as_dict(), after)
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE extension_installations SET installed_state='uninstalled', "
                "desired_enabled=0, active_state='inactive', updated_at=? WHERE id=?",
                (_now(), extension_id),
            )
            conn.commit()
        finally:
            conn.close()
        return transaction_id, self.get(extension_id)  # type: ignore[return-value]

    def _record_transaction(
        self, operation: str, before: dict[str, Any], after: dict[str, Any]
    ) -> str:
        transaction_id = str(uuid.uuid4())
        timestamp = _now()
        conn = self._connect()
        try:
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, before_revision, after_revision, status,
                    before_state, after_state, rollback_state, logs, created_at)
                   VALUES (?, ?, NULL, NULL, 'committed', ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    operation,
                    json.dumps(before, sort_keys=True),
                    json.dumps(after, sort_keys=True),
                    json.dumps(before, sort_keys=True),
                    json.dumps(["extension state persisted"]),
                    timestamp,
                ),
            )
            conn.commit()
            return transaction_id
        finally:
            conn.close()


def hash_directory(path: str | Path) -> str:
    """Create a deterministic SHA-256 checksum for an installed extension."""
    root = Path(path)
    digest = hashlib.sha256()
    for file_path in sorted(item for item in root.rglob("*") if item.is_file()):
        digest.update(file_path.relative_to(root).as_posix().encode("utf-8"))
        digest.update(file_path.read_bytes())
    return digest.hexdigest()


__all__ = ["ExtensionState", "ExtensionStateStore", "hash_directory"]
