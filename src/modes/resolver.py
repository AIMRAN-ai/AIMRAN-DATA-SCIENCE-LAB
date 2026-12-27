"""Resolve mode presets, enabled extensions, engines, and package needs."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any

from src.aimran_config import AimranConfig, EngineSpec
from src.config_store import ConfigStore
from src.extensions.manifest import ExtensionManifest, ManifestValidationError
from src.extensions.state_store import ExtensionStateStore
from src.modes import PlatformMode, get_mode_preset, normalize_mode
from src.packages import PackageRequirement


@dataclass(frozen=True)
class EnginePlan:
    id: str
    port: int
    executable: str
    args: tuple[str, ...]
    health_endpoint: str
    startup_timeout: int
    required: bool
    auto_start: bool
    source: str = "core"

    def as_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "port": self.port,
            "executable": self.executable,
            "args": list(self.args),
            "health_endpoint": self.health_endpoint,
            "startup_timeout": self.startup_timeout,
            "required": self.required,
            "auto_start": self.auto_start,
            "source": self.source,
        }


@dataclass(frozen=True)
class RuntimePlan:
    mode: PlatformMode
    display_name: str
    services: tuple[str, ...]
    optional_services: tuple[str, ...]
    engines: tuple[EnginePlan, ...]
    extensions: tuple[dict[str, Any], ...]
    packages: tuple[PackageRequirement, ...]
    security: dict[str, Any]
    network_policy: str
    current_mode: str
    desired_mode: str
    active_revision: int
    desired_revision: int
    pending_restart: bool
    last_known_good_revision: int
    status: str

    def as_dict(self) -> dict[str, Any]:
        return {
            "mode": self.mode.value,
            "display_name": self.display_name,
            "default_services": list(self.services),
            "optional_services": list(self.optional_services),
            "engines": [engine.as_dict() for engine in self.engines],
            "extensions": list(self.extensions),
            "packages": [
                {
                    "manager": item.manager,
                    "name": item.name,
                    "version": item.version,
                    "owner": item.owner,
                    "sha256": item.sha256,
                    "source": item.source,
                }
                for item in self.packages
            ],
            "security": dict(self.security),
            "network_policy": self.network_policy,
            "current_mode": self.current_mode,
            "desired_mode": self.desired_mode,
            "active_revision": self.active_revision,
            "desired_revision": self.desired_revision,
            "pending_restart": self.pending_restart,
            "last_known_good_revision": self.last_known_good_revision,
            "status": self.status,
        }


class ModeResolver:
    """Build a deterministic effective runtime plan from local state."""

    def __init__(self, config: AimranConfig, *, project_root: str | Path = ".") -> None:
        self.config = config
        self.project_root = Path(project_root)
        self.store = ConfigStore(config.storage.sqlite_path)
        self.extension_state = ExtensionStateStore(config.storage.sqlite_path)

    def resolve(self, mode: str | PlatformMode | None = None) -> RuntimePlan:
        selected = normalize_mode(mode or self.config.mode)
        # Establish durable state from the configured/current mode.  A requested
        # target mode must not become active merely because its plan was viewed.
        state = self.store.get_state(self.config.mode)
        overrides = self.store.get_overrides(selected)
        preset = get_mode_preset(selected)
        extensions, package_requirements = self._extensions_and_packages(selected)
        engines = self._engines(selected, overrides)
        security = dict(preset.security)
        if "security.require_auth" in overrides:
            security["require_auth"] = bool(overrides["security.require_auth"])
        return RuntimePlan(
            mode=selected,
            display_name=preset.display_name,
            services=tuple(preset.default_services),
            optional_services=tuple(preset.optional_services),
            engines=tuple(engines),
            extensions=tuple(extensions),
            packages=tuple(package_requirements),
            security=security,
            network_policy=preset.network_policy,
            current_mode=state.current_mode,
            desired_mode=state.desired_mode,
            active_revision=state.active_revision,
            desired_revision=state.desired_revision,
            pending_restart=state.pending_restart,
            last_known_good_revision=state.last_known_good_revision,
            status=state.status,
        )

    def _engines(
        self, mode: PlatformMode, overrides: dict[str, Any] | None = None
    ) -> list[EnginePlan]:
        overrides = overrides or {}
        specs: list[tuple[str, EngineSpec | None]] = [
            ("python", self.config.engines.python),
            ("rust", self.config.engines.rust),
            ("r", self.config.engines.r),
        ]
        result: list[EnginePlan] = []
        for engine_id, spec in specs:
            if spec is None:
                continue
            prefix = f"engines.{engine_id}."
            port = int(overrides.get(prefix + "port", spec.port))
            executable = str(overrides.get(prefix + "executable", spec.executable))
            health_endpoint = str(overrides.get(prefix + "health_endpoint", spec.health_endpoint))
            startup_timeout = int(overrides.get(prefix + "startup_timeout", spec.startup_timeout))
            auto_start_ids = overrides.get("engines.auto_start", self.config.engines.auto_start)
            result.append(
                EnginePlan(
                    id=engine_id,
                    port=port,
                    executable=executable,
                    args=tuple(spec.args),
                    health_endpoint=health_endpoint,
                    startup_timeout=startup_timeout,
                    required=engine_id == "python" or mode is PlatformMode.PRODUCTION,
                    auto_start=engine_id in auto_start_ids,
                )
            )
        return result

    def _extensions_and_packages(
        self, mode: PlatformMode
    ) -> tuple[list[dict[str, Any]], list[PackageRequirement]]:
        configured_ids = set(self.config.extensions.enabled)
        states = self.extension_state.list()
        installed = {state.id: state for state in states if state.installed_state == "installed"}
        desired_ids = configured_ids | {state.id for state in states if state.desired_enabled}
        extensions: list[dict[str, Any]] = []
        packages: list[PackageRequirement] = []
        for extension_id in sorted(desired_ids):
            state = installed.get(extension_id)
            extension: dict[str, Any] = {
                "id": extension_id,
                "desired_enabled": (
                    state.desired_enabled if state else extension_id in configured_ids
                ),
                "active_state": state.active_state if state else "not_installed",
                "installed": bool(state),
            }
            if state:
                try:
                    manifest = ExtensionManifest.from_file(
                        Path(state.install_path) / "manifest.json"
                    )
                    if mode.value not in manifest.compatible_modes:
                        extension["compatibility_error"] = f"incompatible with {mode.value}"
                    extension.update(
                        {
                            "version": manifest.version,
                            "activation": manifest.activation,
                            "engines": list(manifest.engines),
                            "providers": list(manifest.providers),
                        }
                    )
                    for dependency in manifest.package_dependencies:
                        manager = dependency.get("manager")
                        name = dependency.get("name")
                        version = dependency.get("version", dependency.get("minVersion"))
                        if manager and name and version:
                            packages.append(
                                PackageRequirement(
                                    str(manager),
                                    str(name),
                                    str(version),
                                    owner=extension_id,
                                    sha256=str(dependency.get("sha256", "")),
                                    source=str(dependency.get("source", "cache")),
                                )
                            )
                except (OSError, ManifestValidationError, ValueError) as exc:
                    extension["manifest_error"] = str(exc)
            extensions.append(extension)
        return extensions, packages


__all__ = ["EnginePlan", "ModeResolver", "RuntimePlan"]
