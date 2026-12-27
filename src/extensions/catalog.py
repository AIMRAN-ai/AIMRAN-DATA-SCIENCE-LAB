"""Offline-first extension catalog discovery."""

from __future__ import annotations

import json
import zipfile
from dataclasses import dataclass
from pathlib import Path
from typing import Iterable

from src.extensions.manifest import ExtensionManifest, ManifestValidationError


@dataclass(frozen=True)
class CatalogEntry:
    """A validated manifest from a trusted catalog source."""

    manifest: ExtensionManifest
    source: str
    trust: str
    source_path: str | None = None

    @property
    def id(self) -> str:
        return self.manifest.id


class ExtensionCatalog:
    """Discover manifests from bundled metadata, local folders, or archives."""

    def __init__(self, *, bundled: Iterable[dict] | None = None) -> None:
        self._bundled = [
            CatalogEntry(ExtensionManifest.from_dict(item), "bundled", "bundled")
            for item in (bundled or [])
        ]
        self._entries: dict[tuple[str, str], CatalogEntry] = {
            (entry.id, entry.manifest.version): entry for entry in self._bundled
        }

    def entries(self) -> list[CatalogEntry]:
        return sorted(self._entries.values(), key=lambda item: (item.id, item.manifest.version))

    def get(self, extension_id: str, version: str | None = None) -> CatalogEntry | None:
        matches = [entry for entry in self._entries.values() if entry.id == extension_id]
        if version is not None:
            matches = [entry for entry in matches if entry.manifest.version == version]
        return (
            sorted(matches, key=lambda item: item.manifest.version, reverse=True)[0]
            if matches
            else None
        )

    def discover_paths(
        self,
        paths: Iterable[str | Path],
        *,
        source: str = "local",
        trust: str = "local",
    ) -> list[CatalogEntry]:
        """Discover folders and ``.aimran-extension``/zip archives safely."""
        discovered: list[CatalogEntry] = []
        for raw_path in paths:
            path = Path(raw_path)
            if path.is_dir() and (path / "manifest.json").is_file():
                candidates = [path]
            else:
                candidates = sorted(path.iterdir()) if path.is_dir() else [path]
            for candidate in candidates:
                try:
                    entry = self._read_candidate(candidate, source=source, trust=trust)
                except (OSError, zipfile.BadZipFile, ManifestValidationError):
                    # Catalog discovery is non-fatal: one bad optional package
                    # must not stop the core lab from booting.
                    continue
                if entry:
                    self._entries[(entry.id, entry.manifest.version)] = entry
                    discovered.append(entry)
        return discovered

    @staticmethod
    def _read_candidate(path: Path, *, source: str, trust: str) -> CatalogEntry | None:
        if path.is_dir():
            manifest_path = path / "manifest.json"
            if not manifest_path.is_file():
                return None
            manifest = ExtensionManifest.from_file(manifest_path)
            return CatalogEntry(manifest, source, trust, str(path))
        if path.suffix.lower() not in {".zip", ".aimran-extension"}:
            return None
        with zipfile.ZipFile(path) as archive:
            names = set(archive.namelist())
            manifest_name = "manifest.json" if "manifest.json" in names else None
            if manifest_name is None:
                nested = [
                    name
                    for name in names
                    if name.endswith("/manifest.json") and "/" not in name.rstrip("/manifest.json")
                ]
                manifest_name = nested[0] if nested else None
            if manifest_name is None:
                raise ManifestValidationError(f"No manifest.json in archive {path}")
            raw = json.loads(archive.read(manifest_name).decode("utf-8"))
            manifest = ExtensionManifest.from_dict(raw)
            return CatalogEntry(manifest, source, trust, str(path))


__all__ = ["CatalogEntry", "ExtensionCatalog"]
