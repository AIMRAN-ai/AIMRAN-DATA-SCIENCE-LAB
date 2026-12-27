# Aimran Data Science Lab — v3.1 Implementation Plan

> **Focus:** Three selectable platform modes, installable extensions, nested optional
> components/packages, administrator settings, and restart-safe activation.
>
> **Version:** 3.1.0
> **Date:** 2026-11-02
> **Status:** Implementation-ready plan
> **Architecture baseline:** `docs/system_architecture_v3.md` and the supplied
> `enhanced_system_design.md` v3.0 blueprint

This plan turns the v3.0 architecture into a product workflow that can be operated
from the UI. It keeps the existing ML, engine, repository, sync, and AI-agent work
and adds one control plane for modes, extensions, runtimes, packages, and settings.

## 1. Outcome and non-negotiable rules

The administrator must be able to:

1. Select one of the three platform modes in Settings.
2. Review the exact services, extensions, components, packages, and security policy
   that the mode will use.
3. Click **Enable / Apply once**.
4. Let the platform install or validate missing optional dependencies, persist the
   desired state, restart when required, and verify health automatically.
5. Use the same lab workflow after restart without editing TOML, Docker Compose, or
   engine files by hand.

The following rules are binding for implementation:

- **Modes are presets, not separate products.** Switching modes changes activation,
  backend selection, and policy. It never deletes installed features, user data,
  models, packages, or extension configuration.
- **Installed, enabled, and active are different states.** A feature can remain
  installed but disabled, or enabled but pending a restart.
- **The local installation is always recoverable.** Every mode, extension, package,
  and configuration mutation has a transaction record and a last-known-good state.
- **The same workflow works in all modes.** Solo uses local fallbacks, Offline-First
  + Online adds optional network acceleration, and Production-Ready adds hardened
  multi-user infrastructure.
- **Extensions own optional capabilities.** Online providers, engines, dashboards,
  package groups, and integrations are catalog items rather than hard-coded feature
  switches scattered through the application.
- **No unmanaged package mutation.** Direct global `pip install`, arbitrary Cargo
  edits, or untracked runtime changes are replaced by a lockfile-aware package
  service. Existing package screens become clients of that service.
- **Core startup remains resilient.** An unavailable optional extension is marked
  degraded and does not prevent the core lab from starting. A required production
  dependency fails preflight before activation and reports a repair action.
- **Administrator control is explicit.** System mode, infrastructure extensions,
  package installation, runtime execution, cloud sync, and provider credentials are
  administrator-controlled and audited.

## 2. Current baseline and gaps

The repository already contains useful seams that this plan preserves:

| Existing seam | Current location | Use in v3.1 |
|---|---|---|
| Typed TOML configuration | `src/aimran_config.py`, `aimran.toml` | Add canonical mode and extension settings while retaining legacy aliases. |
| SQLite foundation | `src/db/sqlite_schema.py` | Persist desired runtime state, extension installations, package locks, and transactions. |
| Repository/backends | `src/repositories/` | Keep application data independent from mode-specific storage backends. |
| Engine supervision | `engines.json`, `EngineManager` | Merge core engines with extension-contributed engine manifests. |
| Python extension manager | `IExtensionManagerService`, `LocalExtensionManagerService` | Upgrade from directory loading to catalog, dependency, transaction, and restart-aware lifecycle. |
| Extension UI | `Extensions.razor`, `PluginHub.razor` | Combine extension discovery, components, package plans, and activation status. |
| Package UI | `PackageManager.razor` | Replace direct package operations with managed package transactions. |
| Admin UI | `AdminSettings.razor` and admin layout | Add typed mode, extension, engine, provider, storage, security, and restart settings. |
| AI agent | `src/agent/`, `src/mcp/` | Keep Build, Plan, Explore, and Lab as separate agent modes with extension-aware permissions. |

The current gaps are intentional implementation targets:

- `aimran.toml` has `solo/dev/production`, but it does not yet expose the canonical
  **Solo**, **Offline-First + Online**, and **Production-Ready** mode contract.
- Extension state is discovered or activated in memory; desired state does not survive
  a process restart in a durable, versioned transaction store.
