"""
Repository factory — auto-selects backends based on AimranConfig profile.

Profile → backend mapping
--------------------------
solo        SQLite for models/experiments/users; MemoryBackend for cache.
dev         SQLite for all repos; Redis for cache (falls back to Memory).
production  PostgresBackend for models (SQLite fallback); SQLite for
            experiments/users; Redis for cache (falls back to Memory).

Usage::

    from src.repositories.factory import get_repositories
    repos = get_repositories()
    champion = repos.models.get_champion()
"""

from __future__ import annotations

from typing import TYPE_CHECKING

if TYPE_CHECKING:
    from src.aimran_config import AimranConfig

import logging
from dataclasses import dataclass

from src.repositories.cache_repository import CacheRepository
from src.repositories.experiment_repository import ExperimentRepository
from src.repositories.model_repository import ModelRepository
from src.repositories.user_repository import UserRepository

logger = logging.getLogger(__name__)


@dataclass
class RepositorySet:
    """All repositories — pass this around instead of individual repos.

    Attributes:
        models:      Model registry repository.
        experiments: Experiment and run tracking repository.
        users:       User account repository.
        cache:       Cache repository (Redis or in-memory).
    """

    models: ModelRepository
    experiments: ExperimentRepository
    users: UserRepository
    cache: CacheRepository


_repo_set: RepositorySet | None = None


def create_repositories(config: AimranConfig | None = None) -> RepositorySet:
    """Create repositories appropriate for the current deployment profile.

    Profile logic:

    - **solo**:       SQLite for models/experiments/users, MemoryBackend for cache.
    - **dev**:        SQLite for models/experiments/users; Redis for cache if
                      reachable, otherwise MemoryBackend.
    - **production**: PostgresBackend for models (SQLite fallback if Postgres is
                      unavailable); SQLite for experiments/users; Redis for cache
                      if reachable, otherwise MemoryBackend.

    Args:
        config: An :class:`AimranConfig` instance.  When ``None`` the global
                singleton is loaded via ``src.aimran_config.get_config``.

    Returns:
        A fully initialised :class:`RepositorySet`.
    """
    # Lazy import to avoid circular imports at module load time
    from src.aimran_config import get_config  # type: ignore[import]

    cfg = config or get_config()

    # ------------------------------------------------------------------
    # 1. Always initialise SQLite schema first
    # ------------------------------------------------------------------
    from src.db.sqlite_schema import init_sqlite
    from src.repositories.backends.memory_backend import MemoryBackend
    from src.repositories.backends.sqlite_backend import SQLiteBackend

    sqlite_path = cfg.sqlite_path
    logger.info("create_repositories: profile=%s, sqlite_path=%s", cfg.profile, sqlite_path)

    try:
        init_sqlite(sqlite_path, wal=cfg.storage.sqlite_wal)
    except Exception as exc:
        logger.error("create_repositories: init_sqlite failed (%s) — attempting to continue", exc)

    sqlite_backend = SQLiteBackend(sqlite_path)

    # ------------------------------------------------------------------
    # 2. Decide model backend based on profile
    # ------------------------------------------------------------------
    model_backend: SQLiteBackend | object = sqlite_backend

    if cfg.is_production and cfg.storage.postgres.enabled:
        from src.repositories.backends.postgres_backend import PostgresBackend

        pg_url = cfg.storage.postgres.url or None
        pg_backend = PostgresBackend(db_url=pg_url, sqlite_fallback=sqlite_backend)
        if pg_backend.available:
            model_backend = pg_backend
            logger.info("create_repositories: using PostgresBackend for models")
        else:
            logger.warning(
                "create_repositories: Postgres unavailable "
                "— falling back to SQLiteBackend for models"
            )

    # ------------------------------------------------------------------
    # 3. Decide cache backend based on profile
    # ------------------------------------------------------------------
    cache_backend: object = MemoryBackend()

    if cfg.is_dev or cfg.is_production:
        if cfg.storage.redis.enabled:
            try:
                from src.storage.redis_client import RedisClient

                client = RedisClient(url=cfg.storage.redis.url)
                if client.connected:
                    cache_backend = client
                    logger.info("create_repositories: using RedisClient for cache")
                else:
                    logger.warning(
                        "create_repositories: Redis not connected — using MemoryBackend for cache"
                    )
            except Exception as exc:
                logger.warning(
                    "create_repositories: Redis init failed (%s) — using MemoryBackend for cache",
                    exc,
                )
        else:
            logger.info(
                "create_repositories: Redis disabled in config — using MemoryBackend for cache"
            )

    # ------------------------------------------------------------------
    # 4. Assemble the RepositorySet
    # ------------------------------------------------------------------
    repo_set = RepositorySet(
        models=ModelRepository(model_backend),  # type: ignore[arg-type]
        experiments=ExperimentRepository(sqlite_backend),
        users=UserRepository(sqlite_backend),
        cache=CacheRepository(cache_backend),  # type: ignore[arg-type]
    )

    logger.info(
        "create_repositories: ready — models=%s, cache=%s",
        type(model_backend).__name__,
        type(cache_backend).__name__,
    )
    return repo_set


def get_repositories(config: AimranConfig | None = None) -> RepositorySet:
    """Return the cached singleton :class:`RepositorySet`, creating it if needed.

    Args:
        config: Passed to :func:`create_repositories` on first call only.

    Returns:
        The shared :class:`RepositorySet` for this process.
    """
    global _repo_set
    if _repo_set is None:
        _repo_set = create_repositories(config)
    return _repo_set


def reset_repositories() -> None:
    """Clear the cached singleton (useful in tests and hot-reload scenarios)."""
    global _repo_set
    _repo_set = None
    logger.debug("reset_repositories: singleton cleared")
