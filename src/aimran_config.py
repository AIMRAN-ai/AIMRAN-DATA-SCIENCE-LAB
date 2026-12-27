"""Typed bootstrap and runtime configuration for Aimran Data Science Lab.

Loads platform configuration from ``aimran.toml`` (project root) and exposes a
typed dataclass tree.  Falls back gracefully to env-var defaults when the TOML
file is absent or the ``tomllib``/``tomli`` package is unavailable.

Typical usage::

    from src.aimran_config import get_config

    cfg = get_config()
    print(cfg.mode)             # "solo" | "offline_online" | "production"
    print(cfg.profile)          # legacy alias: "solo" | "dev" | "production"
    print(cfg.sqlite_path)      # pathlib.Path("./data/aimran.db")
    print(cfg.server.port)      # 8000

To force a reload (e.g. during tests)::

    from src.aimran_config import reload_config
    cfg = reload_config()
"""

from __future__ import annotations

import logging
import os
from dataclasses import dataclass, field
from pathlib import Path
from typing import Optional

from src.modes import (
    PlatformMode,
    legacy_profile_for_mode,
    normalize_mode,
)

logger = logging.getLogger(__name__)

# ---------------------------------------------------------------------------
# TOML import with graceful fallback
# ---------------------------------------------------------------------------

try:
    import tomllib  # Python 3.11+
    _TOML_AVAILABLE = True
except ImportError:
    try:
        import tomli as tomllib  # type: ignore[no-redef]
        _TOML_AVAILABLE = True
    except ImportError:
        tomllib = None  # type: ignore[assignment]
        _TOML_AVAILABLE = False


# ---------------------------------------------------------------------------
# Dataclasses — one per aimran.toml section
# ---------------------------------------------------------------------------


@dataclass
class PlatformConfig:
    """Top-level platform identity and operational profile."""

    name: str = "Aimran Data Science Lab"
    version: str = "0.4.0"
    profile: str = "solo"  # "solo" | "dev" | "production"
    mode: str | None = None  # "solo" | "offline_online" | "production"

    def __post_init__(self) -> None:
        """Normalise legacy profile and canonical mode at construction time."""
        self.mode = normalize_mode(self.mode or self.profile).value
        self.profile = legacy_profile_for_mode(self.mode)


@dataclass
class ServerConfig:
    """HTTP server settings (host, port, CORS, workers …)."""

    host: str = "127.0.0.1"
    port: int = 8000
    workers: int = 1
    reload: bool = True
    cors_origins: list[str] = field(
        default_factory=lambda: [
            "http://localhost:3000",
            "http://localhost:8501",
            "http://localhost:8888",
        ]
    )


@dataclass
class RedisConfig:
    """Redis connection settings."""

    enabled: bool = False
    url: str = "redis://localhost:6379/0"
    fallback: str = "memory"


@dataclass
class PostgresConfig:
    """PostgreSQL connection settings."""

    enabled: bool = False
    url: str = ""
    fallback: str = "sqlite"


@dataclass
class CloudSyncConfig:
    """Cloud object-storage sync settings."""

    enabled: bool = False
    provider: str = ""
    bucket: str = ""
    sync_interval_minutes: int = 15
    sync_on_model_promote: bool = True


@dataclass
class StorageConfig:
    """Aggregated storage configuration (SQLite, Redis, Postgres, cloud sync)."""

    primary: str = "sqlite"
    sqlite_path: str = "./data/aimran.db"
    sqlite_wal: bool = True
    redis: RedisConfig = field(default_factory=RedisConfig)
    postgres: PostgresConfig = field(default_factory=PostgresConfig)
    cloud_sync: CloudSyncConfig = field(default_factory=CloudSyncConfig)


@dataclass
class EngineSpec:
    """Runtime spec for a single compute engine (Python / Rust / R)."""

    port: int = 8100
    executable: str = "python"
    args: list[str] = field(default_factory=list)
    health_endpoint: str = "/health"
    startup_timeout: int = 30


@dataclass
class EnginesConfig:
    """Multi-language engine configuration."""

    auto_start: list[str] = field(default_factory=lambda: ["python"])
    python: Optional[EngineSpec] = field(default_factory=EngineSpec)
    rust: Optional[EngineSpec] = None
    r: Optional[EngineSpec] = None


@dataclass
class SecurityConfig:
    """Authentication and secrets configuration."""

    require_auth: bool = False
    jwt_secret: str = ""
    admin_password: str = ""


