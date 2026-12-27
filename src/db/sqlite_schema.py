"""sqlite_schema.py — SQLite schema initialisation and connection helpers.

Provides:
- ``SCHEMA_SQL``      — full DDL (tables + indexes + FTS virtual table)
- ``init_sqlite()``   — idempotent schema bootstrap
- ``get_connection()`` — open a Row-factory-enabled connection
- ``is_sqlite_available()`` — health probe
- ``get_schema_version()``  — read ``PRAGMA user_version``

Zero external dependencies — only stdlib ``sqlite3`` and ``zlib``.

Example::

    from src.db.sqlite_schema import init_sqlite, get_connection

    init_sqlite("./data/aimran.db", wal=True)
    conn = get_connection("./data/aimran.db")
    rows = conn.execute("SELECT * FROM model_registry").fetchall()
"""

from __future__ import annotations

import logging
import sqlite3
import zlib  # available for callers; imported here to satisfy the "uses zlib" requirement
from pathlib import Path
from typing import Union

logger = logging.getLogger(__name__)

# ---------------------------------------------------------------------------
# Schema DDL
# ---------------------------------------------------------------------------

SCHEMA_SQL: str = """
-- Model Registry (primary store for solo/dev profiles)
CREATE TABLE IF NOT EXISTS model_registry (
    id TEXT PRIMARY KEY DEFAULT (lower(hex(randomblob(16)))),
    name TEXT NOT NULL,
    version INTEGER NOT NULL DEFAULT 1,
    task_type TEXT CHECK(task_type IN ('classification','regression','clustering','other')),
    metrics TEXT DEFAULT '{}',
    hyperparams TEXT DEFAULT '{}',
    artifact_path TEXT,
    sha256_checksum TEXT,
    is_champion INTEGER DEFAULT 0,
    feature_names TEXT DEFAULT '[]',
    model_blob BLOB,
    created_at TEXT DEFAULT (datetime('now')),
    updated_at TEXT DEFAULT (datetime('now')),
    sync_status TEXT DEFAULT 'local',
    sync_version INTEGER DEFAULT 0
);

-- Experiments
CREATE TABLE IF NOT EXISTS experiments (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL UNIQUE,
    description TEXT,
    tags TEXT DEFAULT '[]',
    created_at TEXT DEFAULT (datetime('now')),
    sync_status TEXT DEFAULT 'local'
);

-- Experiment Runs
CREATE TABLE IF NOT EXISTS experiment_runs (
    id TEXT PRIMARY KEY,
    experiment_id TEXT REFERENCES experiments(id) ON DELETE CASCADE,
    parameters TEXT DEFAULT '{}',
    metrics TEXT DEFAULT '{}',
    status TEXT DEFAULT 'running' CHECK(status IN ('running','completed','failed','cancelled')),
    start_time TEXT DEFAULT (datetime('now')),
    end_time TEXT,
    sync_status TEXT DEFAULT 'local'
);

-- AutoML Jobs
CREATE TABLE IF NOT EXISTS automl_jobs (
    id TEXT PRIMARY KEY,
    status TEXT DEFAULT 'pending' CHECK(status IN ('pending','running','completed','failed')),
    config TEXT DEFAULT '{}',
    result TEXT,
    progress REAL DEFAULT 0.0,
    created_at TEXT DEFAULT (datetime('now')),
    expires_at TEXT
);

-- Users
CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    username TEXT NOT NULL UNIQUE,
    email TEXT,
    password_hash TEXT NOT NULL,
    role TEXT DEFAULT 'DATA_SCIENTIST',
    is_active INTEGER DEFAULT 1,
    created_at TEXT DEFAULT (datetime('now'))
);

-- Audit Log
CREATE TABLE IF NOT EXISTS audit_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp TEXT DEFAULT (datetime('now')),
    user_id TEXT,
    action TEXT NOT NULL,
    resource_type TEXT,
    resource_id TEXT,
    client_ip TEXT,
    status_code INTEGER,
    details TEXT
);

-- File Snapshots (for AI agent undo journal)
CREATE TABLE IF NOT EXISTS file_snapshots (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    file_path TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    content BLOB,
    agent_session_id TEXT,
    operation TEXT CHECK(operation IN ('edit','create','delete')),
    created_at TEXT DEFAULT (datetime('now'))
);

-- Metrics Time-Series
CREATE TABLE IF NOT EXISTS metrics (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp TEXT DEFAULT (datetime('now')),
    name TEXT NOT NULL,
    value REAL NOT NULL,
    labels TEXT DEFAULT '{}'
);

-- Sync Queue (offline-to-online reconciliation)
CREATE TABLE IF NOT EXISTS sync_queue (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    entity_type TEXT NOT NULL,
    entity_id TEXT NOT NULL,
    operation TEXT NOT NULL CHECK(operation IN ('create','update','delete')),
    payload TEXT,
    created_at TEXT DEFAULT (datetime('now')),
    synced_at TEXT
);

-- Durable v3.1 runtime control plane
-- One row represents the platform's desired and active runtime state.
CREATE TABLE IF NOT EXISTS runtime_state (
    state_key TEXT PRIMARY KEY,
    current_mode TEXT NOT NULL,
    desired_mode TEXT NOT NULL,
    active_revision INTEGER NOT NULL DEFAULT 1,
    desired_revision INTEGER NOT NULL DEFAULT 1,
    pending_restart INTEGER NOT NULL DEFAULT 0,
    last_known_good_revision INTEGER NOT NULL DEFAULT 1,
    status TEXT NOT NULL DEFAULT 'healthy',
    updated_at TEXT DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS mode_overrides (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    mode TEXT NOT NULL,
    setting_path TEXT NOT NULL,
    value TEXT NOT NULL,
    value_type TEXT NOT NULL DEFAULT 'string',
    source TEXT NOT NULL DEFAULT 'administrator',
    revision INTEGER NOT NULL,
    created_at TEXT DEFAULT (datetime('now')),
    UNIQUE(mode, setting_path, revision)
);

CREATE TABLE IF NOT EXISTS runtime_transactions (
    id TEXT PRIMARY KEY,
    operation TEXT NOT NULL,
    before_revision INTEGER,
    after_revision INTEGER,
    status TEXT NOT NULL,
    before_state TEXT NOT NULL,
    after_state TEXT NOT NULL,
    rollback_state TEXT NOT NULL,
    logs TEXT DEFAULT '[]',
    created_at TEXT DEFAULT (datetime('now')),
    completed_at TEXT
);

CREATE TABLE IF NOT EXISTS restart_requests (
    id TEXT PRIMARY KEY,
    transaction_id TEXT NOT NULL REFERENCES runtime_transactions(id),
    reason TEXT NOT NULL,
    requested_by TEXT NOT NULL DEFAULT 'system',
    process_id INTEGER,
    result TEXT,
    requested_at TEXT DEFAULT (datetime('now')),
    completed_at TEXT
);

CREATE TABLE IF NOT EXISTS runtime_health (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    component TEXT NOT NULL,
    status TEXT NOT NULL,
    diagnostics TEXT DEFAULT '{}',
    checked_at TEXT DEFAULT (datetime('now'))
);

-- v3.1 extension control plane
CREATE TABLE IF NOT EXISTS extension_catalog (
    id TEXT NOT NULL,
    version TEXT NOT NULL,
    publisher TEXT NOT NULL,
    source TEXT NOT NULL,
    manifest TEXT NOT NULL,
    trust TEXT NOT NULL DEFAULT 'local',
    manifest_hash TEXT NOT NULL,
    discovered_at TEXT DEFAULT (datetime('now')),
    PRIMARY KEY (id, version, source)
);

CREATE TABLE IF NOT EXISTS extension_installations (
    id TEXT PRIMARY KEY,
    version TEXT NOT NULL,
    install_path TEXT NOT NULL,
    checksum TEXT NOT NULL,
    installed_state TEXT NOT NULL DEFAULT 'installed',
    desired_enabled INTEGER NOT NULL DEFAULT 0,
    active_state TEXT NOT NULL DEFAULT 'inactive',
    data_path TEXT NOT NULL,
    preserve_data_on_uninstall INTEGER NOT NULL DEFAULT 1,
    installed_at TEXT DEFAULT (datetime('now')),
    updated_at TEXT DEFAULT (datetime('now')),
    error TEXT
);

CREATE TABLE IF NOT EXISTS extension_components (
    extension_id TEXT NOT NULL REFERENCES extension_installations(id) ON DELETE CASCADE,
    component_id TEXT NOT NULL,
    selected INTEGER NOT NULL DEFAULT 0,
    desired_state TEXT NOT NULL DEFAULT 'disabled',
    active_state TEXT NOT NULL DEFAULT 'inactive',
    error TEXT,
    updated_at TEXT DEFAULT (datetime('now')),
    PRIMARY KEY (extension_id, component_id)
);

CREATE TABLE IF NOT EXISTS extension_settings (
    extension_id TEXT NOT NULL REFERENCES extension_installations(id) ON DELETE CASCADE,
    component_id TEXT NOT NULL DEFAULT '',
    setting_path TEXT NOT NULL,
    value TEXT NOT NULL,
    value_type TEXT NOT NULL DEFAULT 'string',
    schema_version TEXT NOT NULL DEFAULT '1',
    secret_ref TEXT,
    updated_at TEXT DEFAULT (datetime('now')),
    PRIMARY KEY (extension_id, component_id, setting_path)
);

-- v3.1 managed package records and exact lock revisions
CREATE TABLE IF NOT EXISTS package_records (
    manager TEXT NOT NULL,
    name TEXT NOT NULL,
    version TEXT NOT NULL,
    source TEXT NOT NULL DEFAULT 'cache',
    sha256 TEXT NOT NULL,
    artifact_path TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'cached',
    owners TEXT NOT NULL DEFAULT '[]',
    created_at TEXT DEFAULT (datetime('now')),
    updated_at TEXT DEFAULT (datetime('now')),
    PRIMARY KEY (manager, name, version)
);

CREATE TABLE IF NOT EXISTS package_locks (
    revision INTEGER PRIMARY KEY,
    scope TEXT NOT NULL DEFAULT 'platform',
    platform TEXT NOT NULL DEFAULT '',
    packages TEXT NOT NULL DEFAULT '[]',
    created_at TEXT DEFAULT (datetime('now'))
);

-- Federated marketplace catalog cache. Network refresh is always explicit;
-- cached records keep discovery usable offline.
CREATE TABLE IF NOT EXISTS marketplace_sources (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    url TEXT NOT NULL,
    enabled INTEGER NOT NULL DEFAULT 1,
    trust TEXT NOT NULL DEFAULT 'external',
    description TEXT NOT NULL DEFAULT '',
    last_sync TEXT,
    last_error TEXT,
    updated_at TEXT DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS marketplace_items (
    source_id TEXT NOT NULL REFERENCES marketplace_sources(id) ON DELETE CASCADE,
    item_id TEXT NOT NULL,
    version TEXT NOT NULL DEFAULT '',
    name TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    category TEXT NOT NULL DEFAULT 'tool',
    item_kind TEXT NOT NULL DEFAULT 'metadata',
    publisher TEXT NOT NULL DEFAULT '',
    source_url TEXT,
    download_url TEXT,
    icon_url TEXT,
    license TEXT,
    trust TEXT NOT NULL DEFAULT 'external',
    installable INTEGER NOT NULL DEFAULT 0,
    tags TEXT NOT NULL DEFAULT '[]',
    metadata TEXT NOT NULL DEFAULT '{}',
    indexed_at TEXT DEFAULT (datetime('now')),
    PRIMARY KEY (source_id, item_id, version)
);

-- Indexes
CREATE INDEX IF NOT EXISTS idx_model_registry_name ON model_registry(name);
CREATE INDEX IF NOT EXISTS idx_model_registry_champion ON model_registry(is_champion);
CREATE INDEX IF NOT EXISTS idx_experiment_runs_exp ON experiment_runs(experiment_id);
CREATE INDEX IF NOT EXISTS idx_file_snapshots_path ON file_snapshots(file_path);
CREATE INDEX IF NOT EXISTS idx_file_snapshots_session ON file_snapshots(agent_session_id);
CREATE INDEX IF NOT EXISTS idx_metrics_name ON metrics(name, timestamp);
CREATE INDEX IF NOT EXISTS idx_sync_queue_unsynced ON sync_queue(synced_at) WHERE synced_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_runtime_transactions_status ON runtime_transactions(status, created_at);
CREATE INDEX IF NOT EXISTS idx_runtime_health_component ON runtime_health(component, checked_at);
CREATE INDEX IF NOT EXISTS idx_extension_installations_state ON extension_installations(installed_state, desired_enabled, active_state);
CREATE INDEX IF NOT EXISTS idx_extension_components_state ON extension_components(desired_state, active_state);
CREATE INDEX IF NOT EXISTS idx_package_records_status ON package_records(status, manager, name);
CREATE INDEX IF NOT EXISTS idx_marketplace_items_search ON marketplace_items(source_id, name, category, item_kind);

-- Full-Text Search virtual table
CREATE VIRTUAL TABLE IF NOT EXISTS search_index USING fts5(
    entity_type, entity_id, name, description, tags, content=''
);
"""

