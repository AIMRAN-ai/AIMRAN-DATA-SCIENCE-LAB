# Aimran Data Science Lab — Enhanced System Design & Architecture v3.1

> **Document Version:** 3.1.0
> **Status:** Architectural Blueprint — Three Modes, Managed Extensions, Offline-First, and AI-Integrated IDE
> **Date:** 2026-11-02
> **Supersedes:** v3.0.0 and system_architecture_design.md v2.0

> **Implementation companion:** `docs/implementation_plan_v3.1.md` defines the
> install/enable/disable/uninstall lifecycle, nested optional packages, administrator
> settings, one-click mode activation, restart transactions, rollback, API contracts,
> and verification gates.

---

## Table of Contents

1. [Design Philosophy & Governing Principles](#1-design-philosophy--governing-principles)
2. [Three Architectural Pillars](#2-three-architectural-pillars)
3. [Enhanced High-Level Architecture](#3-enhanced-high-level-architecture)
4. [Pillar A — Solo-Developer Ergonomics Architecture](#4-pillar-a--solo-developer-ergonomics-architecture)
5. [Pillar B — Offline-First with Online Sync Architecture](#5-pillar-b--offline-first-with-online-sync-architecture)
6. [Pillar C — AI IDE Agent (aimran-code) Architecture](#6-pillar-c--ai-ide-agent-aimran-code-architecture)
7. [Unified Storage & Sync Layer](#7-unified-storage--sync-layer)
8. [Enhanced Security for Solo + Offline + AI](#8-enhanced-security-for-solo--offline--ai)
9. [Deployment Profiles / Selectable Runtime Modes](#9-deployment-profiles--selectable-runtime-modes)
10. [Migration Path from v2.0 Architecture](#10-migration-path-from-v20-architecture)
11. [Verification Gates (Enhanced)](#11-verification-gates-enhanced)
12. [Appendix — Technology Decisions & Alternatives Considered](#12-appendix--technology-decisions)

---

## 1. Design Philosophy & Governing Principles

### Why this redesign?

The v2.0 architecture assumed an enterprise team with dedicated infrastructure engineers,
always-available Redis/PostgreSQL clusters, and CI/CD pipelines as the deployment norm. The
reality is different: **the Aimran Data Science Lab is built and maintained by a solo
developer.** Every architectural decision must respect three constraints that v2.0 ignored:

1. **Cognitive load budget** — A single person cannot simultaneously operate a 9-service
   Docker Compose stack, maintain four language runtimes, write ML experiments, and keep
   infrastructure healthy. The architecture must _reduce_ operational decisions, not add them.
2. **Network independence** — A data scientist on a train, in a lab with restricted internet,
   or on a plane needs the full experiment → train → evaluate → explain loop to work without
   any network call succeeding.
3. **AI augmentation as a force multiplier** — A solo developer with an embedded AI coding
   agent that understands the entire codebase acts like a 10-person team. The architecture
   must provide the _seams_ and _contracts_ that an AI agent can safely operate within.

### Thirteen Enhanced Engineering Principles

| # | Principle | v2.0 Status | v3.0 Change |
|---|---|---|---|
| **P1** | **Zero-external-dependency boot** | Required Redis + PostgreSQL | SQLite + in-memory — full platform boots with `python cli.py lab` alone |
| **P2** | **Progressive infrastructure** | All-or-nothing Docker stack | Layers: Solo (zero Docker) → Offline-First + Online (optional services) → Production-Ready (full stack) |
| **P3** | **Offline by default, online by choice** | Many paths assumed network | Every feature works offline; sync is an opt-in overlay |
| **P4** | **Single-command everything** | Partial (cli.py existed) | `python cli.py lab` boots API + engines + dashboard in one process tree |
| **P5** | **AI-agent-safe codebase** | No agent contracts | Structured manifests, schema contracts, and undo journals that AI agents can read/write safely |
| **P6** | **Build gate honesty** | Fixed in Foundation spec | Retained — no piped exit codes |
| **P7** | **Snapshot before every mutation** | No file snapshots | Pre-edit snapshot with rollback (file-level + DB-level) |
| **P8** | **One schema, graduated backends** | Split Redis/PostgreSQL/JSON | Unified Repository pattern with pluggable SQLite → PostgreSQL backend |
| **P9** | **Self-documenting system** | Partial (stale docs) | Auto-generated AGENTS.md, live OpenAPI spec, runtime introspection endpoints |
| **P10** | **Reversible by default** | Destructive ops had no guard | Every write (file, model, config) creates a revertible journal entry |
| **P11** | **Modes are non-destructive presets** | Profiles implied separate deployments | Mode changes select capabilities and policy without deleting installed features or data |
| **P12** | **Extensions own optional capability** | Plugins were directory-level toggles | Extensions declare components, packages, runtimes, permissions, settings, and health contracts |
| **P13** | **Desired state survives restart** | Enablement was mostly process-local | One-click Apply persists a versioned plan, restarts once, verifies health, and rolls back safely |

---

## 2. Three Architectural Pillars

The v3.1 architecture is organized around three orthogonal pillars that layer cleanly
on top of the existing v2.0 component architecture:

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                    AIMRAN DATA SCIENCE LAB v3.1                              │
│                                                                             │
│  ┌───────────────┐  ┌────────────────────┐  ┌───────────────────────────┐  │
│  │  PILLAR A     │  │  PILLAR B          │  │  PILLAR C               │  │
│  │               │  │                    │  │                         │  │
│  │  Solo-Dev     │  │  Offline-First     │  │  AI IDE Agent           │  │
│  │  Ergonomics   │  │  + Online Sync     │  │  (aimran-code)          │  │
│  │               │  │                    │  │                         │  │
│  │ • One-command  │  │ • SQLite local DB  │  │ • LSP integration      │  │
│  │   boot        │  │ • CRDT sync        │  │ • MCP tool server      │  │
│  │ • Progressive  │  │ • Conflict-free    │  │ • Build/Plan modes     │  │
│  │   infra       │  │   merge            │  │ • File snapshots       │  │
│  │ • Plugin arch  │  │ • Cloud artifact   │  │ • Codebase-aware       │  │
│  │ • Hot-reload   │  │   push/pull        │  │ • 75+ LLM providers   │  │
│  └───────┬───────┘  └────────┬───────────┘  └───────────┬─────────────┘  │
│          │                   │                           │                │
│          └───────────────────┼───────────────────────────┘                │
│                              │                                            │
│                    ┌─────────▼─────────┐                                  │
│                    │  EXISTING v2.0    │                                  │
│                    │  Core Platform    │                                  │
│                    │  (FastAPI, MLOps, │                                  │
│                    │   Engines, RBAC)  │                                  │
│                    └──────────────────┘                                   │
└─────────────────────────────────────────────────────────────────────────────┘
```

> **Important:** The three pillars are **additive, not rewriting.** Every existing module in
> `src/`, every engine in the fleet, every API endpoint from v2.0 remains. The pillars wrap
> them in new capabilities.

---

## 3. Enhanced High-Level Architecture

```mermaid
graph TB
    subgraph HUMAN_LAYER ["Human Interfaces"]
        MAUI["Desktop Client (.NET 10 MAUI Blazor)"]
        WEB["Web Client (Blazor Server)"]
        STREAMLIT["Analytical Workbench (Streamlit :8501)"]
        CLI["Rich Terminal CLI (python cli.py lab)"]
        NOTEBOOK["Jupyter / VS Code Notebooks"]
    end

    subgraph AI_LAYER ["AI Agent Layer (Pillar C)"]
        AIMRAN_CODE["aimran-code Agent (OpenCode-style TUI + LSP)"]
        MCP_SERVER["MCP Tool Server (Platform-Aware Tools)"]
        SNAPSHOT["Snapshot & Undo Journal (SQLite WAL)"]
        LSP_BRIDGE["LSP Intelligence Bridge (Diagnostics, Refs, Defs)"]
    end

    subgraph CORE_PLATFORM ["Core Platform (Enhanced v2.0)"]
        API["FastAPI Gateway (:8000) Auth, Router, Middleware"]
        INFERENCE["Inference Pool (Dedicated Workers)"]
        COMPUTE["Compute Job Pool (Heavy Tasks)"]
    end

    subgraph OFFLINE_STORAGE ["Unified Storage Layer (Pillar B)"]
        SQLITE_LOCAL[("SQLite (Local Primary) WAL Mode")]
        PARQUET_LAKE[("Parquet Feature Lake (Local Filesystem)")]
        ARTIFACT_STORE[("Artifact Store (Models, Configs, Snapshots)")]

        subgraph ONLINE_OPT ["Online Sync (Optional)"]
            REDIS_OPT[("Redis (When Available)")]
            POSTGRES_OPT[("PostgreSQL (When Available)")]
            CLOUD_SYNC["Cloud Sync Engine (S3 / GCS / Azure Blob)"]
        end
    end

    CLI --> API
    AIMRAN_CODE -->|Reads/Writes Code| SNAPSHOT
    AIMRAN_CODE -->|Tool Calls| MCP_SERVER
    MCP_SERVER --> API
    API --> INFERENCE
    API --> COMPUTE
    API --> SQLITE_LOCAL
    API --> PARQUET_LAKE
    API --> ARTIFACT_STORE
    SQLITE_LOCAL -.->|Sync When Online| POSTGRES_OPT
    ARTIFACT_STORE -.->|Push/Pull| CLOUD_SYNC
```

---

## 4. Pillar A — Solo-Developer Ergonomics Architecture

### 4.1 Problem Statement

The v2.0 architecture requires a solo developer to:
- Start 9 Docker containers (`docker-compose up`)
- Ensure PostgreSQL is healthy and migrated
- Ensure Redis is running for Celery, rate limiting, and caching
- Maintain four separate language toolchains (Python, .NET, Rust, R)
- Manually coordinate configuration across `.env`, `docker-compose.yml`, and `engines.json`

### 4.2 Solution: Progressive Infrastructure Profiles

```mermaid
graph LR
    subgraph SOLO ["Profile 1: SOLO (Zero Infrastructure)"]
        S1["python cli.py lab"]
        S2["SQLite (WAL mode)"]
        S3["In-Memory Cache"]
    end

    subgraph ONLINE ["Profile 2: OFFLINE-FIRST + ONLINE (Optional Services)"]
        D1["+ Redis Container"]
        D2["+ Jupyter Container"]
    end

    subgraph PROD ["Profile 3: PRODUCTION (Full Stack)"]
        P1["+ PostgreSQL"]
        P2["+ Celery Workers"]
        P3["+ Nginx TLS"]
        P4["+ Prometheus + Grafana"]
    end

    SOLO -->|"Add Redis when cache perf matters"| ONLINE
    ONLINE -->|"Add Postgres when multi-user / HA needed"| PROD
```

### 4.3 One-Command Boot

```
$ python cli.py lab

  🔬 Aimran Data Science Lab v0.4.0
  ─────────────────────────────────────────────
  Profile:   solo
  Storage:   SQLite (WAL) → ./data/aimran.db
  Auth:      disabled (solo mode)
  ─────────────────────────────────────────────

  ✓ SQLite ready
  ✓ Repositories ready  (2 models, 1 experiment)
  ✓ FastAPI gateway starting on :8000

  → API:       http://127.0.0.1:8000
  → Docs:      http://127.0.0.1:8000/docs
  → Dashboard: python cli.py dashboard

  Press Ctrl+C to stop all services.
```

### 4.4 Mode and Profile Configuration (`aimran.toml`)

The configuration control plane is the single effective source of truth. `aimran.toml`
provides bootstrap/export values, while typed administrator changes, desired extension
state, revisions, and transactions are persisted through the same validated service.
See the `aimran.toml` file at the project root for the bootstrap contract.

### 4.5 Plugin Architecture

```
plugins/
├── core/                     # Always loaded
│   ├── automl.plugin.toml
│   └── drift.plugin.toml
├── optional/                 # Loaded on demand
│   ├── r_engine.plugin.toml
│   └── cloud_sync.plugin.toml
└── custom/                   # User-created plugins
```

Enable/disable with:
```
python cli.py plugin list
python cli.py plugin enable r-analytics-engine
python cli.py plugin disable r-analytics-engine
```

The v3.1 extension system treats the directory loader above as only one installation
source. An extension may also be an offline archive or a package from an approved
catalog. Its manifest declares compatibility, optional components, package groups,
runtime requirements, permissions, settings schema, health checks, and whether a
restart is required.

### 4.6 Three selectable platform modes

The platform exposes three administrator-selectable runtime modes. They are presets
over the same installed platform, not destructive deployment variants:

| ID | Display name | Default infrastructure | Network behavior |
|---|---|---|---|
| `solo` | **Solo Local** | SQLite WAL, local artifacts, memory cache/queue, Python engine, local metrics | Never required; online extensions remain opt-in |
| `offline_online` | **Offline-First + Online** | Solo plus sync queue and optional Redis/PostgreSQL/cloud/provider extensions | Optional; local writes queue and reconcile when online |
| `production` | **Production-Ready** | Auth/RBAC, PostgreSQL, Redis/Celery, TLS, audit, observability, supervised engines | Explicitly validated according to production policy |

Existing `dev` configuration values map to `offline_online`; existing `production`
values remain valid. All installed engines, providers, packages, settings, and data
remain available when a mode is changed. The selected mode only changes the effective
activation plan, backend preference, fallback policy, and security requirements.

### 4.7 Extension, component, and package control plane

```mermaid
graph LR
    ADMIN["Admin Settings"] --> MODE["Mode Preset"]
    ADMIN --> DESIRED["Desired Extension State"]
    MODE --> PLAN["Effective Runtime Plan"]
    DESIRED --> PLAN
    PLAN --> RESOLVE["Dependency / Package Resolver"]
    RESOLVE --> LOCK["Package Lock + Offline Cache"]
    PLAN --> PREFLIGHT["Preflight + Permissions + Health Plan"]
    PREFLIGHT --> TX["Apply Transaction"]
    TX --> SUPERVISOR["Supervisor Restart / Hot Reload"]
    SUPERVISOR --> ACTIVE["Active Engines, Routes, Providers, UI"]
    ACTIVE --> HEALTH["Healthy / Degraded / Error"]
    HEALTH -.->|failure| ROLLBACK["Last-Known-Good Rollback"]
    ROLLBACK --> TX
```

The lifecycle is explicit:

```text
catalog → installed → enabled (desired) → pending restart → active → healthy
                                      ↘ degraded / error → repair or rollback
```

An extension can contain independently selectable components such as an R runtime,
R package group, S3 provider, GPU package group, notebook server, or remote LLM
adapter. Installing an extension does not implicitly activate untrusted code. Enable
persists desired state, installs/validates missing dependencies, schedules one restart
when needed, and verifies the result. Disable retains code, settings, package cache,
and user data. Uninstall removes only unique code/dependencies and preserves data by
default; purge is a separate administrator action.

Online capabilities are therefore available through the same extension options as
local capabilities: Redis, PostgreSQL, Celery, S3/GCS/Azure sync, remote LLMs,
Jupyter, Prometheus/Grafana, connectors, and additional engines are independently
installable and enableable.

### 4.8 Administrator settings and one-click apply

The Settings hub provides typed pages for Operating Mode, Extensions, Components &
Packages, Engines, AI Providers, Storage & Sync, Security, Observability, Workspace,
and Transactions & Recovery. The Engines page includes every core or contributed
engine (Python, Rust, R, C#/.NET bridge, Jupyter, and model servers) with port,
executable, arguments, auto-start, health endpoint, timeout, supervision, and
required/optional settings.

The one-click workflow is:

```text
choose mode or extension
  → compare effective changes
  → resolve packages/runtimes and show permissions/network use
  → snapshot config, package lock, and extension state
  → persist desired revision
  → apply and restart once if required
  → start core, extensions, engines, routes, and providers
  → health-check and commit, or restore last-known-good
```

Pending changes, restart state, transaction logs, and health diagnostics are durable
and visible after a failed or interrupted restart. No administrator must repeatedly
edit `aimran.toml` or remove features to move between modes.

### 4.9 AI-agent modes remain separate

The AI agent retains **Build, Plan, Explore, and Lab** modes. These are interaction
and permission modes inside the selected platform runtime mode. They inherit extension
capabilities and administrator policy; Build cannot install an extension without the
configured approval, and Lab cannot promote a model without the configured RBAC rule.

---

## 5. Pillar B — Offline-First with Online Sync Architecture

### 5.1 Core Principle: Local Is Canon

Every operation MUST complete successfully with zero network connectivity.
Online services are acceleration layers, never dependencies.

> "If it doesn't work on an airplane, it doesn't work."

### 5.2 Graduated Storage Architecture (Repository Pattern)

```mermaid
graph TB
    subgraph APP_LAYER ["Application Layer"]
        API_CODE["API Endpoints (FastAPI Handlers)"]
        AUTOML_CODE["AutoML Engine"]
    end

    subgraph REPO_LAYER ["Repository Interface Layer"]
        MODEL_REPO["ModelRepository"]
        EXPERIMENT_REPO["ExperimentRepository"]
        USER_REPO["UserRepository"]
        CACHE_REPO["CacheRepository"]
    end

    subgraph BACKEND_LAYER ["Pluggable Backend Layer"]
        subgraph ALWAYS ["Always Available (Offline)"]
            SQLITE[("SQLite + WAL")]
            MEMORY[("In-Memory Dict (Cache Fallback)")]
        end

        subgraph OPTIONAL ["Online Services (When Available)"]
            REDIS_BE[("Redis")]
            POSTGRES_BE[("PostgreSQL")]
        end
    end

    APP_LAYER --> REPO_LAYER
    MODEL_REPO --> SQLITE
    MODEL_REPO -.->|"mode = production"| POSTGRES_BE
    EXPERIMENT_REPO --> SQLITE
    USER_REPO --> SQLITE
    CACHE_REPO --> MEMORY
    CACHE_REPO -.->|"mode = offline_online or production"| REDIS_BE
```

### 5.3 SQLite Schema

The unified `data/aimran.db` contains:
- `model_registry` — replaces the Postgres-backed registry for solo/offline-online
- `experiments` + `experiment_runs` — replaces JSON files
- `automl_jobs` — replaces Redis TTL keys
- `users` — replaces in-memory dict
- `audit_log` — comprehensive action log
- `file_snapshots` — AI agent undo journal (Pillar C)
- `metrics` — local time-series (replaces Prometheus for solo)
- `sync_queue` — offline→online reconciliation queue
- `search_index` — FTS5 full-text search

Schema is created by `src/db/sqlite_schema.py:init_sqlite()` — zero migration needed for fresh install.

### 5.4 Offline Capability Matrix

| Feature | Offline | Notes |
|---|---|---|
| Data loading (CSV/Parquet/Excel) | ✅ Full | Local filesystem |
| Data profiling & quality | ✅ Full | Pure Python computation |
| Model training (all estimators) | ✅ Full | scikit-learn, XGBoost, LightGBM |
| AutoML (Optuna search) | ✅ Full | In-process Optuna, SQLite study storage |
| Model evaluation & metrics | ✅ Full | Pure computation |
| Explainability (SHAP/PDP) | ✅ Full | Pure computation |
| Drift detection | ✅ Full | Pure computation |
| Model registry & versioning | ✅ Full | SQLite backend |
| Experiment tracking | ✅ Full | SQLite backend |
| Prediction serving (API) | ✅ Full | Local FastAPI server |
| CLI commands (all 27+) | ✅ Full | Local execution |
| Streamlit dashboard | ✅ Full | Runs locally |
| AI coding agent | ✅ Partial | Works with Ollama; cloud LLMs need connectivity |
| Cloud artifact sync | Queued | Queues operations; executes when online |

---

## 6. Pillar C — AI IDE Agent (`aimran-code`) Architecture

### 6.1 Vision

`aimran-code` is an embedded AI coding agent inspired by OpenCode.ai that understands not
just the codebase but the entire Aimran platform semantics: models, experiments, pipelines,
engine health, data quality, and deployment state.

### 6.2 Four AI-Agent Operating Modes

These modes are intentionally separate from the three platform runtime modes in
§4.6. The platform mode selects infrastructure and extensions; the AI-agent mode
selects how `aimran-code` may reason and act within that infrastructure.

| Mode | Access Level | Use Case |
|---|---|---|
| **Build** | Read + Write (files, DB, shell) | Implement features, fix bugs, refactor code |
| **Plan** | Read-Only | Architecture analysis, code review, refactoring strategy |
| **Explore** | Read-Only + Search | Codebase navigation, dependency mapping |
| **Lab** *(NEW)* | Platform API Access | Train models, run AutoML, check drift, promote champions |

### 6.3 MCP Tool Server

The MCP server exposes Aimran-specific tools to the AI agent. Tool categories:
- **Codebase tools**: file_read, file_write (with auto-snapshot), file_search, shell_exec
- **LSP tools**: diagnostics, definitions, references, hover, rename
- **Platform/MLOps tools**: model_list, model_train, model_promote, experiment_list, automl_run, drift_detect
- **Snapshot tools**: snapshot_list, snapshot_restore, session_rollback

### 6.4 File Snapshot & Undo

Every AI agent file edit creates a pre-edit snapshot in `file_snapshots` (SQLite).
Content is zlib-compressed. SHA-256 hash prevents redundant snapshots.

```
python cli.py             # (future: aimran code undo)
                          # Restores last snapshot
                          # aimran code undo --session <id>  — full session rollback
```

### 6.5 Offline-First AI Provider Chain

```
1. Ollama (Local)    ← default — works offline, zero API cost
   Models: qwen2.5-coder:7b, codellama:13b, deepseek-coder-v2

2. Cloud Provider    ← used when connectivity + user opted in
   Providers: Anthropic Claude, Google Gemini, OpenAI GPT-4o

3. Graceful Degradation ← read-only Explore mode when no provider available
```

### 6.6 Permission Boundary System

| Zone | Operations | Behaviour |
|---|---|---|
| **Green** | File reads, codebase search, LSP queries, read-only shell | Always allowed |
| **Yellow** | File edits, file creates, run pytest/lint | Auto-snapshot, then proceed |
| **Orange** | Install packages, modify aimran.toml, train models, promote champion | Requires explicit user confirmation |
| **Red** | Delete model artifacts, drop DB tables, modify git history | Always denied |

---

## 7. Unified Storage & Sync Layer

### 7.1 Storage Decision Matrix

| Data Type | Solo Local | Offline-First + Online | Production-Ready |
|---|---|---|---|
| Model metadata | SQLite | SQLite with optional online sync | PostgreSQL with local recovery store |
| Model artifacts (.joblib) | Local filesystem | Local plus optional cloud push | Local plus governed S3/GCS/Azure push |
| Experiment tracking | SQLite | SQLite with optional online backend | PostgreSQL |
| User accounts | SQLite (single admin) | SQLite or optional PostgreSQL | PostgreSQL + SSO/RBAC policy |
| Rate limiter state | In-memory | Redis extension or memory fallback | Redis (clustered/managed) |
| Task queue | AsyncIO local queue | Redis/Celery extension or local fallback | Redis + Celery (multi-worker) |
| Cache | LRU dict (bounded) | Redis extension or memory fallback | Redis (clustered) |
| Metrics time-series | SQLite | SQLite plus optional exporter | Prometheus + Grafana |
| Audit log | SQLite | SQLite with optional sync | PostgreSQL + cloud archival |
| File snapshots | SQLite (zlib compressed) | SQLite plus optional backup | SQLite local plus governed cloud backup |

### 7.2 Backend Auto-Selection

The `src/repositories/factory.py:create_repositories()` function reads the effective
platform mode and extension plan, then wires up the correct backends automatically.
Legacy `AimranConfig.profile` values are normalized before selection. No manual
configuration is required after the administrator applies a mode.

---

## 8. Enhanced Security for Solo + Offline + AI

### 8.1 Security Posture by Platform Mode

| Security Feature | Solo Local | Offline-First + Online | Production-Ready |
|---|---|---|---|
| Authentication | Trusted local or optional admin login | API key/admin login configurable | API key + JWT + RBAC required |
| Rate limiting | Disabled or bounded local | In-memory or Redis extension | Redis sliding window |
| CORS | `localhost:*` | Configurable | Strict allowlist |
| TLS | HTTP (local only) | Optional TLS | Nginx/proxy TLS termination |
| Audit logging | SQLite (local) | SQLite (local) | PostgreSQL + cloud archival |
| Extension trust | Local/trusted package policy | Signed or approved packages | Signed allowlist only |
| AI agent permissions | Snapshot + confirm | Snapshot + confirm | Strict deny-by-default |
| Model artifact integrity | SHA-256 on save | SHA-256 on save | SHA-256 + signed checksums |

---

## 9. Deployment Profiles / Selectable Runtime Modes

### 9.1 Solo Local — Zero-Infrastructure Data Science

```
$ python cli.py lab

Single Python process:
  FastAPI (:8000) + SQLite (aimran.db) + local filesystem

Dependencies: Python 3.12 only. No Docker. No Redis. No PostgreSQL.
Startup time: < 3 seconds. Memory: ~200MB baseline.
```

### 9.2 Offline-First + Online Mode

```
$ python cli.py lab --mode offline_online

Solo + selected extensions such as Redis, cloud sync, notebooks, remote providers,
and Ollama (local AI). The local loop remains functional when the network is absent.
```

The legacy command `python cli.py lab --profile dev` remains an alias for this mode.

### 9.3 Production-Ready Mode

```
$ python cli.py lab --mode production
# or: docker-compose --profile production up

Full stack: Nginx → API → Celery workers
PostgreSQL, Redis, Prometheus + Grafana, Jupyter Lab,
Python/Rust/R engines, cloud sync
```

All three modes use the same administrator workflow: select the mode, review the
dependency/extension plan, click Apply & Restart, and verify the health summary.

---

## 10. Migration Path from v2.0 Architecture

### 10.1 What Changes (and What Doesn't)

| Component | v2.0 | v3.1 | Migration Effort |
|---|---|---|---|
| `src/api/` (FastAPI endpoints) | Unchanged | Unchanged | Zero |
| `src/models/` (ML model layer) | Unchanged | Unchanged | Zero |
| `src/automl/` (AutoML engine) | Unchanged | Unchanged | Zero |
| `src/explainability/` | Unchanged | Unchanged | Zero |
| `src/monitoring/` | Unchanged | Unchanged | Zero |
| `src/security/auth.py` | Unchanged | + Mode-aware policy and extension permissions | Low |
| `src/storage/` (Redis/Postgres) | Hard dependency | Wrapped in Repository pattern | Additive |
| `src/config.py` | `.env` based | `aimran.toml` (with `.env` fallback) | Backward compatible |
| **New:** `src/repositories/` | N/A | Repository pattern + backend selection | New code |
| **New:** `src/db/` | N/A | SQLite schema + connection helpers | New code |
| **New:** `src/aimran_config.py` | N/A | TOML-based config loader | New code |
| **New:** `src/agent/` | N/A | aimran-code AI agent core | Existing/iterative |
| **New:** `src/sync/` | N/A | Offline→Online sync engine | Existing/iterative |
| **New:** `src/modes/` | N/A | Three mode presets, resolver, preflight, rollback | v3.1 |
| **New:** `src/extensions/` | N/A | Catalog, manifest v2, lifecycle, trust and state | v3.1 |
| **New:** `src/packages/` | N/A | Managed package/runtime resolver and lockfile | v3.1 |
| **New:** `src/runtime/` | N/A | Effective plan and restart transactions | v3.1 |
| `cli.py` | 27 commands | + `lab`, `config`, `sync`, `plugin`, `mode`, extension/package control | Additive |

### 10.2 Implementation Sequence

**Phase 1 (Foundation — substantially present):**
- `aimran.toml` config system + `src/aimran_config.py`
- Repository pattern: `src/repositories/` (all backends + repos + factory)
- SQLite unified schema: `src/db/`
- CLI: `lab`, `config`, `sync`, `plugin` commands

**Phase 2 — Canonical Modes and Configuration Control Plane:**
- `PlatformMode`: `solo`, `offline_online`, `production`
- legacy profile mapping and typed settings schemas
- atomic config writer, desired revisions, snapshots and mode preflight
- one-click Apply & Restart with last-known-good rollback

**Phase 3 — Extension and Package Control Plane:**
- manifest v2, catalog sources, signatures and permissions
- install/enable/disable/update/uninstall lifecycle
- nested optional components and managed package/runtime environments
- lockfile, offline cache, shared dependency reference counting

**Phase 4 — Offline Sync and First-Party Bundles:**
- `src/sync/` — sync engine + conflict detection
- Cloud artifact push/pull (S3/GCS/Azure)
- `sync push` / `sync pull` full implementation
- Redis, PostgreSQL, R, Rust, notebook, observability, AI-provider and GPU bundles

**Phase 5 — Admin UI/API and AI Agent Integration:**
- `src/agent/` — aimran-code core
- MCP Tool Server (`:8900`)
- LSP bridge + file snapshot engine
- `AGENTS.md` auto-generation
- typed Settings hub for mode, extensions, packages, engines, providers, storage,
  security, observability and recovery
- extension-aware MCP permissions and Lab-mode tools

Detailed workstreams and acceptance criteria are in `docs/implementation_plan_v3.1.md`.

---

## 11. Verification Gates (Enhanced)

| Gate | Name | What It Verifies |
|---|---|---|
| **G1** | **Zero-Dep Boot** | `python cli.py lab` starts with Python-only; all endpoints respond |
| **G2** | **Offline Full-Loop** | Disconnect network → load data → train → evaluate → register → predict → explain |
| **G3** | **AI Agent Safety** | Agent edits file → snapshot exists → undo restores original |
| **G4** | **Mode Graduation** | Solo Local → Offline-First + Online → Production-Ready with no data loss and correct backend migration |
| **G5** | **Sync Round-Trip** | Create model offline → go online → sync → pull on another machine → identical |
| **G6** | **Engine Health** | All enabled engines start, respond to `/health`, terminate cleanly |
| **G7** | **Inference Latency** | P99 `/predict` latency < 50ms under 100 concurrent requests |
| **G8** | **CI Pipeline Green** | Lint + type-check + security scan + unit + integration tests all pass |
| **G9** | **Mode Persistence** | Select each mode in Settings, Apply & Restart, and verify the desired mode and settings remain active |
| **G10** | **Extension Lifecycle** | Install, enable, disable, re-enable, update, and uninstall an extension without losing unrelated data |
| **G11** | **Optional Packages** | Toggle nested components, resolve packages offline, and retain shared dependencies correctly |
| **G12** | **Transaction Recovery** | Failed health check restores the last-known-good runtime plan and exposes repair logs |
| **G13** | **Complete Engine Settings** | Python, Rust, R, C#/.NET bridges, notebooks, and contributed engines are visible and configurable |
| **G14** | **Online Opt-In** | Disabled online extensions make no network call; enabled extensions queue/fallback when connectivity is lost |
| **G15** | **Extension Security** | Roles, signatures, declared permissions, safe extraction, and secret handling are enforced |
| **G16** | **UI/Regression** | Admin Settings, mode, catalog, package, engine, transaction and rollback screens render with existing workflows green |

---

## 12. Appendix — Technology Decisions

### 12.1 Why SQLite Over PostgreSQL as Default?

SQLite in WAL mode provides: zero-config setup, offline operation, ~50K writes/sec
(sufficient for solo workload), single-file backup, and Alembic migration support.
PostgreSQL is the opt-in upgrade path for multi-user production deployments.

### 12.2 Why Ollama as Default AI Provider?

Ollama: offline, free, code-never-leaves-machine, ~100ms first token.
Cloud LLMs: superior reasoning but require connectivity and incur per-token cost.
Fallback chain: Ollama → Cloud → read-only Explore mode.

### 12.3 Why MCP Over Custom Tool Protocol?

MCP (Model Context Protocol) is an Anthropic-backed open standard with ecosystem
compatibility across OpenCode, Claude, Cursor, and Zed. Schema-based tool
discoverability and IDE extension reuse make it the clear choice.

---

> **For the solo developer:** Start with `mode = "solo"` in `aimran.toml`.
> Full ML experiment loop + AI coding agent + zero infrastructure overhead.
> Switch to **Offline-First + Online** when you want optional network services and
> sync; switch to **Production-Ready** when you need governed multi-user access or
> high availability. Installed capabilities remain available across every switch.
> The architecture grows with you.

---

*Enhanced Architecture v3.1 — Designed for one developer who thinks like a team and
operates the whole platform from one settings workflow.*
