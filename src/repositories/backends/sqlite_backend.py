"""
Low-level SQLite CRUD helper for the Aimran repository layer.

Each public method opens a fresh connection, executes its query, closes the
connection, and returns a plain dict (or list of dicts).  No shared state is
kept between calls, making the backend thread-safe by default.

The database schema must already be initialised via
``src.db.sqlite_schema.init_sqlite()`` before any method is called.
"""

from __future__ import annotations

import hashlib
import json
import logging
import sqlite3
import uuid
import zlib
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

logger = logging.getLogger(__name__)

# Whitelisted column names for dynamic filter/update clause construction.
# Values are always passed through parameterised placeholders (?).
_MODEL_FILTER_COLS: frozenset[str] = frozenset(
    {"task_type", "is_champion", "name", "sync_status", "version"}
)
_MODEL_UPDATE_COLS: frozenset[str] = frozenset(
    {
        "name",
        "version",
        "task_type",
        "metrics",
        "hyperparams",
        "artifact_path",
        "sha256_checksum",
        "is_champion",
        "feature_names",
        "model_blob",
        "updated_at",
        "sync_status",
        "sync_version",
    }
)
_USER_UPDATE_COLS: frozenset[str] = frozenset(
    {"username", "email", "password_hash", "role", "is_active"}
)


