"""W4 runtime plan, preflight, and recovery tests."""

from __future__ import annotations

from pathlib import Path

from src.aimran_config import AimranConfig
from src.modes.preflight import RuntimePreflight
from src.modes.resolver import ModeResolver
from src.runtime.transactions import RuntimeTransactionService


def _config(tmp_path: Path) -> AimranConfig:
    config = AimranConfig()
    config.storage.sqlite_path = str(tmp_path / "aimran.db")
    config.packages.cache_path = str(tmp_path / "cache")
    config.packages.lockfile = str(tmp_path / "packages.lock")
    config.server.port = 18180
    config.engines.python.port = 18181
    return config


def test_resolver_produces_deterministic_core_engine_plan(tmp_path: Path) -> None:
    config = _config(tmp_path)

    first = ModeResolver(config).resolve("solo").as_dict()
    second = ModeResolver(config).resolve("solo").as_dict()

    assert first == second
    assert first["mode"] == "solo"
    assert first["engines"][0]["id"] == "python"
    assert first["engines"][0]["required"] is True


def test_resolver_applies_durable_engine_and_security_overrides(tmp_path: Path) -> None:
    config = _config(tmp_path)
    store = RuntimeTransactionService(config).store
    store.get_state("solo")
    store.set_overrides(
        "solo",
        {"engines.python.port": 18199, "security.require_auth": True},
        requested_by="test",
    )

    plan = ModeResolver(config).resolve("solo").as_dict()

    assert plan["engines"][0]["port"] == 18199
    assert plan["security"]["require_auth"] is True


def test_preflight_reports_production_policy_errors(tmp_path: Path, monkeypatch) -> None:
    config = _config(tmp_path)
    monkeypatch.setattr(RuntimePreflight, "_port_available", staticmethod(lambda _port: True))
    plan = ModeResolver(config).resolve("production")

    report = RuntimePreflight(config).check(plan)

    codes = {issue.code for issue in report.issues}
    assert report.can_activate is False
    assert {"auth_required", "jwt_secret_missing", "postgres_required", "redis_required"} <= codes


def test_failed_health_rolls_back_pending_mode(tmp_path: Path, monkeypatch) -> None:
    config = _config(tmp_path)
    monkeypatch.setattr(RuntimePreflight, "_port_available", staticmethod(lambda _port: True))
    service = RuntimeTransactionService(config)

    pending = service.apply("offline_online", requested_by="test")
    assert pending.transaction_id
    assert pending.state.pending_restart is True

    result = service.activate(
        pending.transaction_id,
        health_check=lambda _plan: (
            False,
            {"component": "python", "message": "did not become ready"},
        ),
    )

    assert result.rolled_back is True
    assert result.activated is False
    assert result.state.current_mode == "solo"
    assert result.state.desired_mode == "solo"
    assert result.state.pending_restart is False
