"""Manifest v2 parsing, migration, validation, and integrity helpers."""

from __future__ import annotations

import hashlib
import json
import re
import typing
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath
from typing import Any

from src.extensions.permissions import normalize_permissions


class ManifestValidationError(ValueError):
    """Raised when an extension manifest is unsafe or incompatible."""


_ID_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{1,127}$")
_MODES = frozenset({"solo", "offline_online", "production"})
_TOP_LEVEL = frozenset(
    {
        "schemaVersion",
        "id",
        "name",
        "version",
        "publisher",
        "author",
        "category",
        "description",
        "compatibility",
        "entrypoints",
        "components",
        "dependencies",
        "contributions",
        "settingsSchema",
        "permissions",
        "lifecycle",
        "integrity",
    }
)


def _safe_relative_path(value: str | None, field_name: str) -> str | None:
    if value in (None, ""):
        return None
    raw = str(value).replace("\\", "/")
    path = PurePosixPath(raw)
    if path.is_absolute() or ".." in path.parts or any(part == "" for part in path.parts):
        raise ManifestValidationError(f"{field_name} must be a safe relative path")
    if any(part.startswith("~") for part in path.parts):
        raise ManifestValidationError(f"{field_name} contains an unsafe path segment")
    return raw


def _require_text(raw: dict[str, Any], key: str) -> str:
    value = raw.get(key)
    if not isinstance(value, str) or not value.strip():
        raise ManifestValidationError(f"Manifest field '{key}' must be a non-empty string")
    return value.strip()


@dataclass(frozen=True)
class ExtensionManifest:
    """Validated manifest v2 model used by catalog and lifecycle services."""

    id: str
    name: str
    version: str
    publisher: str
    category: str = "tool"
    description: str = ""
    schema_version: int = 2
    compatible_modes: tuple[str, ...] = tuple(_MODES)
    lab_api: str = ">=3.1 <4.0"
    host_assembly: str | None = None
    python_module: str | None = None
    components: tuple[dict[str, Any], ...] = ()
    extension_dependencies: tuple[str, ...] = ()
    package_dependencies: tuple[dict[str, Any], ...] = ()
    routes: tuple[str, ...] = ()
    pages: tuple[str, ...] = ()
    commands: tuple[str, ...] = ()
    engines: tuple[str, ...] = ()
    providers: tuple[str, ...] = ()
    settings_schema: str | None = None
    permissions: frozenset[str] = frozenset()
    activation: str = "restart"
    health_endpoint: str | None = None
    migration: str | None = None
    preserve_data_on_uninstall: bool = True
    integrity: dict[str, str] = field(default_factory=dict)
    raw: dict[str, Any] = field(default_factory=dict, repr=False, compare=False)

    @classmethod
    def from_file(cls, path: str | Path) -> "ExtensionManifest":
        try:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as exc:
            raise ManifestValidationError(f"Cannot read manifest {path}: {exc}") from exc
        return cls.from_dict(data)

    @classmethod
    def from_dict(cls, source: dict[str, Any]) -> "ExtensionManifest":
        if not isinstance(source, dict):
            raise ManifestValidationError("Manifest must be a JSON object")
        raw = _migrate_legacy(source)
        unknown = set(raw) - _TOP_LEVEL
        if unknown:
            raise ManifestValidationError(f"Unknown manifest fields: {', '.join(sorted(unknown))}")
        schema = raw.get("schemaVersion", 2)
        if schema != 2:
            raise ManifestValidationError("Only manifest schemaVersion 2 is supported")

        extension_id = _require_text(raw, "id").lower()
        if not _ID_RE.fullmatch(extension_id):
            raise ManifestValidationError("Manifest id must match [a-z0-9][a-z0-9._-]{1,127}")
        name = _require_text(raw, "name")
        version = _require_text(raw, "version")
        publisher = _require_text(raw, "publisher")
        category = str(raw.get("category", "tool")).strip().lower()

        compatibility = raw.get("compatibility") or {}
        if not isinstance(compatibility, dict):
            raise ManifestValidationError("compatibility must be an object")
        modes = tuple(str(item).lower() for item in compatibility.get("modes", _MODES))
        invalid_modes = set(modes) - _MODES
        if invalid_modes:
            raise ManifestValidationError(
                f"Unknown compatibility modes: {', '.join(sorted(invalid_modes))}"
            )

        entrypoints = raw.get("entrypoints") or {}
        if not isinstance(entrypoints, dict):
            raise ManifestValidationError("entrypoints must be an object")
        host_assembly = _safe_relative_path(
            entrypoints.get("hostAssembly"), "entrypoints.hostAssembly"
        )
        python_module = _safe_relative_path(
            entrypoints.get("pythonModule"), "entrypoints.pythonModule"
        )
        if not host_assembly and not python_module:
            raise ManifestValidationError("Manifest must declare hostAssembly or pythonModule")

        components = raw.get("components") or []
        if not isinstance(components, list):
            raise ManifestValidationError("components must be an array")
        normalized_components: list[dict[str, Any]] = []
        for component in components:
            if not isinstance(component, dict) or not component.get("id"):
                raise ManifestValidationError("Each component must have an id")
            component_copy = dict(component)
            component_copy["id"] = str(component_copy["id"])
            normalized_components.append(component_copy)

        dependencies = raw.get("dependencies") or {}
        if not isinstance(dependencies, dict):
            raise ManifestValidationError("dependencies must be an object")
        contributions = raw.get("contributions") or {}
        if not isinstance(contributions, dict):
            raise ManifestValidationError("contributions must be an object")
        lifecycle = raw.get("lifecycle") or {}
        if not isinstance(lifecycle, dict):
            raise ManifestValidationError("lifecycle must be an object")
        activation = str(lifecycle.get("activation", "restart")).lower()
        if activation not in {"hot_reload", "restart"}:
            raise ManifestValidationError("lifecycle.activation must be 'hot_reload' or 'restart'")

        settings_schema = _safe_relative_path(raw.get("settingsSchema"), "settingsSchema")
        migration = _safe_relative_path(lifecycle.get("migration"), "lifecycle.migration")
        permissions = frozenset(normalize_permissions(raw.get("permissions", [])))
        integrity = raw.get("integrity") or {}
        if not isinstance(integrity, dict):
            raise ManifestValidationError("integrity must be an object")

        return cls(
            id=extension_id,
            name=name,
            version=version,
            publisher=publisher,
            category=category,
            description=str(raw.get("description", "")),
            schema_version=2,
            compatible_modes=modes,
            lab_api=str(compatibility.get("labApi", ">=3.1 <4.0")),
            host_assembly=host_assembly,
            python_module=python_module,
            components=tuple(normalized_components),
            extension_dependencies=tuple(str(item) for item in dependencies.get("extensions", [])),
            package_dependencies=tuple(
                item if isinstance(item, dict) else {"name": str(item)}
                for item in dependencies.get("packages", [])
            ),
            routes=tuple(str(item) for item in contributions.get("routes", [])),
            pages=tuple(str(item) for item in contributions.get("pages", [])),
            commands=tuple(str(item) for item in contributions.get("commands", [])),
            engines=tuple(str(item) for item in contributions.get("engines", [])),
            providers=tuple(str(item) for item in contributions.get("providers", [])),
            settings_schema=settings_schema,
            permissions=permissions,
            activation=activation,
            health_endpoint=(
                str(lifecycle["healthEndpoint"]) if lifecycle.get("healthEndpoint") else None
            ),
            migration=migration,
            preserve_data_on_uninstall=bool(lifecycle.get("preserveDataOnUninstall", True)),
            integrity={str(k): str(v) for k, v in integrity.items()},
            raw=dict(raw),
        )

    def to_dict(self) -> dict[str, Any]:
        """Return canonical manifest data suitable for persistence or display."""
        if self.raw:
            return typing.cast(dict[str, Any], json.loads(json.dumps(self.raw)))
        return {
            "schemaVersion": 2,
            "id": self.id,
            "name": self.name,
            "version": self.version,
            "publisher": self.publisher,
            "category": self.category,
            "description": self.description,
            "compatibility": {"labApi": self.lab_api, "modes": list(self.compatible_modes)},
            "entrypoints": {"hostAssembly": self.host_assembly, "pythonModule": self.python_module},
            "components": list(self.components),
            "permissions": sorted(self.permissions),
            "lifecycle": {"activation": self.activation},
        }

    def canonical_json(self) -> bytes:
        return json.dumps(self.to_dict(), sort_keys=True, separators=(",", ":")).encode("utf-8")

    def manifest_hash(self) -> str:
        return hashlib.sha256(self.canonical_json()).hexdigest()

    def component_ids(self) -> tuple[str, ...]:
        return tuple(str(component["id"]) for component in self.components)


