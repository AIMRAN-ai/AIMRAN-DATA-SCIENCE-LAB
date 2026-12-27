"""Durable v3.1 runtime configuration and mode transactions.

``aimran.toml`` is the bootstrap/export file.  This store owns administrator
changes made while the lab is running, so a selected mode survives restart and
every mutation has a recoverable transaction record.
"""

from __future__ import annotations

import json
import logging
import os
import sqlite3
import uuid
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from src.db.sqlite_schema import init_sqlite
from src.modes import PlatformMode, get_mode_preset, normalize_mode

logger = logging.getLogger(__name__)


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


@dataclass(frozen=True)
class RuntimeState:
    """Current and desired state of the supervised platform runtime."""

    current_mode: str
    desired_mode: str
    active_revision: int
    desired_revision: int
    pending_restart: bool
    last_known_good_revision: int
    status: str
    updated_at: str

    def as_dict(self) -> dict[str, Any]:
        return asdict(self)


class ConfigStore:
    """SQLite-backed control-plane store for mode state and transactions."""

    STATE_KEY = "platform"

    def __init__(self, db_path: str | Path) -> None:
        self.db_path = Path(db_path)
        init_sqlite(self.db_path, wal=True)

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA journal_mode=WAL")
        return conn

    def get_state(self, initial_mode: str | PlatformMode = PlatformMode.SOLO) -> RuntimeState:
        """Return the durable state, creating a healthy initial state once."""
        mode = normalize_mode(initial_mode).value
        conn = self._connect()
        try:
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key = ?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                timestamp = _now()
                conn.execute(
                    """INSERT INTO runtime_state
                       (state_key, current_mode, desired_mode, active_revision,
                        desired_revision, pending_restart, last_known_good_revision,
                        status, updated_at)
                       VALUES (?, ?, ?, 1, 1, 0, 1, 'healthy', ?)""",
                    (self.STATE_KEY, mode, mode, timestamp),
                )
                conn.commit()
                return RuntimeState(mode, mode, 1, 1, False, 1, "healthy", timestamp)
            return self._state_from_row(row)
        finally:
            conn.close()

    @staticmethod
    def _state_from_row(row: sqlite3.Row) -> RuntimeState:
        return RuntimeState(
            current_mode=str(row["current_mode"]),
            desired_mode=str(row["desired_mode"]),
            active_revision=int(row["active_revision"]),
            desired_revision=int(row["desired_revision"]),
            pending_restart=bool(row["pending_restart"]),
            last_known_good_revision=int(row["last_known_good_revision"]),
            status=str(row["status"]),
            updated_at=str(row["updated_at"] or ""),
        )

    def request_mode(
        self,
        mode: str | PlatformMode,
        *,
        requested_by: str = "administrator",
    ) -> tuple[str, RuntimeState]:
        """Persist a desired mode and create one restart-safe transaction."""
        requested_mode = normalize_mode(mode).value
        conn = self._connect()
        transaction_id = str(uuid.uuid4())
        restart_id = str(uuid.uuid4())
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key = ?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                timestamp = _now()
                before = RuntimeState(
                    requested_mode, requested_mode, 1, 1, False, 1, "healthy", timestamp
                )
                conn.execute(
                    """INSERT INTO runtime_state
                       (state_key, current_mode, desired_mode, active_revision,
                        desired_revision, pending_restart, last_known_good_revision,
                        status, updated_at)
                       VALUES (?, ?, ?, 1, 1, 0, 1, 'healthy', ?)""",
                    (self.STATE_KEY, requested_mode, requested_mode, timestamp),
                )
            else:
                before = self._state_from_row(row)

            next_revision = max(before.active_revision, before.desired_revision) + 1
            after = RuntimeState(
                current_mode=before.current_mode,
                desired_mode=requested_mode,
                active_revision=before.active_revision,
                desired_revision=next_revision,
                pending_restart=requested_mode != before.current_mode,
                last_known_good_revision=before.active_revision,
                status="pending_restart" if requested_mode != before.current_mode else "healthy",
                updated_at=_now(),
            )
            # A same-mode request is still journalled, but does not manufacture
            # a restart boundary.
            conn.execute(
                """UPDATE runtime_state SET current_mode=?, desired_mode=?,
                   active_revision=?, desired_revision=?, pending_restart=?,
                   last_known_good_revision=?, status=?, updated_at=?
                   WHERE state_key=?""",
                (
                    after.current_mode,
                    after.desired_mode,
                    after.active_revision,
                    after.desired_revision,
                    int(after.pending_restart),
                    after.last_known_good_revision,
                    after.status,
                    after.updated_at,
                    self.STATE_KEY,
                ),
            )
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, before_revision, after_revision, status,
                    before_state, after_state, rollback_state, logs, created_at)
                   VALUES (?, 'mode.apply', ?, ?, ?, ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    before.active_revision,
                    after.desired_revision,
                    after.status,
                    json.dumps(before.as_dict()),
                    json.dumps(after.as_dict()),
                    json.dumps(before.as_dict()),
                    json.dumps([f"requested_by={requested_by}"]),
                    after.updated_at,
                ),
            )
            if after.pending_restart:
                conn.execute(
                    """INSERT INTO restart_requests
                       (id, transaction_id, reason, requested_by, process_id)
                       VALUES (?, ?, ?, ?, ?)""",
                    (
                        restart_id,
                        transaction_id,
                        f"platform mode changed to {requested_mode}",
                        requested_by,
                        os.getpid(),
                    ),
                )
            conn.commit()
            return transaction_id, after
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def activate_pending(self, *, transaction_id: str | None = None) -> RuntimeState:
        """Commit the desired plan after a successful supervised startup."""
        conn = self._connect()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key = ?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                raise RuntimeError("Runtime state has not been initialised")
            before = self._state_from_row(row)
            active = RuntimeState(
                current_mode=before.desired_mode,
                desired_mode=before.desired_mode,
                active_revision=before.desired_revision,
                desired_revision=before.desired_revision,
                pending_restart=False,
                last_known_good_revision=before.desired_revision,
                status="healthy",
                updated_at=_now(),
            )
            conn.execute(
                """UPDATE runtime_state SET current_mode=?, desired_mode=?,
                   active_revision=?, desired_revision=?, pending_restart=0,
                   last_known_good_revision=?, status='healthy', updated_at=?
                   WHERE state_key=?""",
                (
                    active.current_mode,
                    active.desired_mode,
                    active.active_revision,
                    active.desired_revision,
                    active.last_known_good_revision,
                    active.updated_at,
                    self.STATE_KEY,
                ),
            )
            if transaction_id:
                conn.execute(
                    "UPDATE runtime_transactions SET status='committed', completed_at=? WHERE id=?",
                    (active.updated_at, transaction_id),
                )
                conn.execute(
                    "UPDATE restart_requests SET result='healthy', "
                    "completed_at=? WHERE transaction_id=?",
                    (active.updated_at, transaction_id),
                )
            else:
                conn.execute(
                    """UPDATE runtime_transactions SET status='committed', completed_at=?
                       WHERE status='pending_restart' AND after_revision=?""",
                    (active.updated_at, active.active_revision),
                )
                conn.execute(
                    """UPDATE restart_requests SET result='healthy', completed_at=?
                       WHERE result IS NULL AND transaction_id IN
                         (SELECT id FROM runtime_transactions WHERE after_revision=?)""",
                    (active.updated_at, active.active_revision),
                )
            conn.commit()
            return active
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def mark_failed_health(
        self,
        transaction_id: str,
        diagnostics: dict[str, Any] | None = None,
    ) -> RuntimeState:
        """Mark a pending activation as failed without hiding its diagnostics."""
        conn = self._connect()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key = ?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                raise RuntimeError("Runtime state has not been initialised")

            timestamp = _now()
            conn.execute(
                """UPDATE runtime_state SET status='failed_health', updated_at=?
                   WHERE state_key=?""",
                (timestamp, self.STATE_KEY),
            )
            conn.execute(
                """UPDATE runtime_transactions SET status='failed_health', logs=?, completed_at=?
                   WHERE id=?""",
                (
                    json.dumps([json.dumps(diagnostics or {}, sort_keys=True)]),
                    timestamp,
                    transaction_id,
                ),
            )
            conn.execute(
                """UPDATE restart_requests SET result='failed_health', completed_at=?
                   WHERE transaction_id=?""",
                (timestamp, transaction_id),
            )
            conn.execute(
                """INSERT INTO runtime_health (component, status, diagnostics, checked_at)
                   VALUES ('runtime', 'failed_health', ?, ?)""",
                (json.dumps(diagnostics or {}, sort_keys=True), timestamp),
            )
            conn.commit()
            return self.get_state()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def record_health(
        self,
        component: str,
        status: str,
        diagnostics: dict[str, Any] | None = None,
    ) -> None:
        """Persist one health/readiness observation for operator diagnostics."""
        conn = self._connect()
        try:
            conn.execute(
                """INSERT INTO runtime_health (component, status, diagnostics, checked_at)
                   VALUES (?, ?, ?, ?)""",
                (component, status, json.dumps(diagnostics or {}, sort_keys=True), _now()),
            )
            conn.commit()
        finally:
            conn.close()

    def rollback(self, *, requested_by: str = "administrator") -> tuple[str, RuntimeState]:
        """Restore the last-known-good state and journal the rollback."""
        conn = self._connect()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key = ?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                raise RuntimeError("No runtime state exists to roll back")
            current = self._state_from_row(row)
            prior = conn.execute("""SELECT before_state FROM runtime_transactions
                   WHERE status IN ('pending_restart', 'failed_health', 'committed')
                   ORDER BY created_at DESC LIMIT 1""").fetchone()
            if prior is None:
                raise RuntimeError("No runtime transaction is available to roll back")
            restored = json.loads(prior["before_state"])
            # A pending transaction's desired mode may itself be uncommitted.
            # Rollback always returns to the last active/known-good mode.
            restored["desired_mode"] = restored["current_mode"]
            revision = max(current.active_revision, current.desired_revision) + 1
            after = RuntimeState(
                current_mode=str(restored["current_mode"]),
                desired_mode=str(restored["desired_mode"]),
                active_revision=revision,
                desired_revision=revision,
                pending_restart=False,
                last_known_good_revision=revision,
                status="healthy",
                updated_at=_now(),
            )
            transaction_id = str(uuid.uuid4())
            conn.execute(
                """UPDATE runtime_state SET current_mode=?, desired_mode=?,
                   active_revision=?, desired_revision=?, pending_restart=0,
                   last_known_good_revision=?, status='healthy', updated_at=?
                   WHERE state_key=?""",
                (
                    after.current_mode,
                    after.desired_mode,
                    after.active_revision,
                    after.desired_revision,
                    after.last_known_good_revision,
                    after.updated_at,
                    self.STATE_KEY,
                ),
            )
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, before_revision, after_revision, status,
                    before_state, after_state, rollback_state, logs, created_at, completed_at)
                   VALUES (?, 'mode.rollback', ?, ?, 'committed', ?, ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    current.active_revision,
                    revision,
                    json.dumps(current.as_dict()),
                    json.dumps(after.as_dict()),
                    json.dumps(restored),
                    json.dumps([f"requested_by={requested_by}"]),
                    after.updated_at,
                    after.updated_at,
                ),
            )
            conn.execute(
                """UPDATE runtime_transactions SET status='rolled_back', completed_at=?
                   WHERE status IN ('pending_restart', 'failed_health')""",
                (after.updated_at,),
            )
            conn.commit()
            return transaction_id, after
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def latest_transactions(self, limit: int = 20) -> list[dict[str, Any]]:
        conn = self._connect()
        try:
            rows = conn.execute(
                "SELECT * FROM runtime_transactions ORDER BY created_at DESC LIMIT ?",
                (limit,),
            ).fetchall()
            return [dict(row) for row in rows]
        finally:
            conn.close()

    def get_overrides(self, mode: str | PlatformMode) -> dict[str, Any]:
        """Return the newest durable administrator overrides for one mode."""
        normalized = normalize_mode(mode).value
        conn = self._connect()
        try:
            row = conn.execute(
                "SELECT MAX(revision) AS revision FROM mode_overrides WHERE mode=?",
                (normalized,),
            ).fetchone()
            if row is None or row["revision"] is None:
                return {}
            rows = conn.execute(
                "SELECT setting_path, value, value_type FROM "
                "mode_overrides WHERE mode=? AND revision=?",
                (normalized, int(row["revision"])),
            ).fetchall()
            result: dict[str, Any] = {}
            for item in rows:
                value = item["value"]
                value_type = item["value_type"]
                if value_type in {"bool", "int", "float", "list", "dict"}:
                    try:
                        value = json.loads(value)
                    except json.JSONDecodeError:
                        pass
                result[str(item["setting_path"])] = value
            return result
        finally:
            conn.close()

    def set_overrides(
        self,
        mode: str | PlatformMode,
        values: dict[str, Any],
        *,
        requested_by: str = "administrator",
    ) -> tuple[str, RuntimeState, dict[str, Any]]:
        """Persist one validated override batch as a restart-safe transaction."""
        normalized = normalize_mode(mode).value
        if not values:
            raise ValueError("At least one setting override is required")
        before_overrides = self.get_overrides(normalized)
        merged = {**before_overrides, **values}
        conn = self._connect()
        transaction_id = str(uuid.uuid4())
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM runtime_state WHERE state_key=?", (self.STATE_KEY,)
            ).fetchone()
            if row is None:
                self.get_state(normalized)
                row = conn.execute(
                    "SELECT * FROM runtime_state WHERE state_key=?", (self.STATE_KEY,)
                ).fetchone()
            before = self._state_from_row(row)
            revision = max(before.active_revision, before.desired_revision) + 1
            timestamp = _now()
            for path, value in merged.items():
                if not str(path).strip():
                    raise ValueError("Override setting paths must be non-empty")
                if isinstance(value, bool):
                    value_type = "bool"
                elif isinstance(value, int):
                    value_type = "int"
                elif isinstance(value, float):
                    value_type = "float"
                elif isinstance(value, list):
                    value_type = "list"
                elif isinstance(value, dict):
                    value_type = "dict"
                else:
                    value_type = "string"
                encoded = (
                    json.dumps(value, sort_keys=True) if value_type != "string" else str(value)
                )
                conn.execute(
                    """INSERT INTO mode_overrides
                       (mode, setting_path, value, value_type, source, revision)
                       VALUES (?, ?, ?, ?, ?, ?)""",
                    (normalized, str(path), encoded, value_type, requested_by, revision),
                )
            after = RuntimeState(
                current_mode=before.current_mode,
                desired_mode=before.desired_mode,
                active_revision=before.active_revision,
                desired_revision=revision,
                pending_restart=True,
                last_known_good_revision=before.active_revision,
                status="pending_restart",
                updated_at=timestamp,
            )
            conn.execute(
                """UPDATE runtime_state SET desired_revision=?, pending_restart=1,
                   last_known_good_revision=?, status='pending_restart', updated_at=?
                   WHERE state_key=?""",
                (revision, before.active_revision, timestamp, self.STATE_KEY),
            )
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, before_revision, after_revision, status,
                    before_state, after_state, rollback_state, logs, created_at)
                   VALUES (?, 'settings.override', ?, ?, 'pending_restart', ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    before.active_revision,
                    revision,
                    json.dumps({"mode": normalized, "overrides": before_overrides}, sort_keys=True),
                    json.dumps({"mode": normalized, "overrides": merged}, sort_keys=True),
                    json.dumps({"mode": normalized, "overrides": before_overrides}, sort_keys=True),
                    json.dumps([f"requested_by={requested_by}"], sort_keys=True),
                    timestamp,
                ),
            )
            conn.commit()
            return transaction_id, after, merged
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def effective_plan(self, mode: str | PlatformMode | None = None) -> dict[str, Any]:
        """Build the administrator-visible runtime plan from durable state."""
        # Planning a target must not initialize it as the active mode.
        state = self.get_state()
        selected = normalize_mode(mode or state.desired_mode)
        plan = get_mode_preset(selected).as_dict()
        plan.update(
            {
                "current_mode": state.current_mode,
                "desired_mode": state.desired_mode,
                "active_revision": state.active_revision,
                "desired_revision": state.desired_revision,
                "pending_restart": state.pending_restart,
                "status": state.status,
            }
        )
        return plan


def read_persisted_mode(db_path: str | Path) -> str | None:
    """Read desired mode without creating a database during config loading."""
    path = Path(db_path)
    if not path.is_file():
        return None
    try:
        conn = sqlite3.connect(str(path))
        row = conn.execute(
            "SELECT desired_mode FROM runtime_state WHERE state_key = ?", (ConfigStore.STATE_KEY,)
        ).fetchone()
        conn.close()
        return str(row[0]) if row else None
    except sqlite3.Error:
        logger.debug("No readable persisted runtime mode at %s", path, exc_info=True)
        return None


__all__ = ["ConfigStore", "RuntimeState", "read_persisted_mode"]