- `ExtensionManifest` describes a DLL and UI contributions but not package groups,
  runtimes, online providers, compatibility, signatures, health, migrations, or
  restart requirements.
- Extension installation accepts a directory only. There is no catalog, archive
  verification, offline cache, dependency resolver, or shared-package accounting.
- `PackageManager.razor` and `PluginHub.razor` manage global Python/Rust dependencies
  directly; an extension cannot declare an optional component and receive an isolated
  reproducible environment.
- `AdminSettings.razor` is a generic key/value table. Critical settings need typed
  forms, validation, mode previews, dependency explanations, and an Apply/Restart
  transaction.
- The UI has enable/disable/uninstall actions but no **pending restart**, **preflight**,
  **rollback**, **last-known-good**, or **failed activation recovery** state.

## 3. The three platform modes

The platform exposes exactly three runtime modes. The machine-readable IDs are stable;
the display names are the administrator-facing labels.

| ID | Display name | Primary purpose | Local canon | Network policy |
|---|---|---|---|---|
| `solo` | **Solo Local** | Zero-infrastructure personal data science and development. | SQLite, local artifacts, local queue/cache, local engines. | Never required. Online extensions may be installed or enabled by choice. |
| `offline_online` | **Offline-First + Online** | Local-first work with optional Redis, remote AI, cloud sync, notebooks, and providers. | SQLite/local artifacts remain the write-safe fallback and source of truth. | Optional and observable. Operations queue locally when offline. |
| `production` | **Production-Ready** | Hardened multi-user service with explicit infrastructure, security, observability, and recovery. | Local cache/artifact fallback is retained for recovery; primary services are validated. | Required only for services selected by the production policy; readiness is explicit. |

### 3.1 Mode capability matrix

| Capability | Solo Local | Offline-First + Online | Production-Ready |
|---|---|---|---|
| FastAPI gateway | Enabled | Enabled | Enabled behind TLS/proxy |
| Python engine | Enabled by default | Enabled by default | Required |
| Rust engine | Installed/available, opt-in | Opt-in or mode preset | Enabled when selected; supervised |
| R engine | Installed/available, opt-in | Opt-in; graceful if R is absent | Required only if selected by workload |
| SQLite WAL | Primary | Primary local cache/source | Recovery/edge store |
| Redis | Memory fallback | Optional extension with fallback | Required for selected distributed services |
| PostgreSQL | Not required | Optional online extension | Required primary for multi-user deployments |
| Local task queue | Enabled | Always retained as fallback | Celery/Redis selected with recovery policy |
| Cloud artifact sync | Queued/disabled by default | Optional provider extension | Selected provider required by policy |
| Ollama/local AI | Preferred when installed | Preferred; cloud providers opt in | Configurable; provider governance enforced |
| Cloud LLM providers | Disabled by default | Optional provider extensions | Optional, audited, and policy-controlled |
| Authentication | Trusted local or optional admin login | API key/admin login configurable | API key + JWT + RBAC required |
| Prometheus/Grafana | Local metrics | Optional observability extension | Production observability bundle |
| Jupyter/Streamlit | Optional local extensions | Optional online/dev extensions | Selected and supervised |
| Extension policy | Local/trusted packages | Signed or approved packages | Signed allowlisted packages only |

### 3.2 Mode semantics

Applying a mode creates a **runtime plan**. The plan contains:

```text
mode preset
  → desired extension set
  → selected optional components
  → package/runtime dependency graph
  → engine and service plan
  → security and network policy
  → health checks and restart requirements
```

The mode preset supplies defaults. Explicit administrator choices are preserved as
overrides. For example, switching from Solo to Offline-First + Online can enable the
Redis extension without removing the local memory cache; disabling Redis later returns
to memory fallback without uninstalling Redis or deleting its settings.

### 3.3 Compatibility with the current configuration

The implementation must accept existing values during migration:

```text
legacy profile = solo        → mode = solo
legacy profile = dev         → mode = offline_online
legacy profile = production  → mode = production
```

The UI uses the three new display names. `profile` remains a read-compatible alias
until a later major release. CLI compatibility remains available through
`--profile dev` and `--profile production`, while new commands use `--mode`.

