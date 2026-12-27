"""Restart-safe runtime mode transactions and health recovery."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Callable

from src.aimran_config import AimranConfig
from src.config_store import ConfigStore, RuntimeState
from src.modes.preflight import PreflightReport, RuntimePreflight
from src.modes.resolver import ModeResolver, RuntimePlan


@dataclass(frozen=True)
class RuntimeApplyResult:
    transaction_id: str | None
    plan: RuntimePlan
    preflight: PreflightReport
    state: RuntimeState
    activated: bool
    rolled_back: bool = False

    def as_dict(self) -> dict[str, Any]:
        return {
            "transaction_id": self.transaction_id,
            "plan": self.plan.as_dict(),
            "preflight": self.preflight.as_dict(),
            "state": self.state.as_dict(),
            "activated": self.activated,
            "rolled_back": self.rolled_back,
        }


class RuntimeTransactionService:
    """Coordinate plan validation, desired state, restart, health, and rollback."""

    def __init__(
        self,
        config: AimranConfig,
        *,
        resolver: ModeResolver | None = None,
        preflight: RuntimePreflight | None = None,
    ) -> None:
        self.config = config
        self.store = ConfigStore(config.storage.sqlite_path)
        self.resolver = resolver or ModeResolver(config)
        self.preflight = preflight or RuntimePreflight(config)

    def plan(self, mode: str | None = None) -> tuple[RuntimePlan, PreflightReport]:
        runtime_plan = self.resolver.resolve(mode)
        return runtime_plan, self.preflight.check(runtime_plan)

    def apply(self, mode: str, *, requested_by: str = "administrator") -> RuntimeApplyResult:
        """Validate and persist one desired mode transaction, stopping at restart."""
        runtime_plan, report = self.plan(mode)
        if not report.can_activate:
            state = self.store.get_state(runtime_plan.mode)
            return RuntimeApplyResult(None, runtime_plan, report, state, activated=False)
        transaction_id, state = self.store.request_mode(
            runtime_plan.mode, requested_by=requested_by
        )
        return RuntimeApplyResult(transaction_id, runtime_plan, report, state, activated=False)

    def activate(
        self,
        transaction_id: str,
        *,
        restart: Callable[[], bool] | None = None,
        health_check: Callable[[RuntimePlan], tuple[bool, dict[str, Any]]] | None = None,
    ) -> RuntimeApplyResult:
        """Run the single restart boundary and commit or recover the plan."""
        state = self.store.get_state(self.config.mode)
        runtime_plan, report = self.plan(state.desired_mode)
        if not report.can_activate:
            self.store.mark_failed_health(transaction_id, report.as_dict())
            return RuntimeApplyResult(
                transaction_id, runtime_plan, report, self.store.get_state(), False, True
            )
        if restart is not None and not restart():
            diagnostics = {"phase": "restart", "message": "Supervisor restart callback failed"}
            self.store.mark_failed_health(transaction_id, diagnostics)
            _, rolled_back = self.store.rollback(requested_by="runtime-supervisor")
            return RuntimeApplyResult(
                transaction_id, runtime_plan, report, rolled_back, False, True
            )
        healthy, diagnostics = health_check(runtime_plan) if health_check else (True, {})
        if not healthy:
            self.store.mark_failed_health(transaction_id, diagnostics)
            _, rolled_back = self.store.rollback(requested_by="runtime-supervisor")
            return RuntimeApplyResult(
                transaction_id, runtime_plan, report, rolled_back, False, True
            )
        state = self.store.activate_pending(transaction_id=transaction_id)
        self.store.record_health("runtime", "healthy", diagnostics)
        return RuntimeApplyResult(transaction_id, runtime_plan, report, state, True, False)


__all__ = ["RuntimeApplyResult", "RuntimeTransactionService"]
