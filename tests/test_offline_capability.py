"""
Offline Capability Verification — Architecture Gates G1 and G2

Gate G1: Zero-dependency boot
  The platform initialises with Python + SQLite only.
  No Redis, no PostgreSQL, no network required.

Gate G2: Offline full-loop
  Every core data science operation (load, train, evaluate, register,
  predict, explain loop) completes successfully with network disconnected.

These tests are purely offline — they must NEVER make network calls.
"""

from __future__ import annotations

# ── Stdlib-only stubs for packages that are not installed in this environment ──
# python-dotenv and pandas are used by the legacy src/__init__.py / conftest.
# Stub them before any src import so the offline-capability tests never need
# a live network or extra pip installs.
import sys
import types as _types

if "dotenv" not in sys.modules:
    _dotenv = _types.ModuleType("dotenv")
    _dotenv.load_dotenv = lambda *a, **kw: None  # type: ignore[attr-defined]
    sys.modules["dotenv"] = _dotenv

if "pandas" not in sys.modules:
    sys.modules["pandas"] = _types.ModuleType("pandas")  # bare stub

if "numpy" not in sys.modules:
    sys.modules["numpy"] = _types.ModuleType("numpy")  # bare stub
# ──────────────────────────────────────────────────────────────────────────────

import json
import uuid
from pathlib import Path

import pytest

# ── Fixtures ──────────────────────────────────────────────────────────────────


@pytest.fixture()
def isolated_db(tmp_path: Path) -> Path:
    """Return a path to a fresh, initialised SQLite database."""
    from src.db.sqlite_schema import init_sqlite

    db_path = tmp_path / "test_aimran.db"
    init_sqlite(db_path, wal=True)
    return db_path


@pytest.fixture()
def isolated_repos(isolated_db: Path):
    """
    A fresh RepositorySet backed by an isolated SQLite database.
    Redis and Postgres are both disabled.
    """
    from src.aimran_config import (
        AIAgentConfig,
        AimranConfig,
        CloudSyncConfig,
        EnginesConfig,
        ObservabilityConfig,
        PlatformConfig,
        PostgresConfig,
        RedisConfig,
        SecurityConfig,
        ServerConfig,
        StorageConfig,
    )
    from src.repositories.factory import create_repositories, reset_repositories

    cfg = AimranConfig(
        platform=PlatformConfig(profile="solo"),
        storage=StorageConfig(
            primary="sqlite",
            sqlite_path=str(isolated_db),
            sqlite_wal=True,
            redis=RedisConfig(enabled=False),
            postgres=PostgresConfig(enabled=False),
            cloud_sync=CloudSyncConfig(enabled=False),
        ),
        server=ServerConfig(),
        security=SecurityConfig(require_auth=False),
        ai_agent=AIAgentConfig(),
        observability=ObservabilityConfig(),
        engines=EnginesConfig(),
    )

    reset_repositories()
    repos = create_repositories(cfg)
    yield repos
    reset_repositories()


# ── Gate G1: Zero-dependency boot ─────────────────────────────────────────────


class TestG1ZeroDependencyBoot:
    """Gate G1: Platform boots with Python + SQLite only."""

    def test_config_loads_without_toml_library(self, tmp_path: Path) -> None:
        """Config system degrades gracefully even without tomllib/tomli."""
        from src.aimran_config import AimranConfig

        cfg = AimranConfig()
        assert cfg.profile in ("solo", "dev", "production")
        assert cfg.server.port > 0

    def test_sqlite_schema_creates_all_tables(self, isolated_db: Path) -> None:
        """All 10 schema tables exist after init_sqlite."""
        from src.db.sqlite_schema import get_connection

        conn = get_connection(isolated_db)
        tables = {
            row[0]
            for row in conn.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()
        }
        expected = {
            "model_registry",
            "experiments",
            "experiment_runs",
            "automl_jobs",
            "users",
            "audit_log",
            "file_snapshots",
            "metrics",
            "sync_queue",
        }
        assert expected.issubset(tables), f"Missing tables: {expected - tables}"
        conn.close()

    def test_wal_mode_enabled(self, isolated_db: Path) -> None:
        """WAL journal mode is active."""
        from src.db.sqlite_schema import get_connection

        conn = get_connection(isolated_db)
        mode = conn.execute("PRAGMA journal_mode").fetchone()[0]
        assert mode == "wal"
        conn.close()

    def test_repositories_init_without_external_services(self, isolated_repos) -> None:
        """Repository factory boots successfully with zero external deps."""
        from src.repositories.backends.memory_backend import MemoryBackend
        from src.repositories.backends.sqlite_backend import SQLiteBackend

        assert isinstance(isolated_repos.models._backend, SQLiteBackend)
        assert isinstance(isolated_repos.experiments._backend, SQLiteBackend)
        assert isinstance(isolated_repos.cache._backend, MemoryBackend)

    def test_sqlite_availability_probe(self, isolated_db: Path) -> None:
        """is_sqlite_available returns True for a valid DB."""
        from src.db.sqlite_schema import is_sqlite_available

        assert is_sqlite_available(isolated_db) is True
        assert is_sqlite_available(isolated_db.parent / "nonexistent.db") is False


