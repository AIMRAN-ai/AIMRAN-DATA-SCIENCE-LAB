"""
User account repository.

Always backed by SQLiteBackend — the users table lives in the new SQLite
schema introduced in v3.0.  All data flows through the ``UserRecord``
dataclass; password hashes are stored as-is (hashing is the caller's
responsibility).
"""
from __future__ import annotations

import logging
import uuid
from datetime import datetime
from typing import Any

from src.repositories.base import Repository, UserRecord
from src.repositories.backends.sqlite_backend import SQLiteBackend

logger = logging.getLogger(__name__)


class UserRepository(Repository[UserRecord]):
    """User account repository. Always backed by SQLiteBackend."""

    def __init__(self, backend: SQLiteBackend) -> None:
        """Initialise with a SQLiteBackend.

        Args:
            backend: The SQLiteBackend that holds the users table.
        """
        self._backend = backend

    # ------------------------------------------------------------------
    # Repository[UserRecord] — CRUD
    # ------------------------------------------------------------------

    def get(self, id: str) -> UserRecord | None:
        """Return the user with *id*, or ``None`` if not found."""
        try:
            raw = self._backend.user_get(id)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error("UserRepository.get failed for id=%s: %s", id, exc)
            return None

    def list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> list[UserRecord]:
        """Return a page of user records.

        Note: *filters* and *offset* are accepted for interface compatibility.
        The underlying backend ``user_list`` only supports *limit*; callers
        relying on offset should implement pagination at the service layer.
        """
        try:
            raws = self._backend.user_list(limit=limit)
            records = [self._dict_to_record(r) for r in raws]
            # Apply in-memory offset and basic filter support
            if offset:
                records = records[offset:]
            if filters:
                if "role" in filters:
                    records = [r for r in records if r.role == filters["role"]]
                if "is_active" in filters:
                    records = [r for r in records if r.is_active == bool(filters["is_active"])]
            return records
        except Exception as exc:
            logger.error("UserRepository.list failed: %s", exc)
            return []

    def save(self, entity: UserRecord) -> UserRecord:
        """Persist *entity*, inserting if new or updating if it already exists."""
        try:
            raw = self._record_to_dict(entity)
            existing = self._backend.user_get(entity.id) if entity.id else None
            if existing:
                update_fields = {
                    k: v for k, v in raw.items()
                    if k not in ("id", "created_at")
                }
                self._backend.user_update(entity.id, update_fields)
                updated = self._backend.user_get(entity.id)
                return self._dict_to_record(updated) if updated else entity
            else:
                inserted = self._backend.user_insert(raw)
                return self._dict_to_record(inserted)
        except Exception as exc:
            logger.error("UserRepository.save failed: %s", exc)
            return entity

    def delete(self, id: str) -> bool:
        """Delete the user with *id*."""
        try:
            return self._backend.user_delete(id)
        except Exception as exc:
            logger.error("UserRepository.delete failed for id=%s: %s", id, exc)
            return False

    def exists(self, id: str) -> bool:
        """Return ``True`` if a user with *id* exists."""
        try:
            return self._backend.user_get(id) is not None
        except Exception as exc:
            logger.error("UserRepository.exists failed for id=%s: %s", id, exc)
            return False

    def count(self, filters: dict | None = None) -> int:
        """Return the total number of user records."""
        try:
            return self._backend.user_count()
        except Exception as exc:
            logger.error("UserRepository.count failed: %s", exc)
            return 0

    # ------------------------------------------------------------------
    # Extras
    # ------------------------------------------------------------------

    def get_by_username(self, username: str) -> UserRecord | None:
        """Return the user with *username*, or ``None`` if not found."""
        try:
            raw = self._backend.user_get_by_username(username)
            return self._dict_to_record(raw) if raw else None
        except Exception as exc:
            logger.error(
                "UserRepository.get_by_username failed for username=%s: %s", username, exc
            )
            return None

    def create(
        self,
        username: str,
        password_hash: str,
        email: str = "",
        role: str = "DATA_SCIENTIST",
    ) -> UserRecord:
        """Create and persist a new user account.

        Args:
            username:      Unique login name.
            password_hash: Pre-hashed password string (hashing is caller's job).
            email:         Optional email address.
            role:          One of ``"DATA_SCIENTIST"``, ``"ADMIN"``, etc.

        Returns:
            The persisted ``UserRecord``.

        Raises:
            Exception: Propagated from the backend on duplicate username.
        """
        now = datetime.utcnow().isoformat()
        raw: dict[str, Any] = {
            "id": str(uuid.uuid4()),
            "username": username,
            "email": email,
            "password_hash": password_hash,
            "role": role,
            "is_active": 1,
            "created_at": now,
        }
        inserted = self._backend.user_insert(raw)
        record = self._dict_to_record(inserted)
        logger.info(
            "UserRepository: created user '%s' (id=%s, role=%s)", username, record.id, role
        )
        return record

    def activate(self, id: str) -> bool:
        """Set the user's ``is_active`` flag to ``True``.

        Returns:
            ``True`` if the update affected a row, ``False`` otherwise.
        """
        try:
            return self._backend.user_update(id, {"is_active": 1})
        except Exception as exc:
            logger.error("UserRepository.activate failed for id=%s: %s", id, exc)
            return False

    def deactivate(self, id: str) -> bool:
        """Set the user's ``is_active`` flag to ``False``.

        Returns:
            ``True`` if the update affected a row, ``False`` otherwise.
        """
        try:
            return self._backend.user_update(id, {"is_active": 0})
        except Exception as exc:
            logger.error("UserRepository.deactivate failed for id=%s: %s", id, exc)
            return False

    # ------------------------------------------------------------------
    # Private helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _dict_to_record(d: dict) -> UserRecord:
        """Convert a raw backend dict to a ``UserRecord``."""
        return UserRecord(
            id=d.get("id", ""),
            username=d.get("username", ""),
            email=d.get("email", ""),
            password_hash=d.get("password_hash", ""),
            role=d.get("role", "DATA_SCIENTIST"),
            is_active=bool(d.get("is_active", True)),
            created_at=d.get("created_at", ""),
        )

    @staticmethod
    def _record_to_dict(r: UserRecord) -> dict:
        """Convert a ``UserRecord`` to a plain dict for the backend."""
        return {
            "id": r.id,
            "username": r.username,
            "email": r.email,
            "password_hash": r.password_hash,
            "role": r.role,
            "is_active": 1 if r.is_active else 0,
            "created_at": r.created_at,
        }
