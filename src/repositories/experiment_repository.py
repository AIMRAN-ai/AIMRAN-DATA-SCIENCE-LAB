"""
Experiment and run tracking repository.

Always backed by SQLiteBackend — experiment and run tables only exist in the
new SQLite schema introduced in v3.0.  All data flows through the
``ExperimentRecord`` and ``RunRecord`` dataclasses.
"""

from __future__ import annotations

import builtins
import json
import logging
import typing
import uuid
from datetime import datetime, timezone
from typing import Any

from src.repositories.backends.sqlite_backend import SQLiteBackend
from src.repositories.base import (
    ExperimentRecord,
    ExperimentRepositoryBase,
    RunRecord,
)

logger = logging.getLogger(__name__)


class ExperimentRepository(ExperimentRepositoryBase):
    """
    Experiment and run tracking repository. Always backed by SQLiteBackend.
    """

    def __init__(self, backend: SQLiteBackend) -> None:
        """Initialise with a SQLiteBackend.

        Args:
            backend: The SQLiteBackend instance that holds the experiments
                     and experiment_runs tables.
        """
        self._backend = backend

    # ------------------------------------------------------------------
    # Repository[ExperimentRecord] — CRUD
    # ------------------------------------------------------------------

    def get(self, id: str) -> ExperimentRecord | None:
        """Return the experiment with *id*, or ``None`` if not found."""
        try:
            raw = self._backend.experiment_get(id)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error("ExperimentRepository.get failed for id=%s: %s", id, exc)
            return None

    def list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> builtins.list[ExperimentRecord]:
        """Return a page of experiment records.

        Note: *filters* is accepted for interface compatibility but is not
        applied at the SQL level — all experiments are fetched and returned.
        """
        try:
            raws = self._backend.experiment_list(limit=limit, offset=offset)
            return [self._dict_to_record(r) for r in raws]
        except Exception as exc:
            logger.error("ExperimentRepository.list failed: %s", exc)
            return []

    def save(self, entity: ExperimentRecord) -> ExperimentRecord:
        """Persist *entity*, inserting if new or reinserting if it already exists.

        Experiment records are identified by ``entity.id``.  The name column
        has a UNIQUE constraint — attempting to save a duplicate name raises
        an error from the backend.
        """
        try:
            raw = self._record_to_dict(entity)
            existing = self._backend.experiment_get(entity.id) if entity.id else None
            if existing:
                # Experiments have no general-purpose update path — delete + re-insert
                self._backend.experiment_delete(entity.id)
            inserted = self._backend.experiment_insert(raw)
            return self._dict_to_record(inserted)
        except Exception as exc:
            logger.error("ExperimentRepository.save failed: %s", exc)
            return entity

    def delete(self, id: str) -> bool:
        """Delete an experiment (and its runs) by *id*."""
        try:
            return self._backend.experiment_delete(id)
        except Exception as exc:
            logger.error("ExperimentRepository.delete failed for id=%s: %s", id, exc)
            return False

    def exists(self, id: str) -> bool:
        """Return ``True`` if an experiment with *id* exists."""
        try:
            return self._backend.experiment_get(id) is not None
        except Exception as exc:
            logger.error("ExperimentRepository.exists failed for id=%s: %s", id, exc)
            return False

    def count(self, filters: dict | None = None) -> int:
        """Return the total number of experiments."""
        try:
            return self._backend.experiment_count()
        except Exception as exc:
            logger.error("ExperimentRepository.count failed: %s", exc)
            return 0

    # ------------------------------------------------------------------
    # ExperimentRepositoryBase extras
    # ------------------------------------------------------------------

    def get_by_name(self, name: str) -> ExperimentRecord | None:
        """Return the experiment with the given *name*, or ``None``."""
        try:
            raw = self._backend.experiment_get_by_name(name)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error("ExperimentRepository.get_by_name failed for name=%s: %s", name, exc)
            return None

    def add_run(self, run: RunRecord) -> RunRecord:
        """Persist a new run and return the saved record."""
        try:
            raw = self._run_record_to_dict(run)
            inserted = self._backend.run_insert(raw)
            return self._dict_to_run_record(inserted)
        except Exception as exc:
            logger.error("ExperimentRepository.add_run failed: %s", exc)
            return run

    def get_runs(self, experiment_id: str, limit: int = 100) -> builtins.list[RunRecord]:
        """Return the most recent *limit* runs for an experiment."""
        try:
            raws = self._backend.run_list(experiment_id=experiment_id, limit=limit)
            return [self._dict_to_run_record(r) for r in raws]
        except Exception as exc:
            logger.error(
                "ExperimentRepository.get_runs failed for experiment_id=%s: %s",
                experiment_id,
                exc,
            )
            return []

    def get_best_run(
        self,
        experiment_id: str,
        metric: str,
        minimize: bool = False,
    ) -> RunRecord | None:
        """Return the run with the best value for *metric*.

        Fetches all completed runs and selects the one with the highest (or
        lowest, when *minimize* is ``True``) value for the given metric key.

        Args:
            experiment_id: Scope the search to this experiment.
            metric:        Key inside the run's ``metrics`` dict.
            minimize:      When ``True``, prefer the lowest metric value.

        Returns:
            The best ``RunRecord``, or ``None`` if no completed runs exist.
        """
        try:
            runs = self.get_runs(experiment_id, limit=10_000)
            completed = [r for r in runs if r.status == "completed" and metric in r.metrics]
            if not completed:
                return None
            best = (
                min(completed, key=lambda r: r.metrics[metric])
                if minimize
                else max(completed, key=lambda r: r.metrics[metric])
            )
            return typing.cast(RunRecord | None, best)
        except Exception as exc:
            logger.error(
                "ExperimentRepository.get_best_run failed for experiment_id=%s metric=%s: %s",
                experiment_id,
                metric,
                exc,
            )
            return None

    # ------------------------------------------------------------------
    # Convenience methods
    # ------------------------------------------------------------------

    def create(
        self,
        name: str,
        description: str = "",
        tags: builtins.list[str] | None = None,
    ) -> ExperimentRecord:
        """Create and persist a new experiment.

        Args:
            name:        Unique experiment name.
            description: Optional human-readable description.
            tags:        Optional list of tag strings.

        Returns:
            The persisted ``ExperimentRecord``.

        Raises:
            Exception: Propagated from the backend if the name already exists.
        """
        now = datetime.now(timezone.utc).isoformat()
        raw: dict[str, Any] = {
            "id": str(uuid.uuid4()),
            "name": name,
            "description": description,
            "tags": tags or [],
            "created_at": now,
            "sync_status": "local",
        }
        inserted = self._backend.experiment_insert(raw)
        record = self._dict_to_record(inserted)
        logger.info("ExperimentRepository: created experiment '%s' (id=%s)", name, record.id)
        if hasattr(self._backend, "sync_enqueue"):
            self._backend.sync_enqueue(
                "experiment",
                record.id,
                "create",
                {"name": record.name, "description": record.description, "tags": record.tags},
            )
        return record

    def complete_run(
        self,
        run_id: str,
        metrics: dict,
        status: str = "completed",
    ) -> bool:
        """Mark a run as complete, recording its final metrics.

        Args:
            run_id:  The run to finalise.
            metrics: Final evaluation metrics dict.
            status:  Terminal status (default ``"completed"``; also ``"failed"``).

        Returns:
            ``True`` if the run was updated, ``False`` otherwise.
        """
        try:
            end_time = datetime.now(timezone.utc).isoformat()
            ok = self._backend.run_update_status(
                id=run_id, status=status, end_time=end_time, metrics=metrics
            )
            if ok and hasattr(self._backend, "sync_enqueue"):
                self._backend.sync_enqueue(
                    "run",
                    run_id,
                    "update",
                    {"status": status, "metrics": metrics, "end_time": end_time},
                )
            return ok
        except Exception as exc:
            logger.error("ExperimentRepository.complete_run failed for run_id=%s: %s", run_id, exc)
            return False

    # ------------------------------------------------------------------
    # Private helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _dict_to_record(d: dict) -> ExperimentRecord:
        """Convert a raw backend dict to an ``ExperimentRecord``."""
        tags = d.get("tags", [])
        if isinstance(tags, str):
            try:
                tags = json.loads(tags)
            except (json.JSONDecodeError, TypeError):
                tags = []
        return ExperimentRecord(
            id=d.get("id", ""),
            name=d.get("name", ""),
            description=d.get("description", ""),
            tags=tags if isinstance(tags, list) else [],
            created_at=d.get("created_at", ""),
            sync_status=d.get("sync_status", "local"),
        )

    @staticmethod
    def _record_to_dict(r: ExperimentRecord) -> dict:
        """Convert an ``ExperimentRecord`` to a plain dict for the backend."""
        return {
            "id": r.id,
            "name": r.name,
            "description": r.description,
            "tags": r.tags,
            "created_at": r.created_at,
            "sync_status": r.sync_status,
        }

    @staticmethod
    def _dict_to_run_record(d: dict) -> RunRecord:
        """Convert a raw backend dict to a ``RunRecord``."""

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

        return RunRecord(
            id=d.get("id", ""),
            experiment_id=d.get("experiment_id", ""),
            parameters=_parse_json_dict(d.get("parameters", {})),
            metrics=_parse_json_dict(d.get("metrics", {})),
            status=d.get("status", "running"),
            start_time=d.get("start_time", ""),
            end_time=d.get("end_time"),
            sync_status=d.get("sync_status", "local"),
        )

    @staticmethod
    def _run_record_to_dict(r: RunRecord) -> dict:
        """Convert a ``RunRecord`` to a plain dict for the backend."""
        return {
            "id": r.id,
            "experiment_id": r.experiment_id,
            "parameters": r.parameters,
            "metrics": r.metrics,
            "status": r.status,
            "start_time": r.start_time,
            "end_time": r.end_time,
            "sync_status": r.sync_status,
        }