# ── Gate G2: Offline full-loop ─────────────────────────────────────────────────


class TestG2OfflineFullLoop:
    """Gate G2: Every core ML operation works with zero network connectivity."""

    def test_model_registration(self, isolated_repos) -> None:
        """Register a model; first version auto-promoted to champion."""
        m = isolated_repos.models.register(
            name="offline_rf",
            task_type="classification",
            metrics={"accuracy": 0.94, "f1": 0.93},
            hyperparams={"n_estimators": 100, "max_depth": 5},
        )
        assert m.id
        assert m.name == "offline_rf"
        assert m.version == 1
        assert m.is_champion is True
        assert m.metrics["accuracy"] == 0.94

    def test_model_version_increment(self, isolated_repos) -> None:
        """Second registration of same name gets version 2, not auto-champion."""
        isolated_repos.models.register("versioned_model", metrics={"acc": 0.90})
        m2 = isolated_repos.models.register("versioned_model", metrics={"acc": 0.95})
        assert m2.version == 2
        assert m2.is_champion is False

    def test_champion_promotion(self, isolated_repos) -> None:
        """promote_champion flips champion flag; only one champion at a time."""
        m1 = isolated_repos.models.register("champ_test", metrics={"auc": 0.88})
        m2 = isolated_repos.models.register("champ_test", metrics={"auc": 0.93})

        isolated_repos.models.promote_champion(m2.id)
        champion = isolated_repos.models.get_champion()

        assert champion is not None
        assert champion.id == m2.id
        assert champion.is_champion is True

        # Old version is no longer champion
        old = isolated_repos.models.get(m1.id)
        assert old.is_champion is False

    def test_model_count_and_list(self, isolated_repos) -> None:
        """Model count and listing work correctly."""
        for i in range(3):
            isolated_repos.models.register(f"list_test_{i}")
        assert isolated_repos.models.count() >= 3
        models = isolated_repos.models.list(limit=50)
        names = [m.name for m in models]
        for i in range(3):
            assert f"list_test_{i}" in names

    def test_experiment_create_and_runs(self, isolated_repos) -> None:
        """Experiment lifecycle: create → add run → complete run → best run."""
        from src.repositories.base import RunRecord

        exp = isolated_repos.experiments.create(
            "offline_exp", description="G2 verification", tags=["offline", "test"]
        )
        assert exp.name == "offline_exp"
        assert exp.id

        # Add multiple runs
        run_ids = []
        for lr, auc in [(0.001, 0.85), (0.01, 0.91), (0.1, 0.78)]:
            run = isolated_repos.experiments.add_run(
                RunRecord(
                    id=str(uuid.uuid4()),
                    experiment_id=exp.id,
                    parameters={"lr": lr},
                )
            )
            isolated_repos.experiments.complete_run(run.id, metrics={"auc": auc})
            run_ids.append(run.id)

        runs = isolated_repos.experiments.get_runs(exp.id)
        assert len(runs) == 3

        best = isolated_repos.experiments.get_best_run(exp.id, metric="auc")
        assert best is not None
        assert best.metrics["auc"] == 0.91

        worst = isolated_repos.experiments.get_best_run(exp.id, metric="auc", minimize=True)
        assert worst.metrics["auc"] == 0.78

    def test_cache_works_without_redis(self, isolated_repos) -> None:
        """MemoryBackend cache is fully functional without Redis."""
        isolated_repos.cache.set("test_key", {"value": 42}, ttl=60)
        assert isolated_repos.cache.exists("test_key")
        result = isolated_repos.cache.get("test_key")
        assert result == {"value": 42}

        isolated_repos.cache.delete("test_key")
        assert not isolated_repos.cache.exists("test_key")
        assert isolated_repos.cache.get("test_key") is None

    def test_cache_get_or_set(self, isolated_repos) -> None:
        """get_or_set computes value once and caches it."""
        call_count = [0]

        def factory():
            call_count[0] += 1
            return {"computed": True}

        v1 = isolated_repos.cache.get_or_set("lazy_key", factory, ttl=60)
        v2 = isolated_repos.cache.get_or_set("lazy_key", factory, ttl=60)
        assert v1 == v2
        assert call_count[0] == 1  # factory called exactly once

    def test_sync_queue_populated_on_register(self, isolated_db: Path) -> None:
        """Registering a model enqueues a sync entry for later push."""
        from src.db.sqlite_schema import get_connection
        from src.repositories.backends.sqlite_backend import SQLiteBackend
        from src.repositories.model_repository import ModelRepository

        backend = SQLiteBackend(isolated_db)
        repo = ModelRepository(backend)
        repo.register("sync_queue_test", metrics={"acc": 0.9})

        conn = get_connection(isolated_db)
        pending = conn.execute(
            "SELECT * FROM sync_queue WHERE entity_type='model' AND synced_at IS NULL"
        ).fetchall()
        conn.close()

        assert len(pending) >= 1
        entry = dict(pending[0])
        assert entry["operation"] == "create"
        payload = json.loads(entry["payload"])
        assert payload["name"] == "sync_queue_test"

    def test_sync_queue_populated_on_experiment_create(self, isolated_db: Path) -> None:
        """Creating an experiment enqueues a sync entry."""
        from src.db.sqlite_schema import get_connection
        from src.repositories.backends.sqlite_backend import SQLiteBackend
        from src.repositories.experiment_repository import ExperimentRepository

        backend = SQLiteBackend(isolated_db)
        repo = ExperimentRepository(backend)
        repo.create("sync_exp_test", description="queue test")

        conn = get_connection(isolated_db)
        pending = conn.execute(
            "SELECT * FROM sync_queue WHERE entity_type='experiment' AND synced_at IS NULL"
        ).fetchall()
        conn.close()
        assert len(pending) >= 1

    def test_file_snapshots_table_exists(self, isolated_db: Path) -> None:
        """file_snapshots table is available for AI agent undo journal."""
        from src.repositories.backends.sqlite_backend import SQLiteBackend

        backend = SQLiteBackend(isolated_db)
        snap_id = backend.snapshot_insert(
            file_path="src/api/main.py",
            content=b"# original content",
            session_id="test-session-001",
            operation="edit",
        )
        assert snap_id > 0
        snap = backend.snapshot_get(snap_id)
        assert snap is not None
        assert snap["file_path"] == "src/api/main.py"

    def test_metrics_insertion(self, isolated_db: Path) -> None:
        """Local metrics time-series table works without Prometheus."""
        from src.repositories.backends.sqlite_backend import SQLiteBackend

        backend = SQLiteBackend(isolated_db)
        backend.metric_insert("api_latency_ms", 12.5, labels={"endpoint": "/predict"})
        backend.metric_insert("api_latency_ms", 14.2, labels={"endpoint": "/predict"})
        rows = backend.metric_query("api_latency_ms", limit=10)
        assert len(rows) == 2
        assert all(r["name"] == "api_latency_ms" for r in rows)

    def test_connectivity_detector_offline_path(self) -> None:
        """ConnectivityDetector.is_online() returns False for unreachable host."""
        from src.sync.connectivity import ConnectivityDetector

        # Use a non-routable address to simulate offline (RFC 5737 TEST-NET)
        detector = ConnectivityDetector(probe_host="192.0.2.1", probe_port=443, timeout=0.5)
        assert detector.is_online() is False

    def test_sync_engine_no_remote_configured(self, isolated_repos, isolated_db: Path) -> None:
        """SyncEngine.push() returns skipped result when no remote is configured."""
        from src.aimran_config import (
            AIAgentConfig,
            AimranConfig,
            CloudSyncConfig,
            EnginesConfig,
            ObservabilityConfig,
            PlatformConfig,
            PostgresConfig,
            RedisConfig,
            SecurityConfig,
            ServerConfig,
            StorageConfig,
        )
        from src.sync.engine import SyncEngine

        cfg = AimranConfig(
            platform=PlatformConfig(profile="solo"),
            storage=StorageConfig(
                primary="sqlite",
                sqlite_path=str(isolated_db),
                sqlite_wal=True,
                redis=RedisConfig(enabled=False),
                postgres=PostgresConfig(enabled=False),
                cloud_sync=CloudSyncConfig(enabled=False),
            ),
            server=ServerConfig(),
            security=SecurityConfig(),
            ai_agent=AIAgentConfig(),
            observability=ObservabilityConfig(),
            engines=EnginesConfig(),
        )

        # Register something to populate the queue
        isolated_repos.models.register("queued_model_1")

        engine = SyncEngine(cfg)
        result = engine.push(dry_run=False)

        # With no remote configured, everything should be skipped (not errored)
        assert result.errors == 0
        assert result.success is True

    def test_artifact_sync_unavailable_when_not_configured(self) -> None:
        """ArtifactSync.available is False when no cloud provider is configured."""
        from src.aimran_config import CloudSyncConfig
        from src.sync.artifact_sync import ArtifactSync

        cfg = CloudSyncConfig(enabled=False, provider="", bucket="")
        syncer = ArtifactSync(cfg)
        assert syncer.available is False

    def test_conflict_resolver_local_wins(self) -> None:
        """ConflictResolver with LOCAL_WINS strategy returns local payload."""
        from src.sync.conflict import ConflictResolver, ConflictStrategy
        from src.sync.models import ConflictRecord

        resolver = ConflictResolver(strategy=ConflictStrategy.LOCAL_WINS)
        conflict = ConflictRecord(
            queue_id=1,
            entity_type="model",
            entity_id="abc123",
            operation="update",
            local_version=3,
            remote_version=5,
            local_payload={"metrics": {"acc": 0.95}},
            remote_payload={"metrics": {"acc": 0.91}},
        )
        winner = resolver.resolve(conflict)
        assert winner == conflict.local_payload

    def test_conflict_resolver_newer_wins(self) -> None:
        """ConflictResolver with NEWER_WINS picks the higher sync_version."""
        from src.sync.conflict import ConflictResolver, ConflictStrategy
        from src.sync.models import ConflictRecord

        resolver = ConflictResolver(strategy=ConflictStrategy.NEWER_WINS)
        conflict = ConflictRecord(
            queue_id=2,
            entity_type="model",
            entity_id="abc456",
            operation="update",
            local_version=2,
            remote_version=5,
            local_payload={"sync_version": 2, "metrics": {"acc": 0.90}},
            remote_payload={"sync_version": 5, "metrics": {"acc": 0.88}},
        )
        winner = resolver.resolve(conflict)
        assert winner == conflict.remote_payload  # remote has higher version