@dataclass
class AgentPermissionsConfig:
    """Fine-grained permission matrix for the AI coding agent."""

    file_read: str = "always"
    file_write: str = "snapshot"
    file_delete: str = "confirm"
    file_create: str = "snapshot"
    shell_read_only: str = "always"
    shell_write: str = "confirm"
    shell_dangerous: str = "deny"
    model_train: str = "confirm"
    model_delete: str = "deny"
    model_promote: str = "confirm"
    config_modify: str = "confirm"


@dataclass
class AIAgentConfig:
    """AI coding-agent (aimran-code) configuration."""

    enabled: bool = True
    default_provider: str = "ollama"
    default_model: str = "qwen2.5-coder:7b"
    mcp_server_port: int = 8900
    snapshot_before_edit: bool = True
    max_undo_depth: int = 50
    permissions: AgentPermissionsConfig = field(default_factory=AgentPermissionsConfig)


@dataclass
class ObservabilityConfig:
    """Logging and metrics observability configuration."""

    metrics_backend: str = "sqlite"
    log_format: str = "pretty"
    log_level: str = "INFO"


@dataclass
class ExtensionsConfig:
    """Administrator policy and desired extension state."""

    catalog_access: str = "bundled"
    install_policy: str = "admin"
    package_environment: str = "managed"
    auto_update: bool = False
    marketplace_url: str = ""
    enabled: list[str] = field(default_factory=lambda: ["aimran.core", "aimran.python-engine"])
    components: dict[str, bool] = field(default_factory=dict)


@dataclass
class RuntimeConfig:
    """Restart and recovery policy for desired runtime changes."""

    apply_on_start: bool = True
    restart_strategy: str = "supervised"
    rollback_on_failed_health: bool = True


@dataclass
class PackagesConfig:
    """Managed package cache and lockfile policy."""

    offline_only: bool = False
    cache_path: str = "./data/package-cache"
    lockfile: str = "./data/aimran-packages.lock"


@dataclass
class AimranConfig:
    """Root configuration object — the single source of truth for the platform.

    Build via :func:`load_config` rather than instantiating directly.
    """

    platform: PlatformConfig = field(default_factory=PlatformConfig)
    server: ServerConfig = field(default_factory=ServerConfig)
    storage: StorageConfig = field(default_factory=StorageConfig)
    engines: EnginesConfig = field(default_factory=EnginesConfig)
    security: SecurityConfig = field(default_factory=SecurityConfig)
    ai_agent: AIAgentConfig = field(default_factory=AIAgentConfig)
    observability: ObservabilityConfig = field(default_factory=ObservabilityConfig)
    extensions: ExtensionsConfig = field(default_factory=ExtensionsConfig)
    runtime: RuntimeConfig = field(default_factory=RuntimeConfig)
    packages: PackagesConfig = field(default_factory=PackagesConfig)

    # ------------------------------------------------------------------
    # Convenience properties
    # ------------------------------------------------------------------

    @property
    def profile(self) -> str:
        """Active operational profile (``solo``, ``dev``, or ``production``)."""
        return self.platform.profile

    @property
    def mode(self) -> str:
        """Canonical v3.1 platform mode."""
        return str(self.platform.mode)

    @property
    def is_solo(self) -> bool:
        """``True`` when running in the *solo* profile."""
        return self.mode == PlatformMode.SOLO.value

    @property
    def is_dev(self) -> bool:
        """``True`` when running in the *dev* profile."""
        return self.mode == PlatformMode.OFFLINE_ONLINE.value

    @property
    def is_production(self) -> bool:
        """``True`` when running in the *production* profile."""
        return self.mode == PlatformMode.PRODUCTION.value

    @property
    def sqlite_path(self) -> Path:
        """Resolved :class:`pathlib.Path` to the SQLite database file."""
        return Path(self.storage.sqlite_path)


# ---------------------------------------------------------------------------
# Internal helpers — TOML → dataclass conversion
# ---------------------------------------------------------------------------


def _parse_engine_spec(raw: dict) -> EngineSpec:
    """Convert a raw ``[engines.<name>]`` dict to an :class:`EngineSpec`."""
    return EngineSpec(
        port=int(raw.get("port", 8100)),
        executable=str(raw.get("executable", "python")),
        args=list(raw.get("args", [])),
        health_endpoint=str(raw.get("health_endpoint", "/health")),
        startup_timeout=int(raw.get("startup_timeout", 30)),
    )