class SQLiteBackend:
    """
    Low-level SQLite CRUD helper.

    Each method opens a fresh connection (thread-safe, no shared state).
    The schema is created by src.db.sqlite_schema.init_sqlite() before use.
    """

    def __init__(self, db_path: str | Path) -> None:
        """Initialise with the path to the SQLite database file.

        Args:
            db_path: Filesystem path to the ``.db`` file created by
                     ``src.db.sqlite_schema.init_sqlite()``.
        """
        self._db_path = str(db_path)

    # ------------------------------------------------------------------
    # Internal helpers
    # ------------------------------------------------------------------

    def _connect(self) -> sqlite3.Connection:
        """Open connection with WAL + foreign keys + row_factory."""
        conn = sqlite3.connect(self._db_path, check_same_thread=False)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA journal_mode=WAL")
        return conn

    @staticmethod
    def _now() -> str:
        """Return current UTC time as ISO-8601 string."""
        return datetime.now(timezone.utc).isoformat()

    # ------------------------------------------------------------------
    # Model registry operations
    # ------------------------------------------------------------------

    def model_insert(self, record: dict) -> dict:
        """Insert a new model record; auto-generates ``id`` and timestamps.

        JSON fields (``metrics``, ``hyperparams``, ``feature_names``) are
        serialised on write.  The stored row is fetched and returned so that
        any DB-generated defaults are included.
        """
        row: dict[str, Any] = dict(record)
        if not row.get("id"):
            row["id"] = str(uuid.uuid4())
        now = self._now()
        row.setdefault("created_at", now)
        row["updated_at"] = now
        row["metrics"] = json.dumps(row.get("metrics") or {})
        row["hyperparams"] = json.dumps(row.get("hyperparams") or {})
        row["feature_names"] = json.dumps(row.get("feature_names") or [])
        row.setdefault("version", 1)
        row.setdefault("task_type", "classification")
        row.setdefault("is_champion", 0)
        row.setdefault("sync_status", "local")
        row.setdefault("sync_version", 0)

        sql = (
            "INSERT INTO model_registry "
            "(id, name, version, task_type, metrics, hyperparams, artifact_path, "
            "sha256_checksum, is_champion, feature_names, model_blob, "
            "created_at, updated_at, sync_status, sync_version) "
            "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)"
        )
        try:
            conn = self._connect()
            with conn:
                conn.execute(
                    sql,
                    (
                        row["id"],
                        row["name"],
                        row["version"],
                        row["task_type"],
                        row["metrics"],
                        row["hyperparams"],
                        row.get("artifact_path"),
                        row.get("sha256_checksum"),
                        row["is_champion"],
                        row["feature_names"],
                        row.get("model_blob"),
                        row["created_at"],
                        row["updated_at"],
                        row["sync_status"],
                        row["sync_version"],
                    ),
                )
            conn.close()
            return self.model_get(row["id"]) or row
        except Exception as exc:
            logger.error("model_insert failed: %s", exc)
            return row

    def model_get(self, id: str) -> dict | None:
        """Fetch a single model record by primary key ``id``."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM model_registry WHERE id = ?", (id,)).fetchone()
            conn.close()
            return self._model_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("model_get failed for id=%s: %s", id, exc)
            return None

    def model_get_by_name(self, name: str, champion_only: bool = False) -> dict | None:
        """Fetch a model by name.

        Args:
            name:          The model's registered name.
            champion_only: When ``True`` return only the champion version.
        """
        try:
            conn = self._connect()
            if champion_only:
                row = conn.execute(
                    "SELECT * FROM model_registry WHERE name = ? AND is_champion = 1",
                    (name,),
                ).fetchone()
            else:
                row = conn.execute(
                    "SELECT * FROM model_registry WHERE name = ? " "ORDER BY version DESC LIMIT 1",
                    (name,),
                ).fetchone()
            conn.close()
            return self._model_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("model_get_by_name failed for name=%s: %s", name, exc)
            return None

    def model_list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> list[dict]:
        """List model records, optionally filtered by whitelisted column values.

        Supported filter keys: ``task_type``, ``is_champion``, ``name``,
        ``sync_status``, ``version``.
        """
        try:
            conn = self._connect()
            conditions: list[str] = []
            params: list[Any] = []
            if filters:
                for key, val in filters.items():
                    if key in _MODEL_FILTER_COLS:
                        conditions.append(key + " = ?")
                        if key == "is_champion":
                            params.append(1 if val else 0)
                        else:
                            params.append(val)
            where = ("WHERE " + " AND ".join(conditions)) if conditions else ""
            params.extend([limit, offset])
            rows = conn.execute(
                "SELECT * FROM model_registry "
                + where
                + " ORDER BY created_at DESC LIMIT ? OFFSET ?",
                params,
            ).fetchall()
            conn.close()
            return [self._model_row_to_dict(r) for r in rows]
        except Exception as exc:
            logger.error("model_list failed: %s", exc)
            return []

    def model_update(self, id: str, updates: dict) -> bool:
        """Apply a partial update to a model record.

        Only keys listed in ``_MODEL_UPDATE_COLS`` are applied; others are
        silently ignored.  JSON fields are serialised automatically.
        """
        safe = {k: v for k, v in updates.items() if k in _MODEL_UPDATE_COLS}
        if not safe:
            return False
        if "metrics" in safe and isinstance(safe["metrics"], dict):
            safe["metrics"] = json.dumps(safe["metrics"])
        if "hyperparams" in safe and isinstance(safe["hyperparams"], dict):
            safe["hyperparams"] = json.dumps(safe["hyperparams"])
        if "feature_names" in safe and isinstance(safe["feature_names"], list):
            safe["feature_names"] = json.dumps(safe["feature_names"])
        safe["updated_at"] = self._now()
        try:
            conn = self._connect()
            set_clause = ", ".join(k + " = ?" for k in safe)
            params: list[Any] = list(safe.values())
            params.append(id)
            cursor = conn.execute(
                "UPDATE model_registry SET " + set_clause + " WHERE id = ?",
                params,
            )
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("model_update failed for id=%s: %s", id, exc)
            return False

    def model_delete(self, id: str) -> bool:
        """Delete a model record by primary key."""
        try:
            conn = self._connect()
            cursor = conn.execute("DELETE FROM model_registry WHERE id = ?", (id,))
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("model_delete failed for id=%s: %s", id, exc)
            return False

    def model_promote_champion(self, id: str, name: str) -> bool:
        """Promote *id* to champion, demoting all other versions of *name*.

        Runs both UPDATE statements in a single transaction.
        """
        try:
            conn = self._connect()
            with conn:
                conn.execute(
                    "UPDATE model_registry SET is_champion = 0 WHERE name = ?",
                    (name,),
                )
                cursor = conn.execute(
                    "UPDATE model_registry SET is_champion = 1 WHERE id = ?",
                    (id,),
                )
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("model_promote_champion failed for id=%s: %s", id, exc)
            return False

    def model_count(self, filters: dict | None = None) -> int:
        """Count model records matching *filters* (same keys as ``model_list``)."""
        try:
            conn = self._connect()
            conditions: list[str] = []
            params: list[Any] = []
            if filters:
                for key, val in filters.items():
                    if key in _MODEL_FILTER_COLS:
                        conditions.append(key + " = ?")
                        params.append(1 if (key == "is_champion" and val) else val)
            where = ("WHERE " + " AND ".join(conditions)) if conditions else ""
            row = conn.execute("SELECT COUNT(*) FROM model_registry " + where, params).fetchone()
            conn.close()
            return int(row[0]) if row else 0
        except Exception as exc:
            logger.error("model_count failed: %s", exc)
            return 0

    def _model_row_to_dict(self, row: sqlite3.Row) -> dict:
        """Convert a SQLite Row to a plain dict, deserialising JSON fields."""
        d = dict(row)
        for field_name in ("metrics", "hyperparams"):
            if isinstance(d.get(field_name), str):
                try:
                    d[field_name] = json.loads(d[field_name])
                except (json.JSONDecodeError, TypeError):
                    d[field_name] = {}
        if isinstance(d.get("feature_names"), str):
            try:
                d["feature_names"] = json.loads(d["feature_names"])
            except (json.JSONDecodeError, TypeError):
                d["feature_names"] = []
        d["is_champion"] = bool(d.get("is_champion", 0))
        return d

    # ------------------------------------------------------------------
    # Experiment operations
    # ------------------------------------------------------------------

    def experiment_insert(self, record: dict) -> dict:
        """Insert a new experiment record."""
        row: dict[str, Any] = dict(record)
        if not row.get("id"):
            row["id"] = str(uuid.uuid4())
        row.setdefault("created_at", self._now())
        row.setdefault("sync_status", "local")
        row["tags"] = json.dumps(row.get("tags") or [])
        sql = (
            "INSERT INTO experiments (id, name, description, tags, created_at, sync_status) "
            "VALUES (?, ?, ?, ?, ?, ?)"
        )
        try:
            conn = self._connect()
            with conn:
                conn.execute(
                    sql,
                    (
                        row["id"],
                        row["name"],
                        row.get("description", ""),
                        row["tags"],
                        row["created_at"],
                        row["sync_status"],
                    ),
                )
            conn.close()
            return self.experiment_get(row["id"]) or row
        except Exception as exc:
            logger.error("experiment_insert failed: %s", exc)
            return row

    def experiment_get(self, id: str) -> dict | None:
        """Fetch an experiment by primary key."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM experiments WHERE id = ?", (id,)).fetchone()
            conn.close()
            return self._experiment_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("experiment_get failed for id=%s: %s", id, exc)
            return None

    def experiment_get_by_name(self, name: str) -> dict | None:
        """Fetch an experiment by its unique name."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM experiments WHERE name = ?", (name,)).fetchone()
            conn.close()
            return self._experiment_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("experiment_get_by_name failed for name=%s: %s", name, exc)
            return None

    def experiment_list(self, limit: int = 100, offset: int = 0) -> list[dict]:
        """List all experiments, newest first, with pagination."""
        try:
            conn = self._connect()
            rows = conn.execute(
                "SELECT * FROM experiments ORDER BY created_at DESC LIMIT ? OFFSET ?",
                (limit, offset),
            ).fetchall()
            conn.close()
            return [self._experiment_row_to_dict(r) for r in rows]
        except Exception as exc:
            logger.error("experiment_list failed: %s", exc)
            return []

    def experiment_delete(self, id: str) -> bool:
        """Delete an experiment by primary key (runs cascade-deleted by FK)."""
        try:
            conn = self._connect()
            cursor = conn.execute("DELETE FROM experiments WHERE id = ?", (id,))
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("experiment_delete failed for id=%s: %s", id, exc)
            return False

    def experiment_count(self) -> int:
        """Count all experiments."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT COUNT(*) FROM experiments").fetchone()
            conn.close()
            return int(row[0]) if row else 0
        except Exception as exc:
            logger.error("experiment_count failed: %s", exc)
            return 0

    def _experiment_row_to_dict(self, row: sqlite3.Row) -> dict:
        d = dict(row)
        if isinstance(d.get("tags"), str):
            try:
                d["tags"] = json.loads(d["tags"])
            except (json.JSONDecodeError, TypeError):
                d["tags"] = []
        return d

    # ------------------------------------------------------------------
    # Run operations
    # ------------------------------------------------------------------

    def run_insert(self, record: dict) -> dict:
        """Insert a new experiment run record."""
        row: dict[str, Any] = dict(record)
        if not row.get("id"):
            row["id"] = str(uuid.uuid4())
        row.setdefault("start_time", self._now())
        row.setdefault("status", "running")
        row.setdefault("sync_status", "local")
        row["parameters"] = json.dumps(row.get("parameters") or {})
        row["metrics"] = json.dumps(row.get("metrics") or {})
        sql = (
            "INSERT INTO experiment_runs "
            "(id, experiment_id, parameters, metrics, status, start_time, end_time, sync_status) "
            "VALUES (?, ?, ?, ?, ?, ?, ?, ?)"
        )
        try:
            conn = self._connect()
            with conn:
                conn.execute(
                    sql,
                    (
                        row["id"],
                        row["experiment_id"],
                        row["parameters"],
                        row["metrics"],
                        row["status"],
                        row["start_time"],
                        row.get("end_time"),
                        row["sync_status"],
                    ),
                )
            conn.close()
            return self.run_get(row["id"]) or row
        except Exception as exc:
            logger.error("run_insert failed: %s", exc)
            return row

    def run_get(self, id: str) -> dict | None:
        """Fetch a run by primary key."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM experiment_runs WHERE id = ?", (id,)).fetchone()
            conn.close()
            return self._run_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("run_get failed for id=%s: %s", id, exc)
            return None

    def run_list(self, experiment_id: str, limit: int = 100) -> list[dict]:
        """List runs for a given experiment, newest first."""
        try:
            conn = self._connect()
            rows = conn.execute(
                "SELECT * FROM experiment_runs WHERE experiment_id = ? "
                "ORDER BY start_time DESC LIMIT ?",
                (experiment_id, limit),
            ).fetchall()
            conn.close()
            return [self._run_row_to_dict(r) for r in rows]
        except Exception as exc:
            logger.error("run_list failed for experiment_id=%s: %s", experiment_id, exc)
            return []

    def run_update_status(
        self,
        id: str,
        status: str,
        end_time: str | None = None,
        metrics: dict | None = None,
    ) -> bool:
        """Update a run's status, optionally recording its end_time and metrics."""
        try:
            conn = self._connect()
            updates: dict[str, Any] = {"status": status}
            if end_time is not None:
                updates["end_time"] = end_time
            if metrics is not None:
                updates["metrics"] = json.dumps(metrics)
            set_clause = ", ".join(k + " = ?" for k in updates)
            params: list[Any] = list(updates.values())
            params.append(id)
            cursor = conn.execute(
                "UPDATE experiment_runs SET " + set_clause + " WHERE id = ?",
                params,
            )
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("run_update_status failed for id=%s: %s", id, exc)
            return False

    def _run_row_to_dict(self, row: sqlite3.Row) -> dict:
        d = dict(row)
        for field_name in ("parameters", "metrics"):
            if isinstance(d.get(field_name), str):
                try:
                    d[field_name] = json.loads(d[field_name])
                except (json.JSONDecodeError, TypeError):
                    d[field_name] = {}
        return d

    # ------------------------------------------------------------------
    # User operations
    # ------------------------------------------------------------------

    def user_insert(self, record: dict) -> dict:
        """Insert a new user record."""
        row: dict[str, Any] = dict(record)
        if not row.get("id"):
            row["id"] = str(uuid.uuid4())
        row.setdefault("created_at", self._now())
        row.setdefault("role", "DATA_SCIENTIST")
        row.setdefault("is_active", 1)
        sql = (
            "INSERT INTO users (id, username, email, password_hash, role, is_active, created_at) "
            "VALUES (?, ?, ?, ?, ?, ?, ?)"
        )
        try:
            conn = self._connect()
            with conn:
                conn.execute(
                    sql,
                    (
                        row["id"],
                        row["username"],
                        row.get("email", ""),
                        row["password_hash"],
                        row["role"],
                        1 if row["is_active"] else 0,
                        row["created_at"],
                    ),
                )
            conn.close()
            return self.user_get(row["id"]) or row
        except Exception as exc:
            logger.error("user_insert failed: %s", exc)
            return row

    def user_get(self, id: str) -> dict | None:
        """Fetch a user by primary key."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM users WHERE id = ?", (id,)).fetchone()
            conn.close()
            return self._user_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("user_get failed for id=%s: %s", id, exc)
            return None

    def user_get_by_username(self, username: str) -> dict | None:
        """Fetch a user by unique username."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT * FROM users WHERE username = ?", (username,)).fetchone()
            conn.close()
            return self._user_row_to_dict(row) if row else None
        except Exception as exc:
            logger.error("user_get_by_username failed for username=%s: %s", username, exc)
            return None

    def user_list(self, limit: int = 100) -> list[dict]:
        """List users ordered by creation date, newest first."""
        try:
            conn = self._connect()
            rows = conn.execute(
                "SELECT * FROM users ORDER BY created_at DESC LIMIT ?", (limit,)
            ).fetchall()
            conn.close()
            return [self._user_row_to_dict(r) for r in rows]
        except Exception as exc:
            logger.error("user_list failed: %s", exc)
            return []

    def user_update(self, id: str, updates: dict) -> bool:
        """Apply a partial update to a user record.

        Only keys in ``_USER_UPDATE_COLS`` are applied; others are ignored.
        """
        safe = {k: v for k, v in updates.items() if k in _USER_UPDATE_COLS}
        if not safe:
            return False
        if "is_active" in safe:
            safe["is_active"] = 1 if safe["is_active"] else 0
        try:
            conn = self._connect()
            set_clause = ", ".join(k + " = ?" for k in safe)
            params: list[Any] = list(safe.values())
            params.append(id)
            cursor = conn.execute(
                "UPDATE users SET " + set_clause + " WHERE id = ?",
                params,
            )
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("user_update failed for id=%s: %s", id, exc)
            return False

    def user_delete(self, id: str) -> bool:
        """Delete a user by primary key."""
        try:
            conn = self._connect()
            cursor = conn.execute("DELETE FROM users WHERE id = ?", (id,))
            conn.commit()
            conn.close()
            return cursor.rowcount > 0
        except Exception as exc:
            logger.error("user_delete failed for id=%s: %s", id, exc)
            return False

    def user_count(self) -> int:
        """Count all user records."""
        try:
            conn = self._connect()
            row = conn.execute("SELECT COUNT(*) FROM users").fetchone()
            conn.close()
            return int(row[0]) if row else 0
        except Exception as exc:
            logger.error("user_count failed: %s", exc)
            return 0

    def _user_row_to_dict(self, row: sqlite3.Row) -> dict:
        d = dict(row)
        d["is_active"] = bool(d.get("is_active", 1))
        return d

    # ------------------------------------------------------------------
    # File snapshot operations (AI agent undo journal)
    # ------------------------------------------------------------------

    def snapshot_insert(
        self, file_path: str, content: bytes, session_id: str, operation: str
    ) -> int:
        """Store a zlib-compressed snapshot of a file for undo/rollback.

        Args:
            file_path:  Workspace-relative path of the file.
            content:    Raw file bytes (will be compressed with zlib).
            session_id: Identifier of the agent session that triggered the edit.
            operation:  One of ``'edit'``, ``'create'``, or ``'delete'``.

        Returns:
            The ``ROWID`` of the inserted snapshot (``0`` on failure).
        """
        content_hash = hashlib.sha256(content).hexdigest()
        compressed = zlib.compress(content, level=6)
        sql = (
            "INSERT INTO file_snapshots "
            "(file_path, content_hash, content, agent_session_id, operation) "
            "VALUES (?, ?, ?, ?, ?)"
        )
        try:
            conn = self._connect()
            cursor = conn.execute(sql, (file_path, content_hash, compressed, session_id, operation))
            conn.commit()
            rowid = cursor.lastrowid
            conn.close()
            return rowid or 0
        except Exception as exc:
            logger.error("snapshot_insert failed: %s", exc)
            return 0

    def snapshot_list(
        self,
        file_path: str | None = None,
        session_id: str | None = None,
        limit: int = 20,
    ) -> list[dict]:
        """List snapshot metadata (content excluded) filtered by path/session.

        Args:
            file_path:  When set, restrict to snapshots for this path.
            session_id: When set, restrict to snapshots from this session.
            limit:      Maximum number of results (newest first).
        """
        conditions: list[str] = []
        params: list[Any] = []
        if file_path:
            conditions.append("file_path = ?")
            params.append(file_path)
        if session_id:
            conditions.append("agent_session_id = ?")
            params.append(session_id)
        where = ("WHERE " + " AND ".join(conditions)) if conditions else ""
        params.append(limit)
        try:
            conn = self._connect()
            rows = conn.execute(
                "SELECT id, file_path, content_hash, agent_session_id, operation, created_at "
                "FROM file_snapshots " + where + " ORDER BY created_at DESC LIMIT ?",
                params,
            ).fetchall()
            conn.close()
            return [dict(r) for r in rows]
        except Exception as exc:
            logger.error("snapshot_list failed: %s", exc)
            return []

    def snapshot_get(self, snapshot_id: int) -> dict | None:
        """Fetch a snapshot by ``id``, decompressing its content field.

        Returns ``None`` if the snapshot does not exist.
        """
        try:
            conn = self._connect()
            row = conn.execute(
                "SELECT * FROM file_snapshots WHERE id = ?", (snapshot_id,)
            ).fetchone()
            conn.close()
            if row is None:
                return None
            d = dict(row)
            raw = d.get("content")
            if isinstance(raw, (bytes, bytearray)) and raw:
                try:
                    d["content"] = zlib.decompress(raw)
                except zlib.error:
                    pass  # already uncompressed or corrupted — return as-is
            return d
        except Exception as exc:
            logger.error("snapshot_get failed for id=%s: %s", snapshot_id, exc)
            return None

    # ------------------------------------------------------------------
    # Metrics time-series
    # ------------------------------------------------------------------

    def metric_insert(self, name: str, value: float, labels: dict | None = None) -> None:
        """Record a single metric data point.

        Args:
            name:   Metric name (e.g. ``"training.accuracy"``).
            value:  Numeric measurement.
            labels: Optional key/value metadata (serialised as JSON).
        """
        labels_json = json.dumps(labels or {})
        try:
            conn = self._connect()
            conn.execute(
                "INSERT INTO metrics (name, value, labels) VALUES (?, ?, ?)",
                (name, value, labels_json),
            )
            conn.commit()
            conn.close()
        except Exception as exc:
            logger.error("metric_insert failed for name=%s: %s", name, exc)

    def metric_query(
        self,
        name: str,
        since: str | None = None,
        limit: int = 1000,
    ) -> list[dict]:
        """Query metric time-series, optionally filtering by a start timestamp.

        Args:
            name:  Metric name to retrieve.
            since: ISO-8601 datetime string; return only points at or after.
            limit: Maximum number of data points to return.
        """
        try:
            conn = self._connect()
            if since:
                rows = conn.execute(
                    "SELECT * FROM metrics WHERE name = ? AND timestamp >= ? "
                    "ORDER BY timestamp DESC LIMIT ?",
                    (name, since, limit),
                ).fetchall()
            else:
                rows = conn.execute(
                    "SELECT * FROM metrics WHERE name = ? " "ORDER BY timestamp DESC LIMIT ?",
                    (name, limit),
                ).fetchall()
            conn.close()
            result: list[dict] = []
            for r in rows:
                d = dict(r)
                if isinstance(d.get("labels"), str):
                    try:
                        d["labels"] = json.loads(d["labels"])
                    except (json.JSONDecodeError, TypeError):
                        d["labels"] = {}
                result.append(d)
            return result
        except Exception as exc:
            logger.error("metric_query failed for name=%s: %s", name, exc)
            return []

    # ── Sync queue operations ────────────────────────────────────────────────────

    def sync_enqueue(
        self,
        entity_type: str,
        entity_id: str,
        operation: str,
        payload: dict,
    ) -> int:
        """Add an entry to sync_queue for offline-to-online reconciliation.

        Args:
            entity_type: "model" | "experiment" | "run" | "artifact"
            entity_id:   The entity's primary key.
            operation:   "create" | "update" | "delete"
            payload:     Metadata dict (no binary blobs; stored as JSON).

        Returns:
            The rowid of the new sync_queue entry.
        """
        import json as _json

        conn = self._connect()
        try:
            cursor = conn.execute(
                "INSERT INTO sync_queue (entity_type, entity_id, operation, payload) "
                "VALUES (?, ?, ?, ?)",
                (entity_type, entity_id, operation, _json.dumps(payload)),
            )
            conn.commit()
            return cursor.lastrowid or 0
        except Exception as exc:
            logger.warning("sync_enqueue failed for %s/%s: %s", entity_type, entity_id, exc)
            return 0
        finally:
            conn.close()

    def sync_get_pending(self, limit: int = 100) -> list[dict]:
        """Return up to *limit* unsynced sync_queue entries, oldest first."""
        conn = self._connect()
        try:
            rows = conn.execute(
                "SELECT id, entity_type, entity_id, operation, payload, created_at "
                "FROM sync_queue WHERE synced_at IS NULL ORDER BY created_at ASC LIMIT ?",
                (limit,),
            ).fetchall()
            return [dict(r) for r in rows]
        except Exception as exc:
            logger.warning("sync_get_pending failed: %s", exc)
            return []
        finally:
            conn.close()

    def sync_mark_synced(self, queue_id: int) -> None:
        """Mark a sync_queue entry as successfully synced."""
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE sync_queue SET synced_at = datetime('now') WHERE id = ?",
                (queue_id,),
            )
            conn.commit()
        except Exception as exc:
            logger.warning("sync_mark_synced failed for queue_id=%s: %s", queue_id, exc)
        finally:
            conn.close()

    def sync_mark_conflict(self, queue_id: int, remote_payload_json: str) -> None:
        """Mark a sync_queue entry as conflicted, storing the remote payload."""
        conn = self._connect()
        try:
            conn.execute(
                "UPDATE sync_queue SET payload = json_patch(payload, ?) WHERE id = ?",
                (
                    '{"_conflict_remote": ' + remote_payload_json + "}",
                    queue_id,
                ),
            )
            conn.commit()
        except Exception:
            # json_patch may not be available in all SQLite builds — fall back to note
            try:
                conn.execute(
                    "UPDATE sync_queue SET payload = ? WHERE id = ?",
                    ('{"_conflict": true, "_remote": ' + remote_payload_json + "}", queue_id),
                )
                conn.commit()
            except Exception as exc2:
                logger.warning("sync_mark_conflict fallback failed: %s", exc2)
        finally:
            conn.close()
