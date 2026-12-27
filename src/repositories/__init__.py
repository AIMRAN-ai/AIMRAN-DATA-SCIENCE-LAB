"""
Repository pattern for Aimran Data Science Lab v3.0.

Provides a unified data-access interface that works with:
  - SQLite  (solo + dev profiles — zero external deps)
  - PostgreSQL (production profile — wraps existing storage layer)
  - In-memory (cache fallback — always available)

Usage:
    from src.repositories import get_repositories
    repos = get_repositories()          # uses cached singleton
    model = repos.models.get("my_model")
"""

from __future__ import annotations

from src.repositories.factory import RepositorySet, create_repositories, get_repositories

__all__ = ["create_repositories", "get_repositories", "RepositorySet"]