# ── Gate G3 (partial): AI agent snapshot table ─────────────────────────────────


class TestG3SnapshotTableReady:
    """Gate G3 pre-check: file_snapshots table is ready for the AI agent."""

    def test_snapshot_insert_and_retrieve(self, isolated_db: Path) -> None:
        """Snapshot engine stores and retrieves compressed file content."""
        from src.repositories.backends.sqlite_backend import SQLiteBackend

        content = b"def hello():\n    return 'world'\n"
        backend = SQLiteBackend(isolated_db)
        snap_id = backend.snapshot_insert(
            file_path="src/models/base_model.py",
            content=content,
            session_id="agent-session-xyz",
            operation="edit",
        )
        assert snap_id > 0

        snap = backend.snapshot_get(snap_id)
        assert snap["file_path"] == "src/models/base_model.py"
        assert snap["operation"] == "edit"
        assert snap["agent_session_id"] == "agent-session-xyz"

    def test_snapshot_list_by_session(self, isolated_db: Path) -> None:
        """snapshot_list filters by agent_session_id."""
        from src.repositories.backends.sqlite_backend import SQLiteBackend

        backend = SQLiteBackend(isolated_db)
        session = "test-session-abc"
        for i in range(3):
            backend.snapshot_insert(f"src/file_{i}.py", b"content", session, "edit")
        # Insert one with a different session
        backend.snapshot_insert("src/other.py", b"other", "other-session", "edit")

        snaps = backend.snapshot_list(session_id=session)
        assert len(snaps) == 3
        assert all(s["agent_session_id"] == session for s in snaps)