## 4. Extension and package model

### 4.1 Vocabulary

- **Core capability:** shipped with the lab and always registered. It can be governed
  by a mode but is not uninstallable from the UI.
- **Extension:** an installable signed capability bundle that can contribute code,
  routes, pages, engines, providers, commands, storage adapters, or workflows.
- **Component:** a selectable feature inside an extension, such as an R runtime,
  S3 provider, GPU acceleration, or a Jupyter integration.
- **Package:** a concrete dependency such as a Python wheel, Rust crate, R package,
  executable, container image, or model/provider adapter.
- **Provider:** an extension component that connects to a remote or local service,
  such as Ollama, OpenAI, Gemini, S3, GCS, Azure Blob, Redis, or PostgreSQL.
- **Runtime:** a process or interpreter supervised by the lab, such as Python, Rust,
  R, Jupyter, Celery, or a model server.

### 4.2 Desired-state lifecycle

Each extension/component uses the following state model:

```text
CATALOG
  ↓ install
INSTALLED ───────────────┐
  ↓ select/enable         │ disable (retain files, data, packages)
ENABLED (desired)         │
  ↓ apply                 │
PENDING_RESTART ─────────┘
  ↓ supervisor restart
STARTING → ACTIVE → HEALTHY
             │        │
             │        └─ DEGRADED (optional dependency unavailable)
             └────────── ERROR (transaction rolled back or repair required)

uninstall = disable → snapshot → remove extension code and unique packages → retain data
```

The UI must show these states separately:

| State | Meaning | User action |
|---|---|---|
| Installed | Package contents and lockfile are present. | Enable, configure, update, uninstall. |
| Enabled | Administrator wants it active on the next applicable boot. | Apply/restart or disable. |
| Pending restart | Desired state differs from the running process. | Review changes and restart once. |
| Active | Loaded by the supervisor. | View health, configure, disable. |
| Healthy | Active and all required checks pass. | Use capability. |
| Degraded | Active but an optional provider/runtime is unavailable. | Install/fix dependency or continue with fallback. |
| Error | Activation or package transaction failed. | View logs, repair, rollback, retry. |

### 4.3 Extension catalog sources

The registry is layered and works without a network:

1. **Bundled catalog** for core and first-party extensions.
2. **Local package directory** for offline `.aimran-extension` archives or folders.
3. **Configured online registry** for metadata and signed packages when the admin
   explicitly enables catalog access.
4. **Private registry** for organization extensions, with an allowlist and trust key.

Catalog metadata is cached locally. Losing connectivity affects discovery of new
packages, not already installed or queued capabilities.

### 4.4 Extension manifest contract

The current `manifest.json` remains the file name, upgraded to a versioned schema:

```json
{
  "schemaVersion": 2,
  "id": "aimran.r-engine",
  "name": "R Analytics Engine",
  "version": "1.0.0",
  "publisher": "Aimran",
  "category": "engine",
  "description": "R and Plumber analytics integration.",
  "compatibility": {
    "labApi": ">=3.1 <4.0",
    "modes": ["offline_online", "production"]
  },
  "entrypoints": {
    "hostAssembly": "Aimran.R.Engine.dll",
    "pythonModule": null
  },
  "components": [
    {
      "id": "r-runtime",
      "name": "R runtime",
      "kind": "runtime",
      "required": false,
      "packages": [
        {"manager": "system", "name": "Rscript", "minVersion": "4.3"}
      ]
    },
    {
      "id": "r-statistics-packages",
      "name": "Statistics packages",
      "kind": "package_group",
      "required": false,
      "packages": [
        {"manager": "r", "name": "tidyverse", "version": "2.0.0"}
      ]
    }
  ],
  "dependencies": {
    "extensions": [],
    "packages": []
  },
  "contributions": {
    "routes": ["/v2/r"],
    "pages": ["r-workbench"],
    "commands": ["r.health"],
    "engines": ["r"],
    "providers": []
  },
  "settingsSchema": "settings.schema.json",
  "permissions": ["dataset_access", "model_access", "system_resources"],
  "lifecycle": {
    "activation": "restart",
    "healthEndpoint": "http://localhost:{port}/health",
    "migration": "migrations/upgrade.py",
    "preserveDataOnUninstall": true
  },
  "integrity": {
    "sha256": "...",
    "signature": "..."
  }
}
```

