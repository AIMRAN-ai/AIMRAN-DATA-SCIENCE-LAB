"""
Abstract base interfaces and typed record dataclasses for the repository layer.

All concrete repositories implement Repository[T] and return typed dataclass
instances rather than raw dicts, keeping business logic decoupled from storage.
"""

from __future__ import annotations

import logging
from abc import ABC, abstractmethod
from dataclasses import dataclass, field
from typing import Generic, TypeVar

logger = logging.getLogger(__name__)

T = TypeVar("T")


# ---------------------------------------------------------------------------
# Generic repository interface
# ---------------------------------------------------------------------------


class Repository(ABC, Generic[T]):
    """Abstract base class for all repositories.

    Defines the minimal CRUD surface that every backend must implement.
    Concrete repositories extend this with domain-specific query methods.
    """

    @abstractmethod
    def get(self, id: str) -> T | None:
        """Return the entity with the given *id*, or ``None`` if not found."""

    @abstractmethod
    def list(
        self,
        filters: dict | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> list[T]:
        """Return a page of entities matching *filters*.

        Args:
            filters: Optional key/value pairs to filter by (backend-specific).
            limit:   Maximum number of results to return.
            offset:  Number of results to skip (for pagination).
        """

    @abstractmethod
    def save(self, entity: T) -> T:
        """Persist *entity*, inserting or updating as needed.

        Returns the persisted entity (may include server-generated fields).
        """

    @abstractmethod
    def delete(self, id: str) -> bool:
        """Delete the entity with the given *id*.

        Returns ``True`` if a row was removed, ``False`` if nothing matched.
        """

    @abstractmethod
    def exists(self, id: str) -> bool:
        """Return ``True`` if an entity with *id* exists in the store."""

    @abstractmethod
    def count(self, filters: dict | None = None) -> int:
        """Return the total number of entities matching *filters*."""


# ---------------------------------------------------------------------------
# Typed record dataclasses
# ---------------------------------------------------------------------------


@dataclass
class ModelRecord:
    """Represents a single model registration entry in the model registry."""

    id: str
    name: str
    version: int = 1
    task_type: str = "classification"
    metrics: dict = field(default_factory=dict)
    hyperparams: dict = field(default_factory=dict)
    artifact_path: str | None = None
    sha256_checksum: str | None = None
    is_champion: bool = False
    feature_names: list[str] = field(default_factory=list)
    model_blob: bytes | None = None
    created_at: str = ""
    updated_at: str = ""
    sync_status: str = "local"
    sync_version: int = 0


@dataclass
class ExperimentRecord:
    """Represents a named experiment (a logical grouping of runs)."""

    id: str
    name: str
    description: str = ""
    tags: list[str] = field(default_factory=list)
    created_at: str = ""
    sync_status: str = "local"


@dataclass
class RunRecord:
    """Represents a single execution run within an experiment."""

    id: str
    experiment_id: str
    parameters: dict = field(default_factory=dict)
    metrics: dict = field(default_factory=dict)
    status: str = "running"
    start_time: str = ""
    end_time: str | None = None
    sync_status: str = "local"


@dataclass
class UserRecord:
    """Represents a platform user account."""

    id: str
    username: str
    email: str = ""
    password_hash: str = ""
    role: str = "DATA_SCIENTIST"
    is_active: bool = True
    created_at: str = ""


# ---------------------------------------------------------------------------
# Domain-specific base classes
# ---------------------------------------------------------------------------


class ModelRepositoryBase(Repository[ModelRecord], ABC):
    """Extended interface for model-registry repositories.

    Adds champion-promotion and version-listing operations on top of the
    generic CRUD surface.
    """

    @abstractmethod
    def get_champion(self) -> ModelRecord | None:
        """Return the current champion model, or ``None`` if none is set."""

    @abstractmethod
    def promote_champion(self, id: str) -> bool:
        """Promote the model identified by *id* to champion status.

        Demotes all other versions of the same model name first.
        Returns ``True`` on success.
        """

    @abstractmethod
    def list_versions(self, name: str) -> list[ModelRecord]:
        """Return all registered versions of a model by *name*, newest first."""


class ExperimentRepositoryBase(Repository[ExperimentRecord], ABC):
    """Extended interface for experiment-tracking repositories.

    Adds run management and best-run queries on top of the generic CRUD surface.
    """

    @abstractmethod
    def get_by_name(self, name: str) -> ExperimentRecord | None:
        """Return the experiment with the given *name*, or ``None``."""

    @abstractmethod
    def add_run(self, run: RunRecord) -> RunRecord:
        """Persist a new run, returning the saved record."""

    @abstractmethod
    def get_runs(self, experiment_id: str, limit: int = 100) -> list[RunRecord]:
        """Return the most recent *limit* runs for an experiment."""

    @abstractmethod
    def get_best_run(
        self,
        experiment_id: str,
        metric: str,
        minimize: bool = False,
    ) -> RunRecord | None:
        """Return the run with the best value for *metric*.

        Args:
            experiment_id: Scope the search to this experiment.
            metric:        Key inside the run's ``metrics`` dict to rank by.
            minimize:      When ``True`` pick the lowest value; otherwise highest.
        """
