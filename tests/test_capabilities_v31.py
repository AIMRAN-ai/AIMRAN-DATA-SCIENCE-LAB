"""Offline-first optional capability status tests."""

from pathlib import Path

from src.aimran_config import AimranConfig
from src.capabilities import CapabilityRegistry
from src.sync.engine import SyncEngine


def test_disabled_services_do_not_invoke_probe(tmp_path: Path) -> None:
    config = AimranConfig()
    config.storage.sqlite_path = str(tmp_path / "aimran.db")
    calls: list[tuple[str, str, int]] = []

    def probe(capability: str, host: str, port: int) -> bool:
        calls.append((capability, host, port))
        return True

    statuses = {item.id: item for item in CapabilityRegistry(config, probe=probe).snapshot()}

    assert statuses["redis"].status == "disabled"
    assert statuses["postgres"].status == "disabled"
    assert calls == []


def test_enabled_service_uses_probe_and_preserves_fallback(tmp_path: Path) -> None:
    config = AimranConfig()
    config.storage.sqlite_path = str(tmp_path / "aimran.db")
    config.storage.redis.enabled = True
    config.storage.redis.url = "redis://cache.example:6379/0"
    calls: list[tuple[str, str, int]] = []

    def probe(capability: str, host: str, port: int) -> bool:
        calls.append((capability, host, port))
        return False

    redis = {item.id: item for item in CapabilityRegistry(config, probe=probe).snapshot()}["redis"]

    assert redis.status == "degraded"
    assert redis.fallback == "memory cache"
    assert calls == [("redis", "cache.example", 6379)]


def test_sync_status_skips_network_probe_when_postgres_is_disabled(tmp_path: Path) -> None:
    config = AimranConfig()
    config.storage.sqlite_path = str(tmp_path / "aimran.db")
    engine = SyncEngine(config)

    def fail_if_called() -> bool:
        raise AssertionError("offline status must not probe the network")

    engine._detector.is_online = fail_if_called  # type: ignore[method-assign]
    status = engine.status()

    assert status["remote_configured"] is False
    assert status["network_probe_performed"] is False
