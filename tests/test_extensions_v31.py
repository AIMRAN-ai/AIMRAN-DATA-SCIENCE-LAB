"""W2 extension manifest and durable lifecycle tests."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from src.extensions.manifest import ExtensionManifest, ManifestValidationError
from src.extensions.registry import ExtensionRegistry


def _manifest(**overrides):
    value = {
        "schemaVersion": 2,
        "id": "aimran.test-extension",
        "name": "Test Extension",
        "version": "1.0.0",
        "publisher": "Tests",
        "category": "tool",
        "description": "Offline test extension",
        "compatibility": {"labApi": ">=3.1 <4.0", "modes": ["solo", "offline_online"]},
        "entrypoints": {"pythonModule": "extension.py"},
        "components": [{"id": "test-component", "kind": "tool"}],
        "dependencies": {"extensions": [], "packages": []},
        "contributions": {"routes": ["/v2/test"], "commands": ["test.run"]},
        "permissions": ["dataset_access"],
        "lifecycle": {"activation": "restart", "preserveDataOnUninstall": True},
    }
    value.update(overrides)
    return value


def test_manifest_v2_validates_and_hashes() -> None:
    manifest = ExtensionManifest.from_dict(_manifest())
    assert manifest.id == "aimran.test-extension"
    assert manifest.permissions == {"dataset_access"}
    assert len(manifest.manifest_hash()) == 64
    assert manifest.activation == "restart"


def test_manifest_rejects_unknown_and_unsafe_fields() -> None:
    with pytest.raises(ManifestValidationError, match="Unknown manifest fields"):
        ExtensionManifest.from_dict({**_manifest(), "unsafe": True})
    with pytest.raises(ManifestValidationError, match="safe relative path"):
        ExtensionManifest.from_dict(
            {**_manifest(), "entrypoints": {"pythonModule": "../escape.py"}}
        )


def test_legacy_manifest_is_migrated() -> None:
    legacy = {
        "id": "legacy.extension",
        "name": "Legacy",
        "version": "1.0.0",
        "author": "Old Publisher",
        "entryAssembly": "Legacy.dll",
    }
    manifest = ExtensionManifest.from_dict(legacy)
    assert manifest.schema_version == 2
    assert manifest.publisher == "Old Publisher"
    assert manifest.host_assembly == "Legacy.dll"


def test_extension_lifecycle_persists_and_retains_data(tmp_path: Path) -> None:
    source = tmp_path / "source"
    source.mkdir()
    (source / "manifest.json").write_text(json.dumps(_manifest()), encoding="utf-8")
    (source / "extension.py").write_text("EXTENSION = True\n", encoding="utf-8")

    registry = ExtensionRegistry(
        tmp_path / "aimran.db",
        extensions_root=tmp_path / "extensions",
        data_root=tmp_path / "data" / "extensions",
        mode="solo",
    )
    installed = registry.install(source)
    assert installed.extension.installed_state == "installed"
    assert installed.extension.desired_enabled is False

    data_path = Path(installed.extension.data_path)
    data_path.mkdir(parents=True, exist_ok=True)
    (data_path / "user-data.json").write_text("{}", encoding="utf-8")

    enabled = registry.enable(installed.extension.id)
    assert enabled.extension.desired_enabled is True
    assert enabled.extension.active_state == "pending_restart"
    applied = registry.apply(installed.extension.id)
    assert applied[0].effective_status == "healthy"

    component_state = registry.set_component(
        installed.extension.id, "test-component", selected=True
    )
    assert component_state.active_state == "pending_restart"

    registry.disable(installed.extension.id)
    registry.apply(installed.extension.id)
    removed = registry.uninstall(installed.extension.id)
    assert removed.extension.installed_state == "uninstalled"
    assert data_path.joinpath("user-data.json").is_file()