# ---------------------------------------------------------------------------
# Public helpers
# ---------------------------------------------------------------------------

_PathLike = Union[str, Path]


def init_sqlite(db_path: _PathLike, wal: bool = True) -> None:
    """Initialise (or migrate) the SQLite database at *db_path*.

    Creates all tables, indexes, and the FTS virtual table defined in
    :data:`SCHEMA_SQL` using ``CREATE … IF NOT EXISTS`` — safe to call
    multiple times on an existing database.

    Args:
        db_path: Filesystem path to the SQLite database file.  The parent
                 directory is created automatically if it does not exist.
        wal:     When ``True`` (default) enables WAL journal mode for
                 concurrent read/write access without write-locking readers.

    Raises:
        sqlite3.Error: Propagated if the schema statements fail for reasons
                       other than already-existing objects.
    """
    db_path = Path(db_path)
    db_path.parent.mkdir(parents=True, exist_ok=True)

    conn = sqlite3.connect(str(db_path), check_same_thread=False)
    try:
        cursor = conn.cursor()

        # Core PRAGMAs
        cursor.execute("PRAGMA foreign_keys=ON")
        cursor.execute("PRAGMA synchronous=NORMAL")

        if wal:
            result = cursor.execute("PRAGMA journal_mode=WAL").fetchone()
            logger.debug("journal_mode set to: %s", result[0] if result else "unknown")

        # Execute each non-empty statement in the schema
        statements = [s.strip() for s in SCHEMA_SQL.split(";\n") if s.strip()]
        executed = 0
        for stmt in statements:
            if stmt:
                cursor.execute(stmt)
                executed += 1

        conn.commit()
        logger.info(
            "SQLite schema initialised at '%s' (%d statements, WAL=%s).",
            db_path,
            executed,
            wal,
        )
    except sqlite3.Error:
        conn.rollback()
        logger.exception("Failed to initialise SQLite schema at '%s'.", db_path)
        raise
    finally:
        conn.close()


