"""High-level managed extension lifecycle service."""

from __future__ import annotations

import shutil
import tempfile
import zipfile
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import Any

from src.extensions.catalog import CatalogEntry, ExtensionCatalog
from src.extensions.manifest import ExtensionManifest, ManifestValidationError
from src.extensions.permissions import validate_permissions
from src.extensions.state_store import ExtensionState, ExtensionStateStore, hash_directory


@dataclass(frozen=True)
class ExtensionOperation:
    """Result returned by mutating lifecycle operations."""

    transaction_id: str
    extension: ExtensionState
    restart_required: bool
    effective_status: str

    def as_dict(self) -> dict[str, Any]:
        result = self.extension.as_dict()
        result.update(
            {
                "transaction_id": self.transaction_id,
                "restart_required": self.restart_required,
                "effective_status": self.effective_status,
            }
        )
        return result


class ExtensionRegistry:
    """Catalog, install, desired-state, and activation service for extensions."""

    def __init__(
        self,
        db_path: str | Path,
        *,
        extensions_root: str | Path = "extensions",
        data_root: str | Path = "data/extensions",
        mode: str = "solo",
        catalog: ExtensionCatalog | None = None,
    ) -> None:
        self.mode = mode
        self.extensions_root = Path(extensions_root)
        self.data_root = Path(data_root)
        self.extensions_root.mkdir(parents=True, exist_ok=True)
        self.data_root.mkdir(parents=True, exist_ok=True)
        self.catalog = catalog or ExtensionCatalog()
        self.state = ExtensionStateStore(db_path)

    def discover(self) -> list[CatalogEntry]:
        """Discover local extension folders and archives and persist catalog metadata."""
        entries = self.catalog.discover_paths([self.extensions_root], source="local", trust="local")
        for entry in entries:
            self.state.upsert_catalog(entry)
        return self.catalog.entries()

    def list_catalog(self) -> list[CatalogEntry]:
        self.discover()
        return self.catalog.entries()

    def list_installed(self) -> list[ExtensionState]:
        return self.state.list()

    def install(self, source_path: str | Path) -> ExtensionOperation:
        """Validate and install a local folder or offline archive atomically."""
        source = Path(source_path)
        entry = self._entry_for_source(source)
        self._validate_mode(entry.manifest)
        validate_permissions(entry.manifest.permissions, mode=self.mode, trust=entry.trust)
        manifest = entry.manifest
        destination = self.extensions_root / manifest.id
        data_path = self.data_root / manifest.id
        data_path.mkdir(parents=True, exist_ok=True)

        with tempfile.TemporaryDirectory(
            prefix=f"{manifest.id}-", dir=self.extensions_root
        ) as temp_name:
            staging = Path(temp_name) / manifest.id
            if source.is_dir():
                shutil.copytree(source, staging)
            else:
                self._extract_archive(source, staging)
            staged_manifest = ExtensionManifest.from_file(staging / "manifest.json")
            if staged_manifest.id != manifest.id or staged_manifest.version != manifest.version:
                raise ManifestValidationError("Staged manifest does not match catalog manifest")
            checksum = hash_directory(staging)
            if destination.exists():
                shutil.rmtree(destination)
            shutil.move(str(staging), str(destination))

        installed_entry = CatalogEntry(manifest, entry.source, entry.trust, str(destination))
        self.state.upsert_catalog(installed_entry)
        previous = self.state.get(manifest.id)
        state = self.state.install(
            installed_entry,
            install_path=str(destination),
            data_path=str(data_path),
            checksum=checksum,
        )
        self.state._record_transaction(
            "extension.install", previous.as_dict() if previous else {}, state.as_dict()
        )
        # Preserve desired enablement during an update; install itself never
        # activates code or silently changes administrator intent.
        if previous and previous.desired_enabled:
            _, state = self.state.set_desired(manifest.id, True)
        transaction_id = self._latest_transaction_id("extension")
        return ExtensionOperation(
            transaction_id=transaction_id,
            extension=state,
            restart_required=manifest.activation == "restart",
            effective_status="installed",
        )

    def enable(self, extension_id: str) -> ExtensionOperation:
        manifest = self._installed_manifest(extension_id)
        self._validate_mode(manifest)
        validate_permissions(
            manifest.permissions, mode=self.mode, trust=self._trust_for(extension_id)
        )
        transaction_id, state = self.state.set_desired(extension_id, True)
        return ExtensionOperation(
            transaction_id, state, manifest.activation == "restart", state.active_state
        )

    def disable(self, extension_id: str) -> ExtensionOperation:
        manifest = self._installed_manifest(extension_id)
        transaction_id, state = self.state.set_desired(extension_id, False)
        return ExtensionOperation(
            transaction_id, state, manifest.activation == "restart", state.active_state
        )

    def set_component(self, extension_id: str, component_id: str, selected: bool) -> ExtensionState:
        manifest = self._installed_manifest(extension_id)
        if component_id not in manifest.component_ids():
            raise ValueError(f"Component '{component_id}' is not declared by '{extension_id}'")
        return self.state.set_component(extension_id, component_id, selected)

    def apply(self, extension_id: str | None = None) -> list[ExtensionOperation]:
        """Apply desired states. Activation waits for a host to load the code."""
        candidates = self.state.list()
        if extension_id:
            candidates = [state for state in candidates if state.id == extension_id]
        results: list[ExtensionOperation] = []
        for state in candidates:
            if state.installed_state != "installed":
                continue
            manifest = self._installed_manifest(state.id)
            if state.desired_enabled:
                try:
                    validate_permissions(manifest.permissions, mode=self.mode, trust=state.trust)
                    if not Path(state.install_path, "manifest.json").is_file():
                        raise FileNotFoundError("Installed manifest is missing")
                    active = self.state.set_active(state.id, "healthy")
                    results.append(ExtensionOperation("", active, False, "healthy"))
                except Exception as exc:
                    failed = self.state.set_active(state.id, "error", str(exc))
                    results.append(ExtensionOperation("", failed, False, "error"))
            else:
                inactive = self.state.set_active(state.id, "inactive")
                results.append(ExtensionOperation("", inactive, False, "inactive"))
        return results

    def uninstall(self, extension_id: str) -> ExtensionOperation:
        state = self.state.get(extension_id)
        if state is None:
            raise ValueError(f"Extension '{extension_id}' is not installed")
        transaction_id, updated = self.state.uninstall(extension_id)
        install_path = Path(state.install_path)
        if install_path.exists():
            shutil.rmtree(install_path)
        # data_path is deliberately retained. Purging data is a separate admin action.
        return ExtensionOperation(transaction_id, updated, False, "uninstalled")

    def _entry_for_source(self, source: Path) -> CatalogEntry:
        if not source.exists():
            raise FileNotFoundError(f"Extension source not found: {source}")
        entries = self.catalog.discover_paths([source], source="local", trust="local")
        if not entries:
            raise ManifestValidationError(f"No valid extension manifest found in {source}")
        return entries[0]

    def _installed_manifest(self, extension_id: str) -> ExtensionManifest:
        state = self.state.get(extension_id)
        if state is None or state.installed_state != "installed":
            raise ValueError(f"Extension '{extension_id}' is not installed")
        return ExtensionManifest.from_file(Path(state.install_path) / "manifest.json")

    def _trust_for(self, extension_id: str) -> str:
        state = self.state.get(extension_id)
        return state.trust if state else "local"

    def _validate_mode(self, manifest: ExtensionManifest) -> None:
        if self.mode not in manifest.compatible_modes:
            raise ValueError(
                f"Extension '{manifest.id}' is incompatible with platform mode '{self.mode}'"
            )

    def _latest_transaction_id(self, operation_prefix: str) -> str:
        conn = self.state._connect()
        try:
            row = conn.execute(
                "SELECT id FROM runtime_transactions WHERE "
                "operation LIKE ? ORDER BY created_at DESC LIMIT 1",
                (f"{operation_prefix}%",),
            ).fetchone()
            return str(row[0]) if row else ""
        finally:
            conn.close()

    @staticmethod
    def _extract_archive(archive_path: Path, destination: Path) -> None:
        destination.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(archive_path) as archive:
            for member in archive.infolist():
                member_path = PurePosixPath(member.filename)
                if member_path.is_absolute() or ".." in member_path.parts:
                    raise ManifestValidationError("Extension archive contains an unsafe path")
                output = (destination / Path(*member_path.parts)).resolve()
                if destination.resolve() not in output.parents and output != destination.resolve():
                    raise ManifestValidationError("Extension archive escapes its staging directory")
                if member.is_dir():
                    output.mkdir(parents=True, exist_ok=True)
                else:
                    output.parent.mkdir(parents=True, exist_ok=True)
                    output.write_bytes(archive.read(member))


__all__ = ["ExtensionOperation", "ExtensionRegistry"]