Manifest validation must reject unknown or unsafe paths, incompatible API versions,
missing entrypoints, undeclared permissions, package-manager mismatches, and invalid
mode references before installation.

### 4.5 Recommended first-party extensions

These are catalog bundles, not mandatory dependencies of every mode:

| Extension | Optional components |
|---|---|
| `aimran.redis` | Redis cache, rate limiter, Celery broker |
| `aimran.postgres` | PostgreSQL repository and migration adapter |
| `aimran.cloud-sync` | S3, GCS, and Azure Blob provider components |
| `aimran.r-engine` | R runtime detection, Plumber engine, R package group |
| `aimran.rust-engine` | Rust engine binary and native acceleration packages |
| `aimran.notebooks` | Jupyter server, kernels, notebook workspace |
| `aimran.observability` | Prometheus exporter, Grafana dashboards, structured log sinks |
| `aimran.ai-providers` | Ollama, Anthropic, OpenAI, Gemini, and compatible adapters |
| `aimran.visualization` | Plotly, Matplotlib, Seaborn, optional interactive panels |
| `aimran.gpu` | CUDA/ROCm detection, PyTorch/ONNX runtime package groups |
| `aimran.connectors` | Database, warehouse, file, and cloud data connectors |

Each bundle can be installed once and enabled only when its component and mode are
selected. The bundle may expose several package groups; administrators can enable or
disable them independently without uninstalling the parent extension.

## 5. Managed package and runtime service

### 5.1 Package installation rules

The package service owns Python, Rust, R, system-runtime, container, and model-provider
installation requests. It must provide:

- dependency resolution with a dry-run plan;
- per-extension or per-component environments where practical;
- a shared content-addressed cache to avoid duplicate downloads;
- a lockfile containing exact versions, hashes, source, platform, and owner;
- offline installation from the local cache or a supplied archive;
- online installation only after the admin enables network/package access;
- package reference counting so uninstalling one extension cannot remove a shared
  dependency used by another;
- atomic install/upgrade/uninstall transactions with logs and rollback;
- runtime detection for R, Rust, Docker, Ollama, GPU, and other system prerequisites;
- a clear distinction between **not installed**, **installed**, **available**,
  **unavailable**, and **blocked by policy**.

Global direct package mutation must be deprecated. The existing package screens call
the service and display the same transaction log and lockfile state as extension
installation.

### 5.2 Uninstall behavior

Uninstall is safe by default:

1. Confirm the extension is disabled and no enabled component depends on it.
2. Snapshot its manifest, settings, package lock, and data-location metadata.
3. Remove extension code and packages that have no remaining owners.
4. Retain user data, model artifacts, logs, and configuration in a recoverable archive.
5. Offer a separate, administrator-only **Purge data** action with an explicit warning.

Reinstalling the same extension restores the retained settings and data after the
administrator confirms the restore plan.

### 5.3 Mode package plans

Each mode has a package plan with required and optional groups:

```text
Solo Local
  required: core Python/API/SQLite
  default: Python engine, local metrics, local queue
  optional: Rust, R, notebooks, visualization, Ollama, cloud providers

Offline-First + Online
  required: everything in Solo
  default: sync queue, connectivity detector, provider catalog
  optional: Redis, PostgreSQL, cloud sync, remote LLMs, Jupyter, Prometheus

Production-Ready
  required by selected deployment: auth/RBAC, PostgreSQL, Redis/Celery,
              TLS/proxy, audit, observability, health and backup policy
  optional: R, Rust, notebooks, GPU, cloud providers, extra connectors
```

The administrator sees this plan before applying a mode. Missing required packages
block Apply; missing optional packages produce an install or degraded-mode choice.

## 6. Configuration and restart control plane

### 6.1 Configuration ownership

The configuration service is the only writer for runtime settings. It combines:

1. shipped defaults;
2. `aimran.toml` bootstrap and export/import configuration;
3. administrator-selected mode preset;
4. persisted extension/component desired state;
5. typed administrator overrides;
6. environment secrets and runtime capability detection.

