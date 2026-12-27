"""Runtime activation preflight checks for ports, runtimes, packages, and policy."""

from __future__ import annotations

import socket
from dataclasses import dataclass
from typing import Any

from src.aimran_config import AimranConfig
from src.modes.resolver import RuntimePlan
from src.packages import PackageManager


@dataclass(frozen=True)
class PreflightIssue:
    severity: str
    code: str
    component: str
    message: str
    repair: str

    def as_dict(self) -> dict[str, str]:
        return {
            "severity": self.severity,
            "code": self.code,
            "component": self.component,
            "message": self.message,
            "repair": self.repair,
        }


@dataclass(frozen=True)
class PreflightReport:
    mode: str
    issues: tuple[PreflightIssue, ...]
    checks: dict[str, Any]

    @property
    def can_activate(self) -> bool:
        return not any(issue.severity == "error" for issue in self.issues)

    def as_dict(self) -> dict[str, Any]:
        return {
            "mode": self.mode,
            "can_activate": self.can_activate,
            "issues": [issue.as_dict() for issue in self.issues],
            "checks": self.checks,
        }


class RuntimePreflight:
    """Run non-destructive checks before a runtime transaction is persisted."""

    def __init__(self, config: AimranConfig, package_manager: PackageManager | None = None) -> None:
        self.config = config
        self.package_manager = package_manager or PackageManager(
            config.storage.sqlite_path,
            cache_path=config.packages.cache_path,
            lockfile_path=config.packages.lockfile,
        )

    def check(self, plan: RuntimePlan) -> PreflightReport:
        issues: list[PreflightIssue] = []
        checks: dict[str, Any] = {}
        issues.extend(self._check_ports(plan, checks))
        issues.extend(self._check_runtimes(plan, checks))
        issues.extend(self._check_packages(plan, checks))
        issues.extend(self._check_policy(plan, checks))
        return PreflightReport(plan.mode.value, tuple(issues), checks)

    def _check_ports(self, plan: RuntimePlan, checks: dict[str, Any]) -> list[PreflightIssue]:
        issues: list[PreflightIssue] = []
        ports = [("api", self.config.server.port)] + [
            (engine.id, engine.port) for engine in plan.engines
        ]
        checks["ports"] = {name: port for name, port in ports}
        seen: dict[int, str] = {}
        for name, port in ports:
            if port in seen:
                issues.append(
                    PreflightIssue(
                        "error",
                        "duplicate_port",
                        name,
                        f"Port {port} is also used by {seen[port]}",
                        "Choose unique ports in Settings.",
                    )
                )
            seen[port] = name
            if not self._port_available(port):
                issues.append(
                    PreflightIssue(
                        "error",
                        "port_in_use",
                        name,
                        f"Port {port} is already in use",
                        "Stop the conflicting process or choose another port.",
                    )
                )
        return issues

    @staticmethod
    def _port_available(port: int) -> bool:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                return False
        return True

    def _check_runtimes(self, plan: RuntimePlan, checks: dict[str, Any]) -> list[PreflightIssue]:
        detected = {runtime.manager: runtime for runtime in self.package_manager.detect_runtimes()}
        checks["runtimes"] = {key: value.as_dict() for key, value in detected.items()}
        issues: list[PreflightIssue] = []
        for engine in plan.engines:
            runtime = detected.get(engine.id)
            if runtime and not runtime.available:
                severity = "error" if engine.required else "warning"
                issues.append(
                    PreflightIssue(
                        severity,
                        "runtime_missing",
                        engine.id,
                        f"{engine.executable} is unavailable",
                        "Install the runtime or disable this engine.",
                    )
                )
        return issues

    def _check_packages(self, plan: RuntimePlan, checks: dict[str, Any]) -> list[PreflightIssue]:
        package_plan = self.package_manager.plan(
            plan.packages, offline=self.config.packages.offline_only
        )
        checks["packages"] = package_plan.as_dict()
        return [
            PreflightIssue(
                "error",
                "package_missing",
                f"{item.manager}:{item.name}",
                f"Exact package {item.version} is not cached",
                "Cache a verified artifact, then run preflight again.",
            )
            for item in package_plan.missing
        ] + [
            PreflightIssue(
                "error",
                "package_conflict",
                "packages",
                message,
                "Refresh the package lock or select a matching artifact.",
            )
            for message in package_plan.conflicts
        ]

    def _check_policy(self, plan: RuntimePlan, checks: dict[str, Any]) -> list[PreflightIssue]:
        checks["security"] = dict(plan.security)
        if plan.mode.value != "production":
            return []
        issues: list[PreflightIssue] = []
        if not self.config.security.require_auth:
            issues.append(
                PreflightIssue(
                    "error",
                    "auth_required",
                    "security",
                    "Production mode requires authentication",
                    "Enable security.require_auth.",
                )
            )
        if not self.config.security.jwt_secret:
            issues.append(
                PreflightIssue(
                    "error",
                    "jwt_secret_missing",
                    "security",
                    "Production mode requires a JWT secret",
                    "Configure the secret through the environment or secret store.",
                )
            )
        if not self.config.storage.postgres.enabled:
            issues.append(
                PreflightIssue(
                    "error",
                    "postgres_required",
                    "storage",
                    "Production mode requires PostgreSQL",
                    "Enable and validate the PostgreSQL extension.",
                )
            )
        if not self.config.storage.redis.enabled:
            issues.append(
                PreflightIssue(
                    "error",
                    "redis_required",
                    "storage",
                    "Production mode requires Redis",
                    "Enable and validate the Redis extension.",
                )
            )
        return issues


__all__ = ["PreflightIssue", "PreflightReport", "RuntimePreflight"]
