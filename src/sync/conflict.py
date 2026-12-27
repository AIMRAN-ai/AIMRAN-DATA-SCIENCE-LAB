"""
Conflict detection and resolution for the Aimran sync engine (Pillar B, Phase 2).

A conflict arises when the remote entity has been updated (higher sync_version)
after the local snapshot was taken, and the payloads differ in at least one
meaningful field.
"""

from __future__ import annotations

import enum
import logging

from src.sync.models import ConflictRecord

logger = logging.getLogger(__name__)


class ConflictStrategy(enum.Enum):
    """Strategy used by :class:`ConflictResolver` to auto-resolve conflicts."""

    LOCAL_WINS = "local_wins"  # Always use local version
    REMOTE_WINS = "remote_wins"  # Always use remote version
    NEWER_WINS = "newer_wins"  # Use whichever has a higher sync_version
    MANUAL = "manual"  # Flag for manual resolution; do not auto-resolve


class ConflictError(Exception):
    """Raised by :class:`ConflictResolver` when strategy is MANUAL and a conflict is detected."""

    def __init__(self, message: str, remote_payload: dict | None = None) -> None:
        super().__init__(message)
        self.remote_payload: dict = remote_payload or {}


class ConflictResolver:
    """
    Detects and resolves sync conflicts between local and remote entity versions.

    A conflict occurs when the remote entity's ``sync_version`` is greater than
    the local entity's ``sync_version`` — meaning someone else updated the remote
    after our local copy was last synced — *and* the payloads differ in at least
    one meaningful (non-metadata) field.

    Args:
        strategy: The resolution strategy to apply when a conflict is found.
                  Defaults to :attr:`ConflictStrategy.LOCAL_WINS`.
    """

    def __init__(self, strategy: ConflictStrategy = ConflictStrategy.LOCAL_WINS) -> None:
        self.strategy = strategy

    # ------------------------------------------------------------------
    # Public interface
    # ------------------------------------------------------------------

    def detect(self, local_payload: dict, remote_payload: dict) -> bool:
        """
        Return ``True`` if *local_payload* and *remote_payload* are in conflict.

        Conflict condition:
        - ``remote_payload["sync_version"] > local_payload["sync_version"]`` **AND**
        - the payloads differ in at least one meaningful (non-metadata) field.
        """
        local_version = int(local_payload.get("sync_version", 0))
        remote_version = int(remote_payload.get("sync_version", 0))

        if remote_version <= local_version:
            return False

        if not self._meaningful_diff(local_payload, remote_payload):
            logger.debug(
                "Remote version is newer (remote=%d, local=%d) but payloads are identical "
                "in meaningful fields — treating as no conflict.",
                remote_version,
                local_version,
            )
            return False

        logger.debug(
            "Conflict detected: remote_version=%d > local_version=%d with meaningful diff.",
            remote_version,
            local_version,
        )
        return True

    def resolve(self, conflict: ConflictRecord) -> dict:
        """
        Apply the configured strategy and return the winning payload.

        - ``LOCAL_WINS``  → return ``conflict.local_payload``
        - ``REMOTE_WINS`` → return ``conflict.remote_payload``
        - ``NEWER_WINS``  → return whichever payload has the higher ``sync_version``
        - ``MANUAL``      → raise :exc:`ConflictError` (caller must handle)

        Args:
            conflict: The :class:`~src.sync.models.ConflictRecord` describing the conflict.

        Returns:
            The winning payload dict.

        Raises:
            ConflictError: When :attr:`strategy` is :attr:`ConflictStrategy.MANUAL`.
        """
        logger.info(
            "Resolving conflict for %s/%s (queue_id=%d) with strategy=%s.",
            conflict.entity_type,
            conflict.entity_id,
            conflict.queue_id,
            self.strategy.value,
        )

        if self.strategy is ConflictStrategy.LOCAL_WINS:
            logger.debug("LOCAL_WINS → keeping local payload.")
            return conflict.local_payload

        if self.strategy is ConflictStrategy.REMOTE_WINS:
            logger.debug("REMOTE_WINS → using remote payload.")
            return conflict.remote_payload

        if self.strategy is ConflictStrategy.NEWER_WINS:
            local_v = int(conflict.local_payload.get("sync_version", conflict.local_version))
            remote_v = int(conflict.remote_payload.get("sync_version", conflict.remote_version))
            if remote_v >= local_v:
                logger.debug("NEWER_WINS → remote (v%d) >= local (v%d).", remote_v, local_v)
                return conflict.remote_payload
            logger.debug("NEWER_WINS → local (v%d) > remote (v%d).", local_v, remote_v)
            return conflict.local_payload

        if self.strategy is ConflictStrategy.MANUAL:
            raise ConflictError(
                f"Manual resolution required for {conflict.entity_type}/{conflict.entity_id} "
                f"(queue_id={conflict.queue_id}).",
                remote_payload=conflict.remote_payload,
            )

        # Fallback — should never be reached for valid strategies.
        logger.warning("Unknown strategy %r — defaulting to LOCAL_WINS.", self.strategy)
        return conflict.local_payload

    # ------------------------------------------------------------------
    # Private helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _meaningful_diff(a: dict, b: dict) -> bool:
        """
        Return ``True`` if the two payloads differ in at least one non-metadata field.

        Metadata fields that are intentionally ignored:
        ``sync_version``, ``sync_status``, ``updated_at``, ``created_at``.
        """
        IGNORE_KEYS = {"sync_version", "sync_status", "updated_at", "created_at"}
        for key in set(a) | set(b):
            if key in IGNORE_KEYS:
                continue
            if a.get(key) != b.get(key):
                return True
        return False
