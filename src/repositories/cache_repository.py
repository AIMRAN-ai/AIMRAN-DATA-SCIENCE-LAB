"""
Cache repository — unified caching interface over Redis or the in-memory backend.

When Redis is available (dev/production profiles) the repository delegates to
the existing ``RedisClient`` using ``get_json``/``set_json``.  When Redis is
unavailable (solo profile, or connection failure) it transparently falls back
to ``MemoryBackend``.

Consumers call ``get``/``set``/``get_or_set`` and never need to know which
backend is active.
"""
from __future__ import annotations

import logging
from typing import TYPE_CHECKING, Any, Callable

from src.repositories.backends.memory_backend import MemoryBackend

if TYPE_CHECKING:
    from src.storage.redis_client import RedisClient

logger = logging.getLogger(__name__)


class CacheRepository:
    """
    Cache repository backed by Redis (dev/prod) or MemoryBackend (solo).

    Wraps the existing RedisClient when Redis is available,
    otherwise uses MemoryBackend.
    """

    def __init__(self, backend: "RedisClient | MemoryBackend") -> None:
        """Initialise with either a ``RedisClient`` or a ``MemoryBackend``.

        Args:
            backend: The storage backend to delegate cache operations to.
        """
        self._backend = backend
        self._is_redis = not isinstance(backend, MemoryBackend)
        backend_name = "RedisClient" if self._is_redis else "MemoryBackend"
        logger.info("CacheRepository initialised with backend: %s", backend_name)

    # ------------------------------------------------------------------
    # Core cache operations
    # ------------------------------------------------------------------

    def get(self, key: str) -> Any | None:
        """Return the cached value for *key*, or ``None`` if missing / expired.

        Uses ``get_json`` when the backend is ``RedisClient``, or ``get``
        when it is ``MemoryBackend``.
        """
        try:
            if self._is_redis:
                return self._backend.get_json(key)  # type: ignore[union-attr]
            return self._backend.get(key)  # type: ignore[union-attr]
        except Exception as exc:
            logger.warning("CacheRepository.get failed for key=%s: %s", key, exc)
            return None

    def set(self, key: str, value: Any, ttl: int = 3600) -> None:
        """Store *value* under *key* with an optional TTL in seconds.

        Uses ``set_json`` when the backend is ``RedisClient``, or ``set``
        when it is ``MemoryBackend``.

        Args:
            key:   Cache key.
            value: Arbitrary JSON-serialisable value (for Redis) or any Python
                   object (for MemoryBackend).
            ttl:   Time-to-live in seconds (default 1 hour).
        """
        try:
            if self._is_redis:
                self._backend.set_json(key, value, ttl=ttl)  # type: ignore[union-attr]
            else:
                self._backend.set(key, value, ttl=ttl)  # type: ignore[union-attr]
        except Exception as exc:
            logger.warning("CacheRepository.set failed for key=%s: %s", key, exc)

    def delete(self, key: str) -> None:
        """Remove *key* from the cache (no-op if absent)."""
        try:
            self._backend.delete(key)
        except Exception as exc:
            logger.warning("CacheRepository.delete failed for key=%s: %s", key, exc)

    def exists(self, key: str) -> bool:
        """Return ``True`` if *key* is present and not expired."""
        try:
            if self._is_redis:
                # RedisClient has no native .exists — fall back to get check
                return self._backend.get_json(key) is not None  # type: ignore[union-attr]
            return self._backend.exists(key)  # type: ignore[union-attr]
        except Exception as exc:
            logger.warning("CacheRepository.exists failed for key=%s: %s", key, exc)
            return False

    def get_or_set(
        self,
        key: str,
        factory: Callable[[], Any],
        ttl: int = 3600,
    ) -> Any:
        """Return the cached value for *key*, computing and caching it if absent.

        Args:
            key:     Cache key.
            factory: Zero-argument callable that produces the value on a miss.
            ttl:     TTL for the newly cached entry.

        Returns:
            The cached or freshly computed value.
        """
        value = self.get(key)
        if value is None:
            try:
                value = factory()
            except Exception as exc:
                logger.error(
                    "CacheRepository.get_or_set: factory raised for key=%s: %s", key, exc
                )
                raise
            self.set(key, value, ttl=ttl)
        return value

    def invalidate_prefix(self, prefix: str) -> int:
        """Delete all keys whose name starts with *prefix*.

        Args:
            prefix: Key prefix to match (e.g. ``"model:"``).

        Returns:
            The number of keys that were deleted.
        """
        try:
            pattern = prefix + "*"
            matching = self._backend.keys(pattern)
            count = 0
            for key in matching:
                self._backend.delete(key)
                count += 1
            if count:
                logger.debug(
                    "CacheRepository.invalidate_prefix: removed %d keys with prefix '%s'",
                    count, prefix,
                )
            return count
        except Exception as exc:
            logger.warning(
                "CacheRepository.invalidate_prefix failed for prefix=%s: %s", prefix, exc
            )
            return 0

    def stats(self) -> dict:
        """Return cache backend information.

        Returns:
            A dict with keys ``"backend"`` (class name) and ``"connected"``
            (``True`` for MemoryBackend, or ``RedisClient.connected``).
        """
        backend_name = type(self._backend).__name__
        if self._is_redis:
            connected = getattr(self._backend, "connected", False)
        else:
            connected = True  # MemoryBackend is always available
        result: dict[str, Any] = {"backend": backend_name, "connected": connected}
        if isinstance(self._backend, MemoryBackend):
            result.update(self._backend.stats())
        return result