It emits an immutable **effective runtime plan**. UI changes are written atomically,
snapshotted, audited, and versioned before a restart is requested. Manual TOML edits
are imported through the same validator rather than silently bypassing the plan.

Illustrative configuration additions:

```toml
[platform]
mode = "solo"                 # solo | offline_online | production
profile = "solo"              # legacy read-compatible alias

[extensions]
catalog_access = "bundled"    # bundled | local | online | private
install_policy = "admin"
package_environment = "managed"
auto_update = false
enabled = ["aimran.core", "aimran.python-engine"]

[extensions.components]
"aimran.r-engine/r-runtime" = false
"aimran.cloud-sync/s3" = false

[runtime]
apply_on_start = true
restart_strategy = "supervised"
rollback_on_failed_health = true

[packages]
offline_only = false
cache_path = "./data/package-cache"
lockfile = "./data/aimran-packages.lock"

[engines]
auto_start = ["python"]
```

The exact schema is typed in Python and mirrored by C# records. The UI never requires
an administrator to repeatedly rewrite these values after choosing a mode.

### 6.2 Apply transaction

Every mode, extension, component, or package change follows the same transaction:

```text
1. Read current effective plan and last-known-good snapshot.
2. Validate administrator permission and requested change.
3. Resolve extension compatibility, packages, runtimes, ports, and permissions.
4. Show a plan: enable/disable/install/retain, network use, restart requirement.
5. Create a config/package/extension snapshot and transaction journal.
6. Install or validate dependencies in an isolated staging area.
7. Persist desired state and mark the exact restart boundary.
8. Restart the supervisor once when any selected capability needs it.
9. Load core, then enabled extensions/components, then contributed engines/routes.
10. Run health, readiness, and permission checks.
11. Commit ACTIVE/HEALTHY state, or restore the last-known-good plan automatically.
```

The UI exposes this as **Apply**, **Apply & Restart**, and **Rollback**. A one-click
enable operation may internally install dependencies and restart, but it must remain a
single visible transaction with progress and a final health result.

### 6.3 Failed restart and recovery

If an extension or mode fails after restart:

- the supervisor stops the failing optional component;
- the core API and local storage continue when safe;
- the transaction is marked `failed_health` with structured diagnostics;
- the last-known-good plan is restored on the next supervised restart;
- the extension is marked `error` or `degraded`, not silently re-enabled;
- the UI offers **Retry**, **Disable failing extension**, **View diff**, and
  **Restore previous mode**.

No failed activation may leave a half-written TOML file, partial package lock, orphan
process, or ambiguous enabled state.

## 7. Administrator settings experience

### 7.1 Settings information architecture

Replace the generic key/value-first workflow with a typed Settings hub. Advanced raw
configuration remains available as a validated import/export tool.

| Settings area | Controls |
|---|---|
| **Operating Mode** | Three mode cards, current/desired status, capability comparison, mode overrides, Apply/Restart/Rollback. |
| **Extensions** | Catalog, installed, updates, disabled, errors, trust source, permissions, compatibility, enable/disable/install/uninstall. |
| **Components & Packages** | Nested optional groups, package plan, cache, lockfile, environment, install source, updates, shared dependency owners. |
| **Engines** | Every engine from core and extension manifests: Python, Rust, R, C#/.NET bridges, Jupyter, model servers, ports, executable, args, auto-start, health, timeout, supervision. |
| **AI Providers** | Ollama and cloud provider adapters, model list, default provider/model, fallback chain, keyring-backed credentials, data-sharing policy. |
| **Storage & Sync** | SQLite, Redis, PostgreSQL, queue/cache fallback, cloud provider, sync schedule, conflict policy, artifact rules. |
| **Security** | Authentication, RBAC, extension trust, network permissions, agent permissions, secrets, TLS, artifact integrity. |
| **Observability** | Local metrics, Prometheus, Grafana, logs, traces, retention, health thresholds. |
| **Workspace & UI** | Dashboard, Streamlit, notebooks, theme, layout, workspace paths, resource limits. |
| **Transactions & Recovery** | Pending changes, restart history, install logs, snapshots, health failures, rollback and export. |