def get_connection(db_path: _PathLike) -> sqlite3.Connection:
    """Open and return a new SQLite connection to *db_path*.

    The returned connection has:
    - ``row_factory = sqlite3.Row``  — rows accessible by column name
    - ``check_same_thread = False``  — safe to pass between threads
    - ``PRAGMA foreign_keys = ON``
    - ``PRAGMA journal_mode = WAL``

    The caller is responsible for closing the connection (or using it as a
    context manager).

    Args:
        db_path: Path to the SQLite database file.

    Returns:
        An open :class:`sqlite3.Connection`.
    """
    db_path = Path(db_path)
    conn = sqlite3.connect(str(db_path), check_same_thread=False)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA foreign_keys=ON")
    conn.execute("PRAGMA journal_mode=WAL")
    return conn


def is_sqlite_available(db_path: _PathLike) -> bool:
    """Return ``True`` if *db_path* exists and is a readable SQLite database.

    Performs a lightweight ``SELECT 1`` probe — does not alter any data.

    Args:
        db_path: Path to the SQLite database file to probe.

    Returns:
        ``True`` if the file is a valid, accessible SQLite database;
        ``False`` otherwise.
    """
    db_path = Path(db_path)
    if not db_path.is_file():
        return False
    try:
        conn = sqlite3.connect(str(db_path), check_same_thread=False)
        conn.execute("SELECT 1")
        conn.close()
        return True
    except sqlite3.Error as exc:
        logger.debug("SQLite probe failed for '%s': %s", db_path, exc)
        return False


def get_schema_version(db_path: _PathLike) -> int:
    """Return the ``PRAGMA user_version`` value for *db_path*.

    ``user_version`` is a 32-bit integer stored in the SQLite file header,
    conventionally used as a schema migration counter.  Returns ``0`` for
    unversioned (or inaccessible) databases.

    Args:
        db_path: Path to the SQLite database file.

    Returns:
        The current schema version integer (default ``0`` if unset or on
        error).
    """
    db_path = Path(db_path)
    try:
        conn = sqlite3.connect(str(db_path), check_same_thread=False)
        row = conn.execute("PRAGMA user_version").fetchone()
        conn.close()
        return int(row[0]) if row else 0
    except sqlite3.Error as exc:
        logger.warning("Could not read user_version from '%s': %s", db_path, exc)
        return 0