def _parse_toml(data: dict) -> AimranConfig:
    """Parse the raw TOML ``dict`` into a fully-typed :class:`AimranConfig`."""

    # ── platform ──────────────────────────────────────────────────────────
    plat_raw = data.get("platform", {})
    platform = PlatformConfig(
        name=str(plat_raw.get("name", "Aimran Data Science Lab")),
        version=str(plat_raw.get("version", "0.4.0")),
        profile=str(plat_raw.get("profile", "solo")),
        mode=plat_raw.get("mode"),
    )

    # ── server ────────────────────────────────────────────────────────────
    srv_raw = data.get("server", {})
    server = ServerConfig(
        host=str(srv_raw.get("host", "127.0.0.1")),
        port=int(srv_raw.get("port", 8000)),
        workers=int(srv_raw.get("workers", 1)),
        reload=bool(srv_raw.get("reload", True)),
        cors_origins=list(srv_raw.get("cors_origins", [])),
    )

    # ── storage ───────────────────────────────────────────────────────────
    stor_raw = data.get("storage", {})

    redis_raw = stor_raw.get("redis", {})
    redis = RedisConfig(
        enabled=bool(redis_raw.get("enabled", False)),
        url=str(redis_raw.get("url", "redis://localhost:6379/0")),
        fallback=str(redis_raw.get("fallback", "memory")),
    )

    pg_raw = stor_raw.get("postgres", {})
    postgres = PostgresConfig(
        enabled=bool(pg_raw.get("enabled", False)),
        url=str(pg_raw.get("url", "")),
        fallback=str(pg_raw.get("fallback", "sqlite")),
    )

    cs_raw = stor_raw.get("cloud_sync", {})
    cloud_sync = CloudSyncConfig(
        enabled=bool(cs_raw.get("enabled", False)),
        provider=str(cs_raw.get("provider", "")),
        bucket=str(cs_raw.get("bucket", "")),
        sync_interval_minutes=int(cs_raw.get("sync_interval_minutes", 15)),
        sync_on_model_promote=bool(cs_raw.get("sync_on_model_promote", True)),
    )

    storage = StorageConfig(
        primary=str(stor_raw.get("primary", "sqlite")),
        sqlite_path=str(stor_raw.get("sqlite_path", "./data/aimran.db")),
        sqlite_wal=bool(stor_raw.get("sqlite_wal", True)),
        redis=redis,
        postgres=postgres,
        cloud_sync=cloud_sync,
    )

    # ── engines ───────────────────────────────────────────────────────────
    eng_raw = data.get("engines", {})
    engines = EnginesConfig(
        auto_start=list(eng_raw.get("auto_start", ["python"])),
        python=_parse_engine_spec(eng_raw["python"]) if "python" in eng_raw else EngineSpec(),
        rust=_parse_engine_spec(eng_raw["rust"]) if "rust" in eng_raw else None,
        r=_parse_engine_spec(eng_raw["r"]) if "r" in eng_raw else None,
    )

    # ── security ──────────────────────────────────────────────────────────
    sec_raw = data.get("security", {})
    security = SecurityConfig(
        require_auth=bool(sec_raw.get("require_auth", False)),
        jwt_secret=str(sec_raw.get("jwt_secret", "")),
        admin_password=str(sec_raw.get("admin_password", "")),
    )

    # ── ai_agent ──────────────────────────────────────────────────────────
    ai_raw = data.get("ai_agent", {})
    perm_raw = ai_raw.get("permissions", {})
    permissions = AgentPermissionsConfig(
        file_read=str(perm_raw.get("file_read", "always")),
        file_write=str(perm_raw.get("file_write", "snapshot")),
        file_delete=str(perm_raw.get("file_delete", "confirm")),
        file_create=str(perm_raw.get("file_create", "snapshot")),
        shell_read_only=str(perm_raw.get("shell_read_only", "always")),
        shell_write=str(perm_raw.get("shell_write", "confirm")),
        shell_dangerous=str(perm_raw.get("shell_dangerous", "deny")),
        model_train=str(perm_raw.get("model_train", "confirm")),
        model_delete=str(perm_raw.get("model_delete", "deny")),
        model_promote=str(perm_raw.get("model_promote", "confirm")),
        config_modify=str(perm_raw.get("config_modify", "confirm")),
    )
    ai_agent = AIAgentConfig(
        enabled=bool(ai_raw.get("enabled", True)),
        default_provider=str(ai_raw.get("default_provider", "ollama")),
        default_model=str(ai_raw.get("default_model", "qwen2.5-coder:7b")),
        mcp_server_port=int(ai_raw.get("mcp_server_port", 8900)),
        snapshot_before_edit=bool(ai_raw.get("snapshot_before_edit", True)),
        max_undo_depth=int(ai_raw.get("max_undo_depth", 50)),
        permissions=permissions,
    )

    # ── observability ─────────────────────────────────────────────────────
    obs_raw = data.get("observability", {})
    observability = ObservabilityConfig(
        metrics_backend=str(obs_raw.get("metrics_backend", "sqlite")),
        log_format=str(obs_raw.get("log_format", "pretty")),
        log_level=str(obs_raw.get("log_level", "INFO")),
    )

    # ── extensions ────────────────────────────────────────────────────────
    ext_raw = data.get("extensions", {})
    extensions = ExtensionsConfig(
        catalog_access=str(ext_raw.get("catalog_access", "bundled")),
        install_policy=str(ext_raw.get("install_policy", "admin")),
        package_environment=str(ext_raw.get("package_environment", "managed")),
        auto_update=bool(ext_raw.get("auto_update", False)),
        marketplace_url=str(ext_raw.get("marketplace_url", "")),
        enabled=list(ext_raw.get("enabled", ["aimran.core", "aimran.python-engine"])),
        components=dict(ext_raw.get("components", {})),
    )

    # ── runtime ───────────────────────────────────────────────────────────
    runtime_raw = data.get("runtime", {})
    runtime = RuntimeConfig(
        apply_on_start=bool(runtime_raw.get("apply_on_start", True)),
        restart_strategy=str(runtime_raw.get("restart_strategy", "supervised")),
        rollback_on_failed_health=bool(runtime_raw.get("rollback_on_failed_health", True)),
    )

    # ── packages ──────────────────────────────────────────────────────────
    pkg_raw = data.get("packages", {})
    packages = PackagesConfig(
        offline_only=bool(pkg_raw.get("offline_only", False)),
        cache_path=str(pkg_raw.get("cache_path", "./data/package-cache")),
        lockfile=str(pkg_raw.get("lockfile", "./data/aimran-packages.lock")),
    )

    return AimranConfig(
        platform=platform,
        server=server,
        storage=storage,
        engines=engines,
        security=security,
        ai_agent=ai_agent,
        observability=observability,
        extensions=extensions,
        runtime=runtime,
        packages=packages,
    )


