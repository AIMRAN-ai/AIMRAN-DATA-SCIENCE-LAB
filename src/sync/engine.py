"""
Main sync orchestrator for the Aimran sync engine (Pillar B, Phase 2).

:class:`SyncEngine` reads from the ``sync_queue`` SQLite table and reconciles
changes with the configured PostgreSQL remote store.
"""
from __future__ import annotations

import json
import logging
import time
from typing import TYPE_CHECKING

from src.sync.models import ConflictRecord, SyncResult
from src.sync.connectivity import ConnectivityDetector
from src.sync.conflict import ConflictResolver, ConflictStrategy

if TYPE_CHECKING:
    from src.aimran_config import AimranConfig

logger = logging.getLogger(__name__)

_PUSH_BATCH_LIMIT = 100
_PULL_BATCH_LIMIT = 1000


class SyncEngine:
    """
    Processes the ``sync_queue`` table and reconciles with the configured remote store.

    Push algorithm:

    1. Check connectivity (Postgres TCP probe).
    2. Read pending entries from ``sync_queue`` (``synced_at IS NULL``), oldest first.
    3. For each entry:

       a. Read the current entity from SQLite (fresh state).
       b. For *model* entries: push to PostgresBackend.
       c. On ACK: call ``sync_mark_synced`` and update ``sync_status='synced'``.
       d. On version conflict: call ``sync_mark_conflict``.
       e. On other error: increment ``errors``.

    4. Return :class:`~src.sync.models.SyncResult`.

    Pull algorithm (basic, v3.0):

    1. Check connectivity.
    2. Fetch models from PostgresBackend.
    3. Insert any remote model not in local SQLite (matched by name+version).
    4. Return :class:`~src.sync.models.SyncResult`.

    Args:
        config: :class:`~src.aimran_config.AimranConfig` instance.
    """

    def __init__(self, config: AimranConfig) -> None:
        self._config = config
        self._detector = ConnectivityDetector()
        self._resolver = ConflictResolver(strategy=ConflictStrategy.LOCAL_WINS)

    def push(self, dry_run: bool = False) -> SyncResult:
        """
        Push pending ``sync_queue`` entries to the configured remote store.

        Args:
            dry_run: When ``True``, processing is simulated but no writes are committed.

        Returns:
            A :class:`~src.sync.models.SyncResult` describing what happened.
        """
        t_start = time.monotonic()
        result = SyncResult(dry_run=dry_run)

        pg_cfg = self._config.storage.postgres

        if not pg_cfg.enabled:
            logger.info("push: Postgres not enabled — skipping.")
            result.skipped = self._get_pending_count()
            result.error_messages.append(
                "Postgres storage is disabled in config. "
                "Set storage.postgres.enabled = true to sync."
            )
            result.duration_ms = _elapsed_ms(t_start)
            return result

        if not self._detector.probe_postgres(pg_cfg.url):
            logger.info("push: Postgres unreachable at %s — skipping.", pg_cfg.url)
            result.skipped = self._get_pending_count()
            result.error_messages.append(
                f"Cannot reach Postgres at {pg_cfg.url!r}. Will retry on next sync."
            )
            result.duration_ms = _elapsed_ms(t_start)
            return result

        sqlite_backend = self._sqlite_backend()
        pg_backend = self._pg_backend(pg_cfg.url)

        try:
            pending_entries = sqlite_backend.sync_get_pending(limit=_PUSH_BATCH_LIMIT)
        except Exception as exc:  # noqa: BLE001
            logger.warning("push: Failed to read sync_queue: %s", exc)
            result.errors += 1
            result.error_messages.append(f"Failed to read sync_queue: {exc}")
            result.duration_ms = _elapsed_ms(t_start)
            return result

        logger.info("push: Processing %d pending sync_queue entries.", len(pending_entries))

        for entry in pending_entries:
            try:
                self._process_push_entry(
                    entry=entry,
                    sqlite_backend=sqlite_backend,
                    pg_backend=pg_backend,
                    result=result,
                    dry_run=dry_run,
                )
            except Exception as exc:  # noqa: BLE001
                logger.warning(
                    "push: Unexpected error for queue_id=%s entity=%s/%s: %s",
                    entry.get("id"), entry.get("entity_type"), entry.get("entity_id"), exc,
                )
                result.errors += 1
                result.error_messages.append(
                    f"queue_id={entry.get('id')}: unexpected error: {exc}"
                )

        result.duration_ms = _elapsed_ms(t_start)
        logger.info("push: %s", result.summary())
        return result

    def pull(self) -> SyncResult:
        """
        Pull remote changes that are newer than the local SQLite state.

        Returns:
            A :class:`~src.sync.models.SyncResult` describing what was pulled.
        """
        t_start = time.monotonic()
        result = SyncResult()

        pg_cfg = self._config.storage.postgres

        if not pg_cfg.enabled:
            logger.info("pull: Postgres not enabled — nothing to pull.")
            result.duration_ms = _elapsed_ms(t_start)
            return result

        if not self._detector.probe_postgres(pg_cfg.url):
            logger.info("pull: Postgres unreachable — skipping.")
            result.duration_ms = _elapsed_ms(t_start)
            return result

        sqlite_backend = self._sqlite_backend()
        pg_backend = self._pg_backend(pg_cfg.url)

        try:
            remote_models = pg_backend.model_list({}, limit=_PULL_BATCH_LIMIT, offset=0)
        except Exception as exc:  # noqa: BLE001
            logger.warning("pull: Failed to list remote models: %s", exc)
            result.errors += 1
            result.error_messages.append(f"Failed to list remote models: {exc}")
            result.duration_ms = _elapsed_ms(t_start)
            return result

        logger.info("pull: Retrieved %d models from remote.", len(remote_models))

        for remote_model in remote_models:
            try:
                pulled = self._process_pull_model(remote_model, sqlite_backend)
                if pulled:
                    result.pulled += 1
                else:
                    result.skipped += 1
            except Exception as exc:  # noqa: BLE001
                logger.warning(
                    "pull: Error processing remote model %r: %s",
                    remote_model.get("id"), exc,
                )
                result.errors += 1
                result.error_messages.append(
                    f"remote model {remote_model.get('id')}: {exc}"
                )

        result.duration_ms = _elapsed_ms(t_start)
        logger.info("pull: %s", result.summary())
        return result

    def sync(self, dry_run: bool = False) -> SyncResult:
        """
        Run :meth:`push` then :meth:`pull` in sequence.

        Returns:
            A combined :class:`~src.sync.models.SyncResult` for both operations.
        """
        logger.info("sync: Starting combined push+pull (dry_run=%s).", dry_run)
        push_result = self.push(dry_run=dry_run)
        pull_result = self.pull()
        combined = push_result.merge(pull_result)
        logger.info("sync: %s", combined.summary())
        return combined

    def status(self) -> dict:
        """
        Return a current status snapshot.

        Keys:

        - ``pending_count``     — entries in ``sync_queue`` not yet synced
        - ``conflict_count``    — entries marked as conflicted
        - ``last_sync_at``      — ISO timestamp of the most recent synced entry, or ``None``
        - ``is_online``         — result of a quick internet connectivity probe
        - ``remote_configured`` — whether Postgres storage is enabled in config
        - ``profile``           — active Aimran config profile name
        """
        try:
            from src.db.sqlite_schema import get_connection

            conn = get_connection(str(self._config.sqlite_path))
            with conn:
                pending_row = conn.execute(
                    "SELECT COUNT(*) AS cnt FROM sync_queue WHERE synced_at IS NULL"
                ).fetchone()
                pending_count = int(pending_row["cnt"]) if pending_row else 0

                conflict_row = conn.execute(
                    "SELECT COUNT(*) AS cnt FROM sync_queue "
                    "WHERE synced_at IS NULL AND payload LIKE '%conflict%'"
                ).fetchone()
                conflict_count = int(conflict_row["cnt"]) if conflict_row else 0

                last_sync_row = conn.execute(
                    "SELECT MAX(synced_at) AS last_sync FROM sync_queue "
                    "WHERE synced_at IS NOT NULL"
                ).fetchone()
                last_sync_at = last_sync_row["last_sync"] if last_sync_row else None
        except Exception as exc:  # noqa: BLE001
            logger.warning("status: Failed to query sync_queue: %s", exc)
            pending_count = -1
            conflict_count = -1
            last_sync_at = None

        pg_cfg = self._config.storage.postgres
        # Offline-first invariant: status inspection must not probe the network
        # when the administrator has not enabled a remote store.
        is_online = self._detector.is_online() if pg_cfg.enabled else False

        return {
            "pending_count": pending_count,
            "conflict_count": conflict_count,
            "last_sync_at": last_sync_at,
            "is_online": is_online,
            "network_probe_performed": bool(pg_cfg.enabled),
            "remote_configured": pg_cfg.enabled,
            "profile": self._config.profile,
        }

    # ------------------------------------------------------------------
    # Private helpers
    # ------------------------------------------------------------------

    def _sqlite_backend(self):
        """Instantiate and return a SQLiteBackend for the configured DB path."""
        from src.repositories.backends.sqlite_backend import SQLiteBackend
        return SQLiteBackend(self._config.sqlite_path)

    def _pg_backend(self, db_url: str):
        """Instantiate and return a PostgresBackend for *db_url*."""
        from src.repositories.backends.postgres_backend import PostgresBackend
        return PostgresBackend(db_url=db_url)

    def _get_pending_count(self) -> int:
        """Return the number of unsynced entries in sync_queue, or 0 on error."""
        try:
            from src.db.sqlite_schema import get_connection
            conn = get_connection(str(self._config.sqlite_path))
            row = conn.execute(
                "SELECT COUNT(*) AS cnt FROM sync_queue WHERE synced_at IS NULL"
            ).fetchone()
            return int(row["cnt"]) if row else 0
        except Exception as exc:  # noqa: BLE001
            logger.debug("_get_pending_count failed: %s", exc)
            return 0

    def _process_push_entry(
        self,
        entry: dict,
        sqlite_backend,
        pg_backend,
        result: SyncResult,
        dry_run: bool,
    ) -> None:
        """
        Push a single sync_queue *entry* to the remote store.

        Mutates *result* in-place.
        """
        queue_id: int = entry["id"]
        entity_type: str = entry["entity_type"]
        entity_id: str = entry["entity_id"]
        operation: str = entry["operation"]

        raw_payload = entry.get("payload", "{}")
        if isinstance(raw_payload, str):
            try:
                queued_payload: dict = json.loads(raw_payload)
            except json.JSONDecodeError:
                queued_payload = {}
        else:
            queued_payload = dict(raw_payload)

        logger.debug(
            "push_entry: queue_id=%d entity=%s/%s operation=%s",
            queue_id, entity_type, entity_id, operation,
        )

        if entity_type != "model":
            logger.debug(
                "push_entry: entity_type=%r not supported yet — skipping.", entity_type
            )
            result.skipped += 1
            return

        local_entity = sqlite_backend.model_get(entity_id)
        if local_entity is None:
            logger.debug(
                "push_entry: entity %s not found in local SQLite — skipping.", entity_id
            )
            result.skipped += 1
            if not dry_run:
                sqlite_backend.sync_mark_synced(queue_id)
            return

        entity_dict = dict(local_entity)

        if dry_run:
            logger.debug(
                "push_entry: [DRY RUN] would push %s/%s.", entity_type, entity_id
            )
            result.pushed += 1
            return

        if operation == "create":
            remote_entity = self._push_create(entity_dict, pg_backend)
        elif operation == "update":
            remote_entity = self._push_update(entity_id, entity_dict, pg_backend)
        elif operation == "delete":
            logger.debug("push_entry: delete operations are skipped in v3.0.")
            result.skipped += 1
            sqlite_backend.sync_mark_synced(queue_id)
            return
        else:
            logger.warning("push_entry: unknown operation %r — skipping.", operation)
            result.skipped += 1
            return

        if remote_entity is None:
            result.errors += 1
            result.error_messages.append(
                f"queue_id={queue_id}: failed to push {entity_type}/{entity_id} ({operation})"
            )
            return

        if self._resolver.detect(entity_dict, remote_entity):
            conflict = ConflictRecord(
                queue_id=queue_id,
                entity_type=entity_type,
                entity_id=entity_id,
                operation=operation,
                local_version=int(entity_dict.get("sync_version", 0)),
                remote_version=int(remote_entity.get("sync_version", 0)),
                local_payload=entity_dict,
                remote_payload=remote_entity,
            )
            result.conflicts += 1
            result.conflict_records.append(conflict)
            sqlite_backend.sync_mark_conflict(queue_id, json.dumps(remote_entity))
            logger.info(
                "push_entry: conflict flagged for queue_id=%d entity=%s/%s.",
                queue_id, entity_type, entity_id,
            )
            return

        new_version = int(entity_dict.get("sync_version", 0)) + 1
        sqlite_backend.sync_mark_synced(queue_id)
        sqlite_backend.model_update(entity_id, {
            "sync_status": "synced",
            "sync_version": new_version,
        })
        result.pushed += 1
        logger.debug(
            "push_entry: ACK queue_id=%d entity=%s/%s new_version=%d.",
            queue_id, entity_type, entity_id, new_version,
        )

    def _push_create(self, entity_dict: dict, pg_backend) -> dict | None:
        """
        Insert *entity_dict* into Postgres.

        Returns the resulting remote dict, or ``None`` on failure.
        """
        try:
            result = pg_backend.model_insert(entity_dict)
            return result if isinstance(result, dict) else entity_dict
        except Exception as exc:  # noqa: BLE001
            logger.warning("_push_create failed: %s", exc)
            return None

    def _push_update(self, entity_id: str, entity_dict: dict, pg_backend) -> dict | None:
        """
        Update *entity_id* in Postgres with *entity_dict*.

        Returns the (possibly refreshed) remote dict, or ``None`` on failure.
        """
        try:
            success = pg_backend.model_update(entity_id, entity_dict)
            if not success:
                logger.warning(
                    "_push_update: model_update returned False for id=%s.", entity_id
                )
                return None
            remote = pg_backend.model_get(entity_id)
            return remote if isinstance(remote, dict) else entity_dict
        except Exception as exc:  # noqa: BLE001
            logger.warning("_push_update failed for id=%s: %s", entity_id, exc)
            return None

    def _process_pull_model(self, remote_model: dict, sqlite_backend) -> bool:
        """
        Insert *remote_model* into local SQLite if it does not already exist.

        Returns ``True`` if inserted, ``False`` if skipped.
        """
        model_id = remote_model.get("id")
        name = remote_model.get("name", "")
        version = remote_model.get("version", "")

        if model_id and sqlite_backend.model_get(model_id) is not None:
            logger.debug(
                "pull_model: model id=%s already exists locally — skipping.", model_id
            )
            return False

        try:
            existing_by_name = sqlite_backend.model_list(
                {"name": name, "version": version}, limit=1, offset=0
            )
            if existing_by_name:
                logger.debug(
                    "pull_model: model name=%r version=%r already exists locally — skipping.",
                    name, version,
                )
                return False
        except Exception:  # noqa: BLE001
            pass

        insert_payload = {**remote_model, "sync_status": "synced"}
        try:
            sqlite_backend.model_insert(insert_payload)
            logger.debug(
                "pull_model: inserted model id=%s name=%r version=%r.",
                model_id, name, version,
            )
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("pull_model: insert failed for id=%s: %s", model_id, exc)
            raise


def _elapsed_ms(t_start: float) -> float:
    """Return milliseconds elapsed since *t_start* (from :func:`time.monotonic`)."""
    return (time.monotonic() - t_start) * 1000.0
