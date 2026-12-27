"""v3.1 canonical mode and restart-safe configuration tests."""

from __future__ import annotations

from pathlib import Path

from src.aimran_config import load_config
from src.config_store import ConfigStore
from src.modes import PlatformMode, legacy_profile_for_mode, normalize_mode


def test_legacy_profiles_map_to_canonical_modes() -> None:
    assert normalize_mode("solo") is PlatformMode.SOLO
    assert normalize_mode("dev") is PlatformMode.OFFLINE_ONLINE
    assert normalize_mode("production") is PlatformMode.PRODUCTION
    assert legacy_profile_for_mode(PlatformMode.OFFLINE_ONLINE) == "dev"


def test_mode_state_is_durable_and_activation_is_explicit(tmp_path: Path) -> None:
    store = ConfigStore(tmp_path / "aimran.db")

    initial = store.get_state("solo")
    assert initial.status == "healthy"
    assert initial.pending_restart is False

    transaction_id, pending = store.request_mode("offline_online", requested_by="test")
    assert transaction_id
    assert pending.current_mode == "solo"
    assert pending.desired_mode == "offline_online"
    assert pending.pending_restart is True

    reopened = ConfigStore(tmp_path / "aimran.db")
    assert reopened.get_state().desired_mode == "offline_online"
    assert reopened.get_state().pending_restart is True

    active = reopened.activate_pending(transaction_id=transaction_id)
    assert active.current_mode == "offline_online"
    assert active.pending_restart is False
    assert reopened.latest_transactions(1)[0]["status"] == "committed"


def test_rollback_restores_active_mode_when_next_change_is_pending(tmp_path: Path) -> None:
    store = ConfigStore(tmp_path / "aimran.db")
    first_id, _ = store.request_mode("offline_online")
    store.activate_pending(transaction_id=first_id)
    store.request_mode("production")

    rollback_id, restored = store.rollback()
    assert rollback_id
    assert restored.current_mode == "offline_online"
    assert restored.desired_mode == "offline_online"
    assert restored.pending_restart is False


def test_config_loader_uses_persisted_desired_mode(tmp_path: Path) -> None:
    db_path = tmp_path / "aimran.db"
    toml_path = tmp_path / "aimran.toml"
    toml_path.write_text(
        """[platform]\nname = 'Test Lab'\nprofile = 'solo'\n\n[storage]\nsqlite_path = '%s'\n"""
        % str(db_path).replace("\\", "\\\\"),
        encoding="utf-8",
    )

    store = ConfigStore(db_path)
    transaction_id, _ = store.request_mode("offline_online")
    assert transaction_id

    cfg = load_config(toml_path)
    assert cfg.mode == "offline_online"
    assert cfg.profile == "dev"


def test_settings_overrides_are_versioned_and_restart_pending(tmp_path: Path) -> None:
    store = ConfigStore(tmp_path / "aimran.db")
    store.get_state("solo")

    transaction_id, pending, overrides = store.set_overrides(
        "solo",
        {"engines.python.port": 8123, "security.require_auth": True},
        requested_by="test",
    )

    assert transaction_id
    assert pending.pending_restart is True
    assert pending.status == "pending_restart"
    assert store.get_overrides("solo") == {
        "engines.python.port": 8123,
        "security.require_auth": True,
    }
    assert overrides["engines.python.port"] == 8123
    assert store.latest_transactions(1)[0]["operation"] == "settings.override"