def _migrate_legacy(source: dict[str, Any]) -> dict[str, Any]:
    """Migrate the original directory-manager manifest shape to v2."""
    if source.get("schemaVersion") == 2:
        return dict(source)
    migrated = dict(source)
    migrated["schemaVersion"] = 2
    migrated.setdefault("publisher", migrated.pop("author", "Unknown"))
    if "entryAssembly" in migrated and "entrypoints" not in migrated:
        migrated["entrypoints"] = {"hostAssembly": migrated.pop("entryAssembly")}
    if "minIdeVersion" in migrated and "compatibility" not in migrated:
        migrated["compatibility"] = {
            "labApi": ">=3.1 <4.0",
            "modes": ["solo", "offline_online", "production"],
        }
    migrated.pop("minIdeVersion", None)
    migrated.pop("iconPath", None)
    migrated.setdefault(
        "compatibility", {"labApi": ">=3.1 <4.0", "modes": ["solo", "offline_online", "production"]}
    )
    migrated.setdefault("lifecycle", {"activation": "restart", "preserveDataOnUninstall": True})
    migrated.setdefault("permissions", [])
    migrated.setdefault("components", [])
    migrated.setdefault("dependencies", {"extensions": [], "packages": []})
    migrated.setdefault("contributions", {})
    # Legacy UI-only fields are intentionally converted into v2 contributions.
    if "contributions" not in source:
        contributions: dict[str, Any] = {}
        legacy_contributions = source.get("contributions")
        if isinstance(legacy_contributions, dict):
            contributions.update(legacy_contributions)
        migrated["contributions"] = contributions
    return migrated


__all__ = ["ExtensionManifest", "ManifestValidationError"]