### 7.2 Extension card requirements

Every card shows:

- installed version and available version;
- Installed / Enabled / Pending Restart / Active / Healthy badge;
- mode compatibility and the mode that selected it;
- required and optional components with individual toggles;
- package/runtime dependency tree and whether each item is local, cached, online,
  missing, or blocked;
- requested permissions and network destinations;
- data retained on disable/uninstall;
- **Enable**, **Disable**, **Install**, **Uninstall**, **Update**, **Configure**,
  **View Logs**, and **Rollback** actions according to role;
- a single pending-changes drawer showing all changes before Apply.

### 7.3 Mode selection workflow in the UI

```text
Admin Settings → Operating Mode
  → select Solo Local / Offline-First + Online / Production-Ready
  → Compare changes
  → review services, engines, extensions, packages, security, and restart needs
  → Apply & Restart
  → progress and health verification
  → “Production-Ready active” (or selected mode) banner
```

The selected mode and all component choices remain after restart. The interface never
asks the administrator to re-enter the same settings on every boot.

### 7.4 Permissions and role boundaries

- `SYSTEM_ADMIN`: modes, extensions, package sources, runtimes, storage, secrets,
  restart, purge, and production policy.
- `PLATFORM_OPERATOR`: start/stop/restart enabled engines and view health/logs;
  cannot install untrusted code or change mode.
- `DATA_SCIENTIST`: workspace extensions and project packages within policy;
  cannot change shared infrastructure.
- `VIEWER`: read-only status and settings.

Extension permissions are capabilities, not role grants. An extension requesting
network, code execution, or system resources must be approved independently and is
audited on every activation.

## 8. Lab workflow across modes

The lab workflow remains stable while the selected mode changes infrastructure:

```text
1. Choose platform mode once in Admin Settings.
2. Enable the needed extension bundles/components once.
3. Configure engines, providers, packages, storage, and sync in typed settings.
4. Create/open a project and dataset.
5. Profile and validate data locally.
6. Engineer features and run training/AutoML locally.
7. Evaluate, explain, audit bias, and detect drift.
8. Register and version the model in SQLite/local storage.
9. Optionally sync metadata/artifacts when the online extension is enabled.
10. Promote/deploy through the mode's approval and security policy.
11. Monitor health, metrics, drift, and extension/runtime status.
```

Mode-specific behavior:

- **Solo Local:** steps 1–8 work with no network, Redis, PostgreSQL, or Docker.
- **Offline-First + Online:** steps 9–11 use online extensions when available and
  queue safely when offline; local training and registry remain usable.
- **Production-Ready:** steps 9–11 use authenticated, audited, supervised services;
  promotion and destructive operations require the configured approvals.

The AI agent's **Build, Plan, Explore, and Lab** modes remain separate. They are
available inside the selected platform mode and inherit extension permissions and
administrator policy; they are not replacements for the three platform modes.

## 9. Implementation workstreams

Workstreams are ordered by dependency. Each workstream ends with a gate before the
next one changes the control plane.

### W0 — Existing correctness and performance baseline

Continue the current `PLAN.md` audit work: fix broken gRPC/protobuf compatibility,
metrics exposition, credential defaults, missing v2 routes, stale validation calls,
thread-pool contention, AutoML model coverage, observability wiring, and critical
security tests. Do not build the extension UI on top of known broken health signals.

### W1 — Canonical mode and configuration contract

Target files:

- `src/aimran_config.py`
- `aimran.toml`
- `src/config_store.py` (new)
- `src/modes/` (new)
- `cli.py`
- `AIMRAN...Shared` settings models/services

Deliverables:

- `PlatformMode` enum and stable display metadata;
- legacy `dev`/`production` profile mapping;
- mode presets and explicit override handling;
- typed validation for all settings categories;
- atomic config writer, snapshots, import/export, and revision numbers;
- CLI commands: `mode list`, `mode plan`, `mode apply`, `mode rollback`;
- effective runtime plan endpoint and startup summary.

### W2 — Durable extension registry and manifest v2

Target files:

