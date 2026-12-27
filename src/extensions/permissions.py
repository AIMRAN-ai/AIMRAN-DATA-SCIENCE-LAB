"""Extension permission validation and mode policy."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Iterable


class ExtensionPermissionError(ValueError):
    """Raised when an extension requests an unsupported or blocked capability."""


KNOWN_PERMISSIONS = frozenset(
    {
        "file_system",
        "network",
        "dataset_access",
        "model_access",
        "ml_training",
        "code_execution",
        "system_resources",
        # Manifest v2 examples use these short names; they normalize to the
        # canonical values above.
        "filesystem",
        "dataset",
        "models",
        "training",
        "system",
    }
)

_ALIASES = {
    "filesystem": "file_system",
    "dataset": "dataset_access",
    "models": "model_access",
    "training": "ml_training",
    "system": "system_resources",
}


@dataclass(frozen=True)
class PermissionPolicy:
    """Mode-dependent policy for extension activation."""

    mode: str = "solo"
    allowed: frozenset[str] = frozenset(KNOWN_PERMISSIONS)
    require_trust_for_code: bool = False
    require_trust_for_network: bool = False

    @classmethod
    def for_mode(cls, mode: str) -> "PermissionPolicy":
        mode = str(mode).lower()
        if mode == "production":
            return cls(
                mode=mode,
                allowed=frozenset(
                    {
                        "file_system",
                        "network",
                        "dataset_access",
                        "model_access",
                        "ml_training",
                        "code_execution",
                        "system_resources",
                    }
                ),
                require_trust_for_code=True,
                require_trust_for_network=True,
            )
        if mode == "offline_online":
            return cls(mode=mode, require_trust_for_network=True)
        return cls(mode="solo")


def normalize_permissions(permissions: Iterable[str]) -> frozenset[str]:
    """Normalize and validate manifest permission identifiers."""
    normalized: set[str] = set()
    for raw in permissions:
        value = str(raw).strip().lower().replace("-", "_")
        if value not in KNOWN_PERMISSIONS:
            raise ExtensionPermissionError(
                f"Unknown extension permission '{raw}'. Expected one of: "
                + ", ".join(sorted(KNOWN_PERMISSIONS))
            )
        normalized.add(_ALIASES.get(value, value))
    return frozenset(normalized)


def validate_permissions(
    permissions: Iterable[str],
    *,
    mode: str = "solo",
    trust: str = "local",
) -> frozenset[str]:
    """Validate permissions against the selected runtime mode and trust level."""
    normalized = normalize_permissions(permissions)
    policy = PermissionPolicy.for_mode(mode)
    blocked = normalized - policy.allowed
    if blocked:
        raise ExtensionPermissionError(
            f"Permissions blocked in {policy.mode} mode: {', '.join(sorted(blocked))}"
        )
    trusted = str(trust).lower() in {"signed", "approved", "bundled"}
    if policy.require_trust_for_code and "code_execution" in normalized and not trusted:
        raise ExtensionPermissionError(
            "Production code execution requires a signed, approved, or bundled extension"
        )
    if policy.require_trust_for_network and "network" in normalized and not trusted:
        raise ExtensionPermissionError(
            "Network-enabled extensions require a signed, approved, or bundled trust source"
        )
    return normalized
