"""Canonical platform modes and their offline-first runtime presets.

The mode is the stable v3.1 contract.  ``profile`` remains a compatibility
alias for older callers, but new code should use :class:`PlatformMode`.
"""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum
from typing import Any


class PlatformMode(str, Enum):
    """Administrator-selectable runtime modes."""

    SOLO = "solo"
    OFFLINE_ONLINE = "offline_online"
    PRODUCTION = "production"


LEGACY_PROFILE_TO_MODE: dict[str, PlatformMode] = {
    "solo": PlatformMode.SOLO,
    "dev": PlatformMode.OFFLINE_ONLINE,
    "development": PlatformMode.OFFLINE_ONLINE,
    "offline_online": PlatformMode.OFFLINE_ONLINE,
    "production": PlatformMode.PRODUCTION,
    "testing": PlatformMode.SOLO,
}

MODE_TO_LEGACY_PROFILE: dict[PlatformMode, str] = {
    PlatformMode.SOLO: "solo",
    PlatformMode.OFFLINE_ONLINE: "dev",
    PlatformMode.PRODUCTION: "production",
}


@dataclass(frozen=True)
class ModePreset:
    """User-visible metadata and capability defaults for a platform mode."""

    mode: PlatformMode
    display_name: str
    purpose: str
    storage: dict[str, Any]
    network_policy: str
    security: dict[str, Any]
    default_services: tuple[str, ...]
    optional_services: tuple[str, ...]

    def as_dict(self) -> dict[str, Any]:
        """Return a JSON-serialisable representation for CLI/API consumers."""
        return {
            "id": self.mode.value,
            "display_name": self.display_name,
            "purpose": self.purpose,
            "storage": dict(self.storage),
            "network_policy": self.network_policy,
            "security": dict(self.security),
            "default_services": list(self.default_services),
            "optional_services": list(self.optional_services),
        }


MODE_PRESETS: dict[PlatformMode, ModePreset] = {
    PlatformMode.SOLO: ModePreset(
        mode=PlatformMode.SOLO,
        display_name="Solo Local",
        purpose="Zero-infrastructure personal data science and development.",
        storage={"primary": "sqlite", "cache": "memory", "queue": "local"},
        network_policy="never_required",
        security={"authentication": "trusted_local", "extension_policy": "local_trusted"},
        default_services=("fastapi", "python_engine", "sqlite_wal", "local_metrics"),
        optional_services=("rust_engine", "r_engine", "jupyter", "ollama", "cloud_sync"),
    ),
    PlatformMode.OFFLINE_ONLINE: ModePreset(
        mode=PlatformMode.OFFLINE_ONLINE,
        display_name="Offline-First + Online",
        purpose="Local-first work with optional online acceleration and sync.",
        storage={"primary": "sqlite", "cache": "memory_or_redis", "queue": "local_or_celery"},
        network_policy="optional",
        security={"authentication": "configurable", "extension_policy": "approved_or_signed"},
        default_services=("fastapi", "python_engine", "sqlite_wal", "sync_queue"),
        optional_services=("redis", "postgresql", "cloud_sync", "remote_llm", "jupyter"),
    ),
    PlatformMode.PRODUCTION: ModePreset(
        mode=PlatformMode.PRODUCTION,
        display_name="Production-Ready",
        purpose="Hardened multi-user service with governed infrastructure.",
        storage={"primary": "postgresql", "cache": "redis", "queue": "celery"},
        network_policy="validated_by_policy",
        security={"authentication": "required", "extension_policy": "signed_allowlist"},
        default_services=(
            "fastapi",
            "python_engine",
            "postgresql",
            "redis",
            "audit",
            "observability",
        ),
        optional_services=("rust_engine", "r_engine", "jupyter", "gpu", "cloud_sync"),
    ),
}


def normalize_mode(value: str | PlatformMode | None) -> PlatformMode:
    """Resolve a canonical mode or legacy profile value.

    Raises:
        ValueError: if *value* is not one of the supported identifiers.
    """
    if isinstance(value, PlatformMode):
        return value
    key = str(value or "solo").strip().lower()
    try:
        return LEGACY_PROFILE_TO_MODE[key]
    except KeyError as exc:
        valid = ", ".join(item.value for item in PlatformMode)
        raise ValueError(f"Unknown platform mode '{value}'. Expected one of: {valid}") from exc


def legacy_profile_for_mode(value: str | PlatformMode | None) -> str:
    """Return the legacy profile alias for a canonical mode."""
    return MODE_TO_LEGACY_PROFILE[normalize_mode(value)]


def get_mode_preset(value: str | PlatformMode | None) -> ModePreset:
    """Return the immutable preset for *value*."""
    return MODE_PRESETS[normalize_mode(value)]


def list_mode_presets() -> list[dict[str, Any]]:
    """Return all presets in stable administrator-facing order."""
    return [MODE_PRESETS[mode].as_dict() for mode in PlatformMode]


__all__ = [
    "PlatformMode",
    "ModePreset",
    "MODE_PRESETS",
    "normalize_mode",
    "legacy_profile_for_mode",
    "get_mode_preset",
    "list_mode_presets",
]