def _build_env_fallback() -> AimranConfig:
    """Build a default :class:`AimranConfig` populated from environment variables.

    Uses the same env-key names as the legacy ``src/config.py`` where applicable.
    """
    profile = os.getenv("AIMRAN_MODE", os.getenv("AIMRAN_PROFILE", os.getenv("ENVIRONMENT", "solo")))
    # Normalise: map legacy ENVIRONMENT values → aimran profiles
    _env_map = {"development": "dev", "production": "production", "testing": "solo"}
    profile = _env_map.get(profile, profile)

    port = int(os.getenv("API_PORT", "8000"))
    redis_url = os.getenv("REDIS_URL", "redis://localhost:6379/0")
    pg_url = os.getenv("DATABASE_URL", "")
    sqlite_path = os.getenv("AIMRAN_SQLITE_PATH", "./data/aimran.db")

    cfg = AimranConfig()
    cfg.platform.mode = normalize_mode(profile).value
    cfg.platform.profile = legacy_profile_for_mode(cfg.platform.mode)
    cfg.server.port = port
    cfg.storage.sqlite_path = sqlite_path
    cfg.storage.redis.url = redis_url
    cfg.storage.postgres.url = pg_url

    return cfg


def _apply_env_overrides(cfg: AimranConfig) -> None:
    """Apply environment-variable overrides on top of an already-parsed config.

    Reads:
    - ``AIMRAN_PROFILE``         → ``platform.profile``
    - ``AIMRAN_SQLITE_PATH``     → ``storage.sqlite_path``
    - ``DATABASE_URL``           → ``storage.postgres.url``
    - ``REDIS_URL``              → ``storage.redis.url``
    """
    if (v := os.getenv("AIMRAN_MODE", os.getenv("AIMRAN_PROFILE"))):
        cfg.platform.mode = normalize_mode(v).value
        cfg.platform.profile = legacy_profile_for_mode(cfg.platform.mode)

    if (v := os.getenv("AIMRAN_SQLITE_PATH")):
        cfg.storage.sqlite_path = v

    if (v := os.getenv("DATABASE_URL")):
        cfg.storage.postgres.url = v

    if (v := os.getenv("REDIS_URL")):
        cfg.storage.redis.url = v


