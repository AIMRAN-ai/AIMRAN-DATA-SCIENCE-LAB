# Aimran Data Science Lab · Architecture by version

[Project home](../../README.md) · [Setup](../../QUICKSTART.md) · [Machine-readable map](map.json)

**Start with the component you use.** The Python package, command line, web app and desktop app have independent version numbers. The 3.1.0 blueprint describes the intended platform. It does not establish a release number for every component.

## Version directory

| Version | Scope | Primary file | Related files |
| --- | --- | --- | --- |
| **0.2.0** | Historical reports | [IMPLEMENTATION_COMPLETE.md](../../docs/versions/0.2.0/IMPLEMENTATION_COMPLETE.md) | [OPTIMIZATION_REPORT.md](../../OPTIMIZATION_REPORT.md) · [SYSTEM_SUMMARY.txt](../../SYSTEM_SUMMARY.txt) |
| **0.3.0** | Python package | [pyproject.toml](../../pyproject.toml) | [CHANGELOG.md](../../CHANGELOG.md) · [data](../../src/data) · [features](../../src/features) · [models](../../src/models) · [automl](../../src/automl) · [experiments](../../src/experiments) · [test_models.py](../../tests/test_models.py) |
| **1.0.0** | CLI and FastAPI | [cli.py](../../cli.py) | [main.py](../../src/api/main.py) · [v2.py](../../src/api/v2.py) · [management_panel.html](../../ui/management_panel.html) · [worker.py](../../worker.py) · [test_api.py](../../tests/test_api.py) |
| **1.0.0-Release** | Blazor web | [AimranDataScienceLab.Web.csproj](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Web/AimranDataScienceLab.Web.csproj) | [Program.cs](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Web/Program.cs) |
| **2.0.1** | MAUI desktop display version | [AIMRAN Data Science Lab.csproj](../../AIMRAN%20Data%20Science%20Lab/AIMRAN%20Data%20Science%20Lab.csproj) | [MauiProgram.cs](../../AIMRAN%20Data%20Science%20Lab/MauiProgram.cs) |
| **3.1.0** | Platform design and implementation plan | [system_architecture_v3.md](../../docs/system_architecture_v3.md) | [implementation_plan_v3.1.md](../../docs/implementation_plan_v3.1.md) · [PLAN.md](../../PLAN.md) · [aimran.toml](../../aimran.toml) · [Archived copy](../../docs/versions/3.1.0/system_architecture_v3.md) |

The two 0.2.0 summary files remain at the repository root because [the verification script](../../IMPLEMENTATION_VERIFICATION.py) looks there. The [active blueprint](../system_architecture_v3.md) identifies itself as 3.1.0 despite the shorter filename. Edit that file for design changes and preserve the archived copy.

## How the parts fit

```mermaid
flowchart TB
    subgraph Python["Python platform"]
        CLI["CLI · 1.0.0"] -->|starts Uvicorn| API["FastAPI · 1.0.0"]
        API -->|includes| V2["v2 router"]
        subgraph ML["Data science · package 0.3.0"]
            Data["Data"] --> Features["Features"] --> Models["Models"]
        end
    end
    subgraph Apps[".NET applications"]
        Web["Blazor web · 1.0.0"] --> Shared["Shared UI"]
        Desktop["MAUI · 2.0"] --> Shared
        Web --> Services["Core · Gateway · Engine"]
        Desktop --> Services
    end
    classDef entry fill:#e0f2fe,stroke:#0284c7,color:#0c4a6e
    classDef work fill:#dcfce7,stroke:#16a34a,color:#14532d
    class CLI,Web,Desktop entry
    class Features,Models,Shared,Services work
```

The Python diagram shows startup and a typical modeling workflow. The .NET arrows show project references. Both .NET hosts use the same shared projects. For a common UI change, start in Shared. For startup behavior, follow the appropriate host entry point above.

## Find a change and its checks

| Task | Start here | Follow through |
| --- | --- | --- |
| Mode selection | [resolver.py](../../src/modes/resolver.py) | [preflight.py](../../src/modes/preflight.py) · [test_v31_control_plane.py](../../tests/test_v31_control_plane.py) |
| Extensions and packages | [manifest.py](../../src/extensions/manifest.py) | [registry.py](../../src/extensions/registry.py) · [manager.py](../../src/packages/manager.py) · [test_extensions_v31.py](../../tests/test_extensions_v31.py) · [test_packages_v31.py](../../tests/test_packages_v31.py) |
| Activation and rollback | [plan.py](../../src/runtime/plan.py) | [transactions.py](../../src/runtime/transactions.py) · [test_runtime_v31.py](../../tests/test_runtime_v31.py) |
| Offline operation | [capabilities.py](../../src/capabilities.py) | [connectivity.py](../../src/sync/connectivity.py) · [engine.py](../../src/sync/engine.py) · [test_offline_capability.py](../../tests/test_offline_capability.py) |
| Admin API | [main.py](../../src/api/main.py) | [v2.py](../../src/api/v2.py) · [test_admin_api_v31.py](../../tests/test_admin_api_v31.py) |
| Shared .NET projects | [AimranDataScienceLab.Shared](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Shared) | [AimranDataScienceLab.Core](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Core) · [AimranDataScienceLab.Gateway](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Gateway) · [AimranDataScienceLab.Engine](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Engine) · [AimranDataScienceLab.Engine.Tests](../../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Engine.Tests) |
| Research | [Aimran_Lab_Enterprise_Research_Report.docx](../../docs/research/Aimran_Lab_Enterprise_Research_Report.docx) | [aimran_market_research_report.html](../../docs/research/aimran_market_research_report.html) |

For example, if a mode cannot activate, check the selected profile in [aimran.toml](../../aimran.toml), then inspect the resolver and preflight checks. If activation began and failed, inspect runtime transactions and the runtime tests. The [implementation plan](../implementation_plan_v3.1.md) explains the expected behavior.

## Keeping the map accurate

Paths in [map.json](map.json) start at the repository root. Match both `scope` and `version` when selecting a record. Read `source` to verify the version, then follow `routes` for code and tests. Check implementation against tests before treating a planned capability as available.

When a component changes version, update its row and JSON record together. Keep historical reports under the version they describe and unversioned research in [research](../research/).
