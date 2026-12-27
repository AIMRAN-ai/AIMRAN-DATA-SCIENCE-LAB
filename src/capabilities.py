"""Offline-first status for optional first-party capabilities.

The registry is deliberately observational. It never enables a service or
changes configuration, and disabled capabilities never trigger network probes.
"""

from __future__ import annotations

import socket
from dataclasses import asdict, dataclass
from typing import Any, Callable
from urllib.parse import urlparse

from src.aimran_config import AimranConfig


@dataclass(frozen=True)
class CapabilityStatus:
    id: str
    kind: str
    enabled: bool
    available: bool
    status: str
    network_policy: str
    fallback: str
    detail: str

    def as_dict(self) -> dict[str, Any]:
        return asdict(self)


Probe = Callable[[str, str, int], bool]


class CapabilityRegistry:
    """Describe optional bundles without mutating or implicitly activating them."""

    def __init__(self, config: AimranConfig, *, probe: Probe | None = None) -> None:
        self.config = config
        self._probe = probe or self._probe_tcp

    def snapshot(self) -> list[CapabilityStatus]:
        statuses = [
            CapabilityStatus(
                "python", "engine", True, True, "healthy", "local", "none", "Core local engine"
            )
        ]
        statuses.extend(self._engine_status("rust", self.config.engines.rust))
        statuses.extend(self._engine_status("r", self.config.engines.r))

        redis = self.config.storage.redis
        statuses.append(
            self._service_status(
                "redis", "service", redis.enabled, redis.url, "memory cache", "optional"
            )
        )
        postgres = self.config.storage.postgres
        statuses.append(
            self._service_status(
                "postgres", "storage", postgres.enabled, postgres.url, "sqlite", "optional"
            )
        )

        cloud = self.config.storage.cloud_sync
        statuses.append(
            CapabilityStatus(
                "cloud-sync",
                "provider",
                cloud.enabled,
                bool(cloud.enabled and cloud.provider),
                "configured" if cloud.enabled and cloud.provider else "disabled",
                "optional-online",
                "local queue",
                cloud.provider or "No provider configured",
            )
        )

        provider = self.config.ai_agent.default_provider
        statuses.append(
            CapabilityStatus(
                provider,
                "ai-provider",
                self.config.ai_agent.enabled,
                self.config.ai_agent.enabled,
                "configured-local" if self.config.ai_agent.enabled else "disabled",
                "local-preferred",
                "explore-only",
                f"Default provider: {provider}",
            )
        )
        return statuses

    def _engine_status(self, engine_id: str, spec: Any) -> list[CapabilityStatus]:
        if spec is None:
            return []
        return [
            CapabilityStatus(
                engine_id, "engine", True, True, "configured", "local", "disabled", spec.executable
            )
        ]

    def _service_status(
        self,
        capability_id: str,
        kind: str,
        enabled: bool,
        url: str,
        fallback: str,
        network_policy: str,
    ) -> CapabilityStatus:
        if not enabled:
            return CapabilityStatus(
                capability_id,
                kind,
                False,
                False,
                "disabled",
                network_policy,
                fallback,
                "Disabled by administrator; no network probe performed",
            )
        parsed = urlparse(url)
        host = parsed.hostname
        port = parsed.port or (6379 if capability_id == "redis" else 5432)
        available = bool(host and self._probe(capability_id, host, port))
        return CapabilityStatus(
            capability_id,
            kind,
            True,
            available,
            "healthy" if available else "degraded",
            network_policy,
            fallback,
            f"Probe target: {host}:{port}" if host else "Invalid service URL",
        )

    @staticmethod
    def _probe_tcp(_capability_id: str, host: str, port: int) -> bool:
        try:
            with socket.create_connection((host, port), timeout=0.5):
                return True
        except OSError:
            return False


__all__ = ["CapabilityRegistry", "CapabilityStatus"]