def _apply_profile_adjustments(cfg: AimranConfig) -> None:
    """Auto-adjust settings that depend on the active profile.

    - ``dev``        → enable Redis when its URL is set
    - ``production`` → enable Postgres when URL is set; ``require_auth=True``;
                       ``reload=False``
    """
    mode = cfg.mode

    if mode == PlatformMode.OFFLINE_ONLINE.value:
        if cfg.storage.redis.url:
            cfg.storage.redis.enabled = True

    elif mode == PlatformMode.PRODUCTION.value:
        if cfg.storage.postgres.url:
            cfg.storage.postgres.enabled = True
        cfg.security.require_auth = True
        cfg.server.reload = False


def _apply_persisted_runtime_mode(cfg: AimranConfig) -> None:
    """Use the durable administrator choice when no explicit env override exists."""
    if os.getenv("AIMRAN_MODE") or os.getenv("AIMRAN_PROFILE"):
        return
    try:
        from src.config_store import read_persisted_mode

        persisted = read_persisted_mode(cfg.storage.sqlite_path)
        if persisted:
            cfg.platform.mode = normalize_mode(persisted).value
            cfg.platform.profile = legacy_profile_for_mode(cfg.platform.mode)
    except Exception:
        # Configuration loading must remain usable if an old/corrupt database
        # predates the v3.1 control-plane tables.
        logger.debug("Could not load persisted runtime mode", exc_info=True)


# ---------------------------------------------------------------------------
# Public API
# ---------------------------------------------------------------------------


def load_config(toml_path: Optional[Path] = None) -> AimranConfig:
    """Load and return the platform :class:`AimranConfig`.

    Resolution order:

    1. If *toml_path* is given, use it directly.
    2. Otherwise search for ``aimran.toml`` two levels above ``src/`` (i.e.
       at the project root).
    3. If the file cannot be found, or if TOML parsing is unavailable, build
       a config from environment variables (see :func:`_build_env_fallback`).

    After loading from TOML, environment-variable overrides are applied (see
    :func:`_apply_env_overrides`), then profile-dependent adjustments (see
    :func:`_apply_profile_adjustments`).

    Args:
        toml_path: Optional explicit path to ``aimran.toml``.

    Returns:
        A fully-populated :class:`AimranConfig` instance.
    """
    # Locate aimran.toml
    if toml_path is None:
        # __file__ is src/aimran_config.py → src/ → project root
        _here = Path(__file__).parent
        toml_path = _here.parent / "aimran.toml"

    if not _TOML_AVAILABLE:
        logger.warning(
            "Neither 'tomllib' nor 'tomli' is available — "
            "falling back to environment-variable defaults."
        )
        cfg = _build_env_fallback()
        _apply_persisted_runtime_mode(cfg)
        _apply_profile_adjustments(cfg)
        return cfg

    if not toml_path.is_file():
        logger.warning(
            "aimran.toml not found at '%s' — "
            "falling back to environment-variable defaults.",
            toml_path,
        )
        cfg = _build_env_fallback()
        _apply_persisted_runtime_mode(cfg)
        _apply_profile_adjustments(cfg)
        return cfg

    try:
        with open(toml_path, "rb") as fh:
            raw = tomllib.load(fh)
        cfg = _parse_toml(raw)
        logger.info("Loaded aimran.toml from '%s' (profile=%s)", toml_path, cfg.profile)
    except Exception as exc:  # pragma: no cover
        logger.error(
            "Failed to parse '%s': %s — falling back to env defaults.", toml_path, exc
        )
        cfg = _build_env_fallback()

    _apply_env_overrides(cfg)
    _apply_persisted_runtime_mode(cfg)
    _apply_profile_adjustments(cfg)
    return cfg


# ---------------------------------------------------------------------------
# Module-level singleton
# ---------------------------------------------------------------------------

_config: Optional[AimranConfig] = None


def get_config() -> AimranConfig:
    """Return the cached global :class:`AimranConfig`, loading it on first call.

    Subsequent calls return the same object without re-reading the file.
    Use :func:`reload_config` to force a fresh load.
    """
    global _config
    if _config is None:
        _config = load_config()
    return _config


def reload_config() -> AimranConfig:
    """Clear the cached config and reload from disk.

    Useful during testing or after ``aimran.toml`` is modified at runtime.

    Returns:
        The freshly-loaded :class:`AimranConfig` instance.
    """
    global _config
    _config = None
    _config = load_config()
    logger.info("Configuration reloaded (profile=%s).", _config.profile)
    return _config
