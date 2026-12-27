"""
Model registry repository — the primary interface for registering, querying,
and promoting ML models in the Aimran Data Science Lab.

Backed by SQLiteBackend (solo/dev profiles) or PostgresBackend (production).
All data flows through the ``ModelRecord`` dataclass.
"""

from __future__ import annotations

import builtins
import json
import logging
import uuid
from datetime import datetime, timezone
from typing import TYPE_CHECKING, Any

from src.repositories.backends.sqlite_backend import SQLiteBackend
from src.repositories.base import ModelRecord, ModelRepositoryBase

if TYPE_CHECKING:
    from src.repositories.backends.postgres_backend import PostgresBackend

logger = logging.getLogger(__name__)


class ModelRepository(ModelRepositoryBase):
    """
    Model registry repository.

    Backed by SQLiteBackend (solo/dev) or PostgresBackend (production).
    All data flows through ModelRecord dataclass.
    """

    def __init__(self, backend: "SQLiteBackend | PostgresBackend") -> None:
        """Initialise with a storage backend.

        Args:
            backend: A ``SQLiteBackend`` or ``PostgresBackend`` instance.
        """
        self._backend = backend

    # ------------------------------------------------------------------
    # Repository[ModelRecord] — CRUD
    # ------------------------------------------------------------------

    def get(self, id: str) -> ModelRecord | None:
        """Return the model with *id*, or ``None`` if not found."""
        try:
            raw = self._backend.model_get(id)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error("ModelRepository.get failed for id=%s: %s", id, exc)
            return None

    def list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> builtins.list[ModelRecord]:
        """Return a page of model records matching *filters*.

        Supported filter keys: ``task_type``, ``is_champion``, ``name``,
        ``sync_status``.
        """
        try:
            raws = self._backend.model_list(filters=filters, limit=limit, offset=offset)
            return [self._dict_to_record(r) for r in raws]
        except Exception as exc:
            logger.error("ModelRepository.list failed: %s", exc)
            return []

    def save(self, entity: ModelRecord) -> ModelRecord:
        """Persist *entity*, inserting or updating as needed.

        Checks ``entity.id`` — if it matches an existing record the record is
        updated; otherwise a new one is inserted.
        """
        try:
            raw = self._record_to_dict(entity)
            existing = self._backend.model_get(entity.id) if entity.id else None
            if existing:
                self._backend.model_update(entity.id, raw)
                updated = self._backend.model_get(entity.id)
                return self._dict_to_record(updated) if updated else entity
            else:
                inserted = self._backend.model_insert(raw)
                return self._dict_to_record(inserted)
        except Exception as exc:
            logger.error("ModelRepository.save failed: %s", exc)
            return entity

    def delete(self, id: str) -> bool:
        """Delete the model with *id*."""
        try:
            return self._backend.model_delete(id)
        except Exception as exc:
            logger.error("ModelRepository.delete failed for id=%s: %s", id, exc)
            return False

    def exists(self, id: str) -> bool:
        """Return ``True`` if a model with *id* exists."""
        try:
            return self._backend.model_get(id) is not None
        except Exception as exc:
            logger.error("ModelRepository.exists failed for id=%s: %s", id, exc)
            return False

    def count(self, filters: dict | None = None) -> int:
        """Return the total number of model records matching *filters*."""
        try:
            return self._backend.model_count(filters)
        except Exception as exc:
            logger.error("ModelRepository.count failed: %s", exc)
            return 0

    # ------------------------------------------------------------------
    # ModelRepositoryBase extras
    # ------------------------------------------------------------------

    def get_champion(self) -> ModelRecord | None:
        """Return the current champion model, or ``None`` if none is promoted."""
        try:
            raws = self._backend.model_list(filters={"is_champion": True}, limit=1)
            if raws:
                return self._dict_to_record(raws[0])
            return None
        except Exception as exc:
            logger.error("ModelRepository.get_champion failed: %s", exc)
            return None

    def promote_champion(self, id: str) -> bool:
        """Promote the model identified by *id* to champion.

        Demotes all other versions of the same model name first (handled by
        the backend's ``model_promote_champion``).
        """
        try:
            record = self.get(id)
            if record is None:
                logger.warning("ModelRepository.promote_champion: id=%s not found", id)
                return False
            result = self._backend.model_promote_champion(id, record.name)
            if result and hasattr(self._backend, "sync_enqueue"):
                self._backend.sync_enqueue(
                    "model",
                    id,
                    "update",
                    {
                        "name": record.name,
                        "is_champion": True,
                        "promoted_at": datetime.now(timezone.utc).isoformat(),
                    },
                )
            return result
        except Exception as exc:
            logger.error("ModelRepository.promote_champion failed for id=%s: %s", id, exc)
            return False

    def list_versions(self, name: str) -> builtins.list[ModelRecord]:
        """Return all registered versions of a model by *name*, newest first."""
        try:
            raws = self._backend.model_list(filters={"name": name}, limit=1000)
            records = [self._dict_to_record(r) for r in raws]
            records.sort(key=lambda r: r.version, reverse=True)
            return records
        except Exception as exc:
            logger.error("ModelRepository.list_versions failed for name=%s: %s", name, exc)
            return []

    # ------------------------------------------------------------------
    # Convenience methods
    # ------------------------------------------------------------------

    def get_by_name(self, name: str) -> ModelRecord | None:
        """Return the latest version of a model by *name*, or ``None``."""
        try:
            raw = self._backend.model_get_by_name(name)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error("ModelRepository.get_by_name failed for name=%s: %s", name, exc)
            return None

    def register(
        self,
        name: str,
        task_type: str = "classification",
        metrics: dict | None = None,
        hyperparams: dict | None = None,
        artifact_path: str | None = None,
        model_blob: bytes | None = None,
        feature_names: builtins.list[str] | None = None,
    ) -> ModelRecord:
        """Register a new model version and return the saved record.

        The version number is auto-incremented based on existing versions with
        the same name.

        Args:
            name:          Logical model name (e.g. ``"churn_classifier"``).
            task_type:     One of ``"classification"``, ``"regression"``, etc.
            metrics:       Evaluation metrics dict (e.g. ``{"accuracy": 0.95}``).
            hyperparams:   Training hyperparameters dict.
            artifact_path: Path to the serialised model artefact on disk.
            model_blob:    Raw pickled model bytes for inline storage.
            feature_names: Ordered list of input feature names.

        Returns:
            The persisted ``ModelRecord``.
        """
        try:
            existing_versions = self.list_versions(name)
            next_version = (
                (max(r.version for r in existing_versions) + 1) if existing_versions else 1
            )
            # Promote the first version to champion, as in Postgres.
            is_first = next_version == 1
            now = datetime.now(timezone.utc).isoformat()
            raw: dict[str, Any] = {
                "id": str(uuid.uuid4()),
                "name": name,
                "version": next_version,
                "task_type": task_type,
                "metrics": metrics or {},
                "hyperparams": hyperparams or {},
                "artifact_path": artifact_path,
                "is_champion": 1 if is_first else 0,
                "feature_names": feature_names or [],
                "model_blob": model_blob,
                "created_at": now,
                "updated_at": now,
                "sync_status": "local",
                "sync_version": 0,
            }
            inserted = self._backend.model_insert(raw)
            record = self._dict_to_record(inserted)
            logger.info(
                "ModelRepository: registered '%s' v%d (id=%s)",
                name,
                record.version,
                record.id,
            )
            # Enqueue for offline→online sync (only SQLiteBackend supports this)
            if hasattr(self._backend, "sync_enqueue"):
                self._backend.sync_enqueue(
                    "model",
                    record.id,
                    "create",
                    {
                        "name": record.name,
                        "version": record.version,
                        "task_type": record.task_type,
                        "metrics": record.metrics,
                        "is_champion": record.is_champion,
                        "artifact_path": record.artifact_path,
                    },
                )
            return record
        except Exception as exc:
            logger.error("ModelRepository.register failed for name=%s: %s", name, exc)
            raise

    # ------------------------------------------------------------------
    # Private helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _dict_to_record(d: dict) -> ModelRecord:
        """Convert a raw backend dict to a ``ModelRecord``, deserialising JSON fields."""

        def _parse_json_dict(value: object) -> dict:
            if isinstance(value, dict):
                return value
            if isinstance(value, str):
                try:
                    parsed = json.loads(value)
                    return parsed if isinstance(parsed, dict) else {}
                except (json.JSONDecodeError, TypeError):
                    return {}
            return {}

        def _parse_json_list(value: object) -> list:
            if isinstance(value, list):
                return value
            if isinstance(value, str):
                try:
                    parsed = json.loads(value)
                    return parsed if isinstance(parsed, list) else []
                except (json.JSONDecodeError, TypeError):
                    return []
            return []

        return ModelRecord(
            id=d.get("id", ""),
            name=d.get("name", ""),
            version=int(d.get("version", 1)),
            task_type=d.get("task_type", "classification"),
            metrics=_parse_json_dict(d.get("metrics", {})),
            hyperparams=_parse_json_dict(d.get("hyperparams", {})),
            artifact_path=d.get("artifact_path"),
            sha256_checksum=d.get("sha256_checksum"),
            is_champion=bool(d.get("is_champion", False)),
            feature_names=_parse_json_list(d.get("feature_names", [])),
            model_blob=d.get("model_blob"),
            created_at=d.get("created_at", ""),
            updated_at=d.get("updated_at", ""),
            sync_status=d.get("sync_status", "local"),
            sync_version=int(d.get("sync_version", 0)),
        )

    @staticmethod
    def _record_to_dict(r: ModelRecord) -> dict:
        """Convert a ``ModelRecord`` to a plain dict suitable for the backend."""
        return {
            "id": r.id,
            "name": r.name,
            "version": r.version,
            "task_type": r.task_type,
            "metrics": r.metrics,
            "hyperparams": r.hyperparams,
            "artifact_path": r.artifact_path,
            "sha256_checksum": r.sha256_checksum,
            "is_champion": 1 if r.is_champion else 0,
            "feature_names": r.feature_names,
            "model_blob": r.model_blob,
            "created_at": r.created_at,
            "updated_at": r.updated_at,
            "sync_status": r.sync_status,
            "sync_version": r.sync_version,
        }