- `src/extensions/manifest.py`
- `src/extensions/catalog.py`
- `src/extensions/registry.py`
- `src/extensions/state_store.py`
- `src/extensions/permissions.py`
- `AIMRAN...Shared/Models/Extensions/ExtensionModels.cs`
- `IExtensionManagerService.cs`, `LocalExtensionManagerService.cs`

Deliverables:

- manifest v2 validation and migration from the current manifest shape;
- catalog source and trust management;
- installed/desired/active state persistence;
- compatibility and permission checks;
- extension data directory and retention policy;
- engine/provider/route/UI contribution registration;
- explicit hot-reload versus restart lifecycle metadata.

### W3 — Package and runtime manager

Target files:

- `src/packages/` (new)
- existing Python/Rust package service adapters;
- `PackageManager.razor`, `PluginHub.razor`;
- package lock and cache paths under `data/`.

Deliverables:

- package source adapters for Python, Rust, R, system runtime, container, and model;
- dependency resolver and dry-run plan;
- isolated environments/content-addressed cache;
- offline archive install;
- lockfile and hash verification;
- reference-counted uninstall;
- transaction progress, logs, and rollback;
- direct global package mutations routed through the manager.

### W4 — Mode resolver, supervisor, and transactional restart

Target files:

- `src/modes/resolver.py`, `src/modes/preflight.py`;
- `src/runtime/plan.py`, `src/runtime/transactions.py`;
- `EngineManager`, `engines.json` integration;
- process manager/watchdog and startup summary.

Deliverables:

- merge mode presets, extension contributions, engine manifests, and overrides;
- preflight port/runtime/package/security checks;
- one restart request for a batch of changes;
- startup phases: core → storage → extensions → engines → routes/UI;
- health/readiness and graceful degradation;
- last-known-good restore after failed activation;
- no orphan processes or partial desired state.

### W5 — Admin API and UI

Target files:

- `src/api/admin/` (new typed endpoints);
- `AdminSettings.razor`;
- new mode/transaction components under `Components/Pages/Admin/`;
- `Extensions.razor` and `PluginHub.razor`;
- `AdminLayout.razor` navigation.

Minimum API surface:

```text
GET  /api/admin/runtime/status
GET  /api/admin/modes
POST /api/admin/mode/plan
POST /api/admin/mode/apply
POST /api/admin/runtime/rollback

GET  /api/admin/extensions/catalog
GET  /api/admin/extensions/installed
POST /api/admin/extensions/{id}/install
POST /api/admin/extensions/{id}/enable
POST /api/admin/extensions/{id}/disable
POST /api/admin/extensions/{id}/uninstall
POST /api/admin/extensions/{id}/update

GET  /api/admin/packages/plan
POST /api/admin/packages/apply
GET  /api/admin/transactions/{id}
POST /api/admin/transactions/{id}/rollback

GET  /api/admin/engines
GET  /api/admin/settings/schema
PUT  /api/admin/settings/{section}
POST /api/admin/restart
```

All mutating endpoints require the appropriate role, validate through the same service
used by the UI, write an audit event, and return `transaction_id`, `desired_revision`,
`restart_required`, and `effective_status`.

### W6 — First-party bundles and online capabilities

Implement the bundles in §4.5 incrementally. Start with Redis, cloud sync, R, Rust,
notebooks, observability, and AI providers. Each bundle must prove:

- offline catalog/install path;
- online path when explicitly enabled;
- no network call when disabled;
- graceful fallback;
- health and uninstall behavior;
- settings schema and permission declaration.

### W7 — Security, migration, and polish

- signature/allowlist verification and safe archive extraction;
- keyring-backed provider secrets;
- extension permission prompts and audit records;
- migration of legacy profiles and current installed extension directories;
- package lock generation for existing environments;
- settings export/import and recovery bundle;
- documentation, generated `AGENTS.md`, and operator runbook.

## 10. Persistence design

Extend the SQLite schema through versioned migrations. The following logical records
are required; exact column names can follow existing repository conventions:

| Record | Required information |
|---|---|
| `runtime_state` | current mode, desired mode, active revision, desired revision, pending restart, last-known-good revision |
| `mode_overrides` | mode ID, setting path, typed value, source, revision |
| `extension_catalog` | ID, version, publisher, source, compatibility, trust, manifest hash |
| `extension_installations` | ID, version, install path, checksum, installed state, data path, timestamps |
| `extension_components` | extension ID, component ID, selected/desired/active state, error |
| `extension_settings` | extension/component setting values, schema version, secret reference |
| `package_records` | manager, name, version, hash, source, environment, owners/refcount |
| `package_locks` | lock revision, platform, extension/component scope, exact package set |
| `runtime_transactions` | requested change, before/after revision, status, logs, rollback snapshot |
| `restart_requests` | reason, requested by, process ID/session, result, timestamps |
| `runtime_health` | extension/component/engine checks, status, diagnostics, last check |

Use WAL mode, foreign keys, indexes on active/pending/error state, and immutable
transaction history. Sensitive values are references to the keyring, never plaintext
package manifests or audit logs.

## 11. Verification gates and acceptance criteria

### G1 — Existing platform health

The current test, type, build, gRPC, API, engine, and security checks are green before
the new control plane is enabled.

### G2 — Mode contract

- All three mode cards are available in Settings.
- Selecting a mode produces a deterministic plan.
- Legacy `solo`, `dev`, and `production` configurations map correctly.
- Applying a mode changes desired state once and survives process restart.
- No installed extension, package, model, or user data is deleted during a mode change.

### G3 — Extension lifecycle

- Install from local archive while disconnected from the network.
- Install from the configured online registry only when allowed.
- Enable a component with missing packages and see a dependency plan.
- Click Enable/Apply once; restart if required; verify healthy state after restart.
- Disable without uninstalling; re-enable without reinstalling.
- Uninstall removes unique code/packages, retains data, and supports reinstall.
- Shared packages remain while another extension owns them.

### G4 — Transaction recovery

- Interrupt an install and leave no partial lockfile or active process.
- Cause an extension health failure and automatically restore last-known-good state.
- Roll back a mode and extension transaction from the UI.
- Verify audit records and user-visible diagnostics.

### G5 — Engine and provider settings

- Python, Rust, R, C#/.NET bridges, and extension-contributed runtimes appear in the
  engine settings panel.
- Port, executable, arguments, health path, startup timeout, supervision, auto-start,
  and required/optional flags come from validated manifests/settings.
- Disabled engines remain installed and can be re-enabled without code changes.
- Local AI and cloud provider settings respect the selected mode and network policy.

### G6 — Offline full loop

With network access disabled, Solo and Offline-First + Online must still load data,
train, evaluate, explain, register, predict, and use enabled local extensions. Online
operations are queued with an actionable status.

### G7 — Security and policy

- Non-admin users cannot change system mode or install untrusted extensions.
- Unsigned/incompatible extensions are blocked before code load.
- Undeclared network/filesystem/model permissions are rejected.
- Secrets never appear in TOML exports, package locks, UI logs, or audit records.
- Production mode enforces its authentication, audit, TLS, and approval policy.

### G8 — UI smoke and regression

- Admin Settings, mode selection, extension catalog, package plan, engine settings,
  transaction log, and rollback routes render in web and desktop hosts.
- Existing model, dataset, experiment, notebook, plugin, and package workflows still
  work through the new service layer.
- `pytest`, .NET build, Rust build, and engine health gates use real exit codes.

## 12. Definition of done

The feature is complete when:

1. An administrator can choose any of the three modes from Settings and apply it once.
2. The selected mode and all enabled components remain active after restart.
3. Online services are optional extensions with visible fallback behavior.
4. Extensions can be installed, enabled, disabled, updated, and uninstalled without
   deleting unrelated features or data.
5. Optional packages inside an extension can be independently selected and managed.
6. All engines and providers declared by the architecture are configurable through the
   UI, with no repeated manual file editing.
7. Package and extension changes are reproducible, audited, offline-capable, and
   recoverable.
8. Failed activation rolls back safely and explains the repair path.
9. G1–G8 pass and the implementation is documented in the architecture, CLI help,
   admin UI, and operator runbook.

This is the implementation contract for making the lab extensible without turning each
new mode or online capability into a new hard-coded deployment.
