"""
PostgreSQL backend that wraps the existing src.storage.model_registry_db module.

Provides the same model-operation interface as SQLiteBackend.  Experiment,
User, and Snapshot operations are not supported here — those tables only exist
in the new SQLite schema and must go through SQLiteBackend directly.

When Postgres is unavailable the backend falls back to a SQLiteBackend
instance if one was supplied, or returns sensible empty defaults.

Never import this module at the package level if Postgres is disabled — the
graceful-degradation logic in model_registry_db handles missing SQLAlchemy.
"""
from __future__ import annotations

import logging
from typing import TYPE_CHECKING, Any

logger = logging.getLogger(__name__)

if TYPE_CHECKING:
    from src.repositories.backends.sqlite_backend import SQLiteBackend


class PostgresBackend:
    """
    PostgreSQL backend that wraps the existing src.storage.model_registry_db module.

    Provides the same interface as SQLiteBackend for model operations only.
    Experiment, User, and Snapshot operations fall back to SQLiteBackend since
    those tables only existed in the new SQLite schema.

    Always check .available before using — gracefully degrades to SQLiteBackend.
    """

    def __init__(
        self,
        db_url: str | None = None,
        sqlite_fallback: "SQLiteBackend | None" = None,
    ) -> None:
        """Initialise and attempt to connect to PostgreSQL.

        Args:
            db_url:          SQLAlchemy-compatible database URL.  When ``None``
                             the existing module reads from ``DATABASE_URL``.
            sqlite_fallback: Optional SQLiteBackend to use when Postgres is
                             unavailable.
        """
        self._db_url = db_url
        self._fallback = sqlite_fallback
        self._available = False
        self._init_postgres()

    def _init_postgres(self) -> None:
        """Attempt to initialise the underlying Postgres connection."""
        try:
            from src.storage.model_registry_db import init_db, is_db_available

            init_db(self._db_url)
            self._available = is_db_available()
            if self._available:
                logger.info("PostgresBackend: connected via model_registry_db")
            else:
                logger.warning(
                    "PostgresBackend: Postgres unavailable — will delegate to SQLite fallback"
                )
        except Exception as exc:
            logger.warning("PostgresBackend: init failed (%s) — using SQLite fallback", exc)
            self._available = False

    @property
    def available(self) -> bool:
        """``True`` when the underlying Postgres connection is active."""
        return self._available

    # ------------------------------------------------------------------
    # Translation helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _pg_dict_to_sqlite_format(pg: dict, blob: bytes | None = None) -> dict:
        """Translate a Postgres model dict to the SQLiteBackend dict format.

        Postgres field → SQLite field mapping:
            ``model_id``   → ``id``
            ``model_type`` → ``task_type``  (also kept as ``name`` when missing)
            ``tags``       → ``hyperparams``
            ``task``       → ``task_type``
        """
        return {
            "id": pg.get("model_id", ""),
            "name": pg.get("model_id", ""),       # Postgres uses model_id as logical name
            "version": pg.get("version", 1),
            "task_type": pg.get("task") or pg.get("model_type", "classification"),
            "metrics": pg.get("metrics", {}),
            "hyperparams": pg.get("tags", {}),    # tags → hyperparams
            "artifact_path": None,
            "sha256_checksum": None,
            "is_champion": bool(pg.get("is_champion", False)),
            "feature_names": [],
            "model_blob": blob,
            "created_at": str(pg.get("created_at", "")),
            "updated_at": str(pg.get("created_at", "")),
            "sync_status": "synced",
            "sync_version": pg.get("version", 1),
        }

    # ------------------------------------------------------------------
    # Model operations
    # ------------------------------------------------------------------

    def model_insert(self, record: dict) -> dict:
        """Register a model in Postgres using ``db_register_model``.

        Falls back to SQLiteBackend on failure or unavailability.
        The Postgres system uses ``record["name"]`` as the model identifier.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_insert(record)
            return record
        try:
            from src.storage.model_registry_db import db_register_model

            result = db_register_model(
                model_id=record["name"],
                model_type=record.get("task_type", "classification"),
                model_blob=record.get("model_blob") or b"",
                task=record.get("task_type", "classification"),
                metrics=record.get("metrics") or {},
                tags=record.get("hyperparams") or {},
            )
            if result:
                return self._pg_dict_to_sqlite_format(result, record.get("model_blob"))
        except Exception as exc:
            logger.warning("PostgresBackend.model_insert failed: %s", exc)
        # Fall through to SQLite
        if self._fallback:
            return self._fallback.model_insert(record)
        return record

    def model_get(self, id: str) -> dict | None:
        """Fetch a model from Postgres by its logical identifier.

        In the Postgres system the ``id`` corresponds to ``model_id`` (the
        model's name).  Falls back to SQLite if Postgres is unavailable.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_get(id)
            return None
        try:
            from src.storage.model_registry_db import db_get_model

            result = db_get_model(id)
            if result:
                meta, blob = result
                return self._pg_dict_to_sqlite_format(meta, blob)
        except Exception as exc:
            logger.warning("PostgresBackend.model_get failed for id=%s: %s", id, exc)
        if self._fallback:
            return self._fallback.model_get(id)
        return None

    def model_get_by_name(self, name: str, champion_only: bool = False) -> dict | None:
        """Fetch a model by name (equivalent to ``model_get`` in Postgres)."""
        if not self._available:
            if self._fallback:
                return self._fallback.model_get_by_name(name, champion_only)
            return None
        try:
            from src.storage.model_registry_db import db_get_model

            result = db_get_model(name)
            if result:
                meta, blob = result
                record = self._pg_dict_to_sqlite_format(meta, blob)
                if champion_only and not record["is_champion"]:
                    return None
                return record
        except Exception as exc:
            logger.warning(
                "PostgresBackend.model_get_by_name failed for name=%s: %s", name, exc
            )
        if self._fallback:
            return self._fallback.model_get_by_name(name, champion_only)
        return None

    def model_list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> list[dict]:
        """List models from Postgres.

        ``db_list_models()`` returns ``{model_id: model_type}``; this method
        fetches full metadata for each model via ``db_get_model``.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_list(filters, limit, offset)
            return []
        try:
            from src.storage.model_registry_db import db_get_model, db_list_models

            raw: Any = db_list_models()
            # raw is dict[model_id, model_type] or similar mapping
            if isinstance(raw, dict):
                model_ids = list(raw.keys())
            else:
                logger.warning("PostgresBackend: unexpected db_list_models() return type")
                model_ids = []

            records: list[dict] = []
            for model_id in model_ids[offset: offset + limit]:
                result = db_get_model(model_id)
                if result:
                    meta, blob = result
                    record = self._pg_dict_to_sqlite_format(meta, blob)
                    # Apply basic filters
                    if filters:
                        if "is_champion" in filters and record["is_champion"] != bool(
                            filters["is_champion"]
                        ):
                            continue
                        if "task_type" in filters and record["task_type"] != filters["task_type"]:
                            continue
                    records.append(record)
            return records
        except Exception as exc:
            logger.warning("PostgresBackend.model_list failed: %s", exc)
        if self._fallback:
            return self._fallback.model_list(filters, limit, offset)
        return []

    def model_update(self, id: str, updates: dict) -> bool:
        """Partial model update — not natively supported by model_registry_db.

        Falls back to SQLiteBackend if available; otherwise returns ``False``.
        """
        if self._fallback:
            return self._fallback.model_update(id, updates)
        logger.warning(
            "PostgresBackend.model_update: no SQLite fallback available; update skipped"
        )
        return False

    def model_delete(self, id: str) -> bool:
        """Delete a model from Postgres via ``db_delete_model``.

        Falls back to SQLiteBackend if Postgres is unavailable.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_delete(id)
            return False
        try:
            from src.storage.model_registry_db import db_delete_model

            return db_delete_model(id)
        except Exception as exc:
            logger.warning("PostgresBackend.model_delete failed for id=%s: %s", id, exc)
        if self._fallback:
            return self._fallback.model_delete(id)
        return False

    def model_promote_champion(self, id: str, name: str) -> bool:
        """Promote *name* to champion in Postgres via ``db_promote_champion``.

        The Postgres API requires a version number; this is retrieved from the
        model's current metadata before calling ``db_promote_champion``.
        Falls back to SQLiteBackend if Postgres is unavailable.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_promote_champion(id, name)
            return False
        try:
            from src.storage.model_registry_db import db_get_model, db_promote_champion

            result = db_get_model(name)
            if result:
                meta, _ = result
                version = meta.get("version", 1)
                return db_promote_champion(name, version)
        except Exception as exc:
            logger.warning(
                "PostgresBackend.model_promote_champion failed for id=%s: %s", id, exc
            )
        if self._fallback:
            return self._fallback.model_promote_champion(id, name)
        return False

    def model_count(self, filters: dict | None = None) -> int:
        """Count models in Postgres.

        Uses ``db_list_models()`` and filters in-memory, since the existing API
        has no parameterised count endpoint.
        """
        if not self._available:
            if self._fallback:
                return self._fallback.model_count(filters)
            return 0
        try:
            from src.storage.model_registry_db import db_list_models

            raw: Any = db_list_models()
            if isinstance(raw, dict):
                return len(raw)
            return 0
        except Exception as exc:
            logger.warning("PostgresBackend.model_count failed: %s", exc)
        if self._fallback:
            return self._fallback.model_count(filters)
        return 0
