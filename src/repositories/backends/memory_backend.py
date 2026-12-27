"""
Bounded in-memory LRU cache backend for the CacheRepository.

Used as the cache fallback when Redis is unavailable (solo profile) or when
the dev/production profile cannot reach Redis.  All operations are thread-safe
via a single ``threading.Lock``.
"""

from __future__ import annotations

import fnmatch
import logging
import threading
import time
from collections import OrderedDict
from typing import Any

logger = logging.getLogger(__name__)


class MemoryBackend:
    """
    Bounded in-memory LRU cache. Thread-safe with a threading.Lock.
    Used as cache fallback when Redis is unavailable (solo profile).

    Entries are stored as ``{"value": Any, "expires_at": float | None}``.
    Expired entries are evicted lazily on access; the LRU entry is also evicted
    proactively when the cache is full on ``set``.
    """

    def __init__(self, max_size: int = 10_000) -> None:
        """Initialise with a maximum number of entries.

        Args:
            max_size: Upper bound on live entries.  LRU eviction kicks in once
                      this limit is reached.
        """
        self._max_size = max_size
        self._store: OrderedDict[str, dict[str, Any]] = OrderedDict()
        self._lock = threading.Lock()
        self._hits = 0
        self._misses = 0

    # ------------------------------------------------------------------
    # Public interface
    # ------------------------------------------------------------------

    def get(self, key: str) -> Any | None:
        """Return the value for *key*, or ``None`` if missing or expired.

        Moves the entry to the most-recently-used position on a hit.
        """
        with self._lock:
            entry = self._store.get(key)
            if entry is None:
                self._misses += 1
                return None
            if self._is_expired(entry):
                del self._store[key]
                self._misses += 1
                return None
            # Move to end (most-recently-used)
            self._store.move_to_end(key)
            self._hits += 1
            return entry["value"]

    def set(self, key: str, value: Any, ttl: int = 3600) -> None:
        """Store *value* under *key* with an optional TTL in seconds.

        Evicts the least-recently-used entry when the cache is full.

        Args:
            key:   Cache key.
            value: Arbitrary Python object to store.
            ttl:   Time-to-live in seconds.  ``0`` or negative means no expiry.
        """
        expires_at: float | None = (time.monotonic() + ttl) if ttl > 0 else None
        with self._lock:
            if key in self._store:
                self._store.move_to_end(key)
            self._store[key] = {"value": value, "expires_at": expires_at}
            # Evict LRU entries until within max_size
            while len(self._store) > self._max_size:
                evicted_key, _ = self._store.popitem(last=False)
                logger.debug("MemoryBackend: evicted LRU key '%s'", evicted_key)

    def delete(self, key: str) -> None:
        """Remove *key* from the cache (no-op if absent)."""
        with self._lock:
            self._store.pop(key, None)

    def exists(self, key: str) -> bool:
        """Return ``True`` if *key* is present and not expired."""
        with self._lock:
            entry = self._store.get(key)
            if entry is None:
                return False
            if self._is_expired(entry):
                del self._store[key]
                return False
            return True

    def keys(self, pattern: str = "*") -> list[str]:
        """Return all non-expired keys matching *pattern* (glob syntax).

        Args:
            pattern: A glob pattern (e.g. ``"model:*"``).  ``"*"`` returns all.
        """
        with self._lock:
            now = time.monotonic()
            live_keys = [
                k
                for k, v in self._store.items()
                if v.get("expires_at") is None or v["expires_at"] > now
            ]
        return fnmatch.filter(live_keys, pattern)

    def clear(self) -> None:
        """Remove all entries from the cache."""
        with self._lock:
            self._store.clear()
            self._hits = 0
            self._misses = 0

    def size(self) -> int:
        """Return the current number of entries (including possibly-expired ones)."""
        with self._lock:
            return len(self._store)

    def stats(self) -> dict:
        """Return cache statistics.

        Returns:
            A dict with keys ``size``, ``max_size``, ``hits``, and ``misses``.
        """
        with self._lock:
            return {
                "size": len(self._store),
                "max_size": self._max_size,
                "hits": self._hits,
                "misses": self._misses,
            }

    # ------------------------------------------------------------------
    # Internal helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _is_expired(entry: dict) -> bool:
        """Return ``True`` if *entry* has a non-``None`` expiry in the past."""
        expires_at = entry.get("expires_at")
        return expires_at is not None and time.monotonic() > expires_at
