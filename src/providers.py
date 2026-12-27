"""Provider settings and redacted health metadata for the admin control plane."""

from __future__ import annotations

import os
from dataclasses import asdict, dataclass
from typing import Any

from src.aimran_config import AimranConfig
from src.config_store import ConfigStore


@dataclass(frozen=True)
class ProviderStatus:
    id: str
    kind: str
    enabled: bool
    configured: bool
    status: str
    network_policy: str
    fallback: str
    detail: str

    def as_dict(self) -> dict[str, Any]:
        return asdict(self)


class ProviderRegistry:
    """Expose provider state without reading or returning secret values."""

    _AI_PROVIDERS = ("ollama", "openai", "anthropic", "google", "none")

    def __init__(self, config: AimranConfig) -> None:
        self.config = config
        self.overrides = ConfigStore(config.storage.sqlite_path).get_overrides(config.mode)

    def _value(self, path: str, fallback: Any) -> Any:
        return self.overrides.get(path, fallback)

    def settings(self) -> dict[str, Any]:
        cloud = self.config.storage.cloud_sync
        return {
            "ai": {
                "enabled": bool(self._value("ai_agent.enabled", self.config.ai_agent.enabled)),
                "default_provider": str(
                    self._value("ai_agent.default_provider", self.config.ai_agent.default_provider)
                ),
                "default_model": str(
                    self._value("ai_agent.default_model", self.config.ai_agent.default_model)
                ),
            },
            "cloud_sync": {
                "enabled": bool(self._value("storage.cloud_sync.enabled", cloud.enabled)),
                "provider": str(self._value("storage.cloud_sync.provider", cloud.provider)),
                "bucket": str(self._value("storage.cloud_sync.bucket", cloud.bucket)),
                "sync_interval_minutes": int(
                    self._value(
                        "storage.cloud_sync.sync_interval_minutes", cloud.sync_interval_minutes
                    )
                ),
            },
        }

    def snapshot(self) -> list[ProviderStatus]:
        settings = self.settings()
        ai = settings["ai"]
        selected = ai["default_provider"]
        result: list[ProviderStatus] = []
        for provider in self._AI_PROVIDERS:
            enabled = bool(ai["enabled"] and selected == provider)
            if provider == "ollama":
                configured = enabled
                status = "configured-local" if configured else "disabled"
                detail = "Local-first provider; health is checked by the runtime engine"
                policy = "local-preferred"
            elif provider == "none":
                configured = True
                status = "explore-only" if enabled else "disabled"
                detail = "No model provider selected"
                policy = "offline"
            else:
                env_name = f"{provider.upper()}_API_KEY"
                configured = bool(os.getenv(env_name))
                status = (
                    "configured"
                    if enabled and configured
                    else "degraded" if enabled else "disabled"
                )
                detail = (
                    "Credential reference detected"
                    if configured
                    else f"Set {env_name} through the secret store"
                )
                policy = "online-explicit"
            result.append(
                ProviderStatus(
                    provider, "ai", enabled, configured, status, policy, "ollama or none", detail
                )
            )

        cloud = settings["cloud_sync"]
        cloud_enabled = bool(cloud["enabled"])
        cloud_configured = bool(cloud_enabled and cloud["provider"] and cloud["bucket"])
        result.append(
            ProviderStatus(
                "cloud-sync",
                "artifact-sync",
                cloud_enabled,
                cloud_configured,
                "configured" if cloud_configured else "degraded" if cloud_enabled else "disabled",
                "online-queued",
                "local queue",
                f"Provider: {cloud['provider'] or 'none'}; "
                f"bucket configured: {bool(cloud['bucket'])}",
            )
        )
        return result


__all__ = ["ProviderRegistry", "ProviderStatus"]
