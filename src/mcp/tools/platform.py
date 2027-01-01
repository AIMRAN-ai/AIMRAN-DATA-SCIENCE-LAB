"""
Platform MCP tools: models, experiments, system status, engine health, and sync.
"""

from __future__ import annotations

import logging
import platform as py_platform
import sys
import urllib.request
from typing import Any

from src.aimran_config import get_config
from src.mcp.registry import ToolDefinition, ToolRegistry, ToolResult
from src.repositories.factory import get_repositories

logger = logging.getLogger(__name__)


def model_list(limit: int = 50, champion_only: bool = False) -> ToolResult:
    """List registered models from the repository."""
    try:
        filters = {"is_champion": True} if champion_only else None
        records = get_repositories().models.list(filters=filters, limit=limit)
        payload = [
            {
                "id": r.id,
                "name": r.name,
                "version": r.version,
                "task_type": r.task_type,
                "metrics": r.metrics,
                "is_champion": r.is_champion,
                "created_at": r.created_at,
            }
            for r in records
        ]
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("model_list failed: %s", exc)
        return ToolResult.error(str(exc))


def model_champion() -> ToolResult:
    """Return the current champion model or a message if none exists."""
    try:
        champ = get_repositories().models.get_champion()
        if champ is None:
            return ToolResult.ok("No champion model registered")
        payload = {
            "id": champ.id,
            "name": champ.name,
            "version": champ.version,
            "task_type": champ.task_type,
            "metrics": champ.metrics,
            "hyperparams": champ.hyperparams,
            "artifact_path": champ.artifact_path,
            "is_champion": champ.is_champion,
            "created_at": champ.created_at,
        }
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("model_champion failed: %s", exc)
        return ToolResult.error(str(exc))


def model_promote(model_id: str) -> ToolResult:
    """Promote the specified model to champion."""
    try:
        ok = get_repositories().models.promote_champion(model_id)
        if not ok:
            return ToolResult.error(
                f"Failed to promote model '{model_id}' (not found or backend error)"
            )
        return ToolResult.ok(f"Model {model_id} promoted to champion")
    except Exception as exc:
        logger.warning("model_promote failed for %s: %s", model_id, exc)
        return ToolResult.error(str(exc))


def experiment_list(limit: int = 20) -> ToolResult:
    """List experiments from the repository."""
    try:
        records = get_repositories().experiments.list(limit=limit)
        payload = [
            {
                "id": r.id,
                "name": r.name,
                "description": r.description,
                "tags": r.tags,
                "created_at": r.created_at,
            }
            for r in records
        ]
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("experiment_list failed: %s", exc)
        return ToolResult.error(str(exc))


def experiment_best_run(
    experiment_name: str,
    metric: str,
    minimize: bool = False,
) -> ToolResult:
    """Find the best run for *metric* in the given experiment."""
    try:
        exp_repo = get_repositories().experiments
        exp = exp_repo.get_by_name(experiment_name)
        if exp is None:
            return ToolResult.error(f"Experiment not found: '{experiment_name}'")

        best = exp_repo.get_best_run(exp.id, metric, minimize=minimize)
        if best is None:
            return ToolResult.ok(
                f"No completed runs with metric '{metric}' for experiment '{experiment_name}'"
            )

        payload = {
            "id": best.id,
            "experiment_id": best.experiment_id,
            "experiment_name": exp.name,
            "status": best.status,
            "parameters": best.parameters,
            "metrics": best.metrics,
            "start_time": best.start_time,
            "end_time": best.end_time,
        }
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("experiment_best_run failed: %s", exc)
        return ToolResult.error(str(exc))


def system_status() -> ToolResult:
    """Return host resource utilisation, Python version, platform, and profile."""
    try:
        cfg = get_config()
        cpu_percent: Any = "psutil not installed"
        memory_mb: Any = "psutil not installed"
        disk_percent: Any = "psutil not installed"

        try:
            import psutil

            cpu_percent = psutil.cpu_percent(interval=0.1)
            memory_mb = round(psutil.virtual_memory().used / (1024 * 1024), 2)
            disk_percent = psutil.disk_usage(".").percent
        except ImportError:
            pass

        payload = {
            "cpu_percent": cpu_percent,
            "memory_mb": memory_mb,
            "disk_percent": disk_percent,
            "python_version": sys.version.split()[0],
            "platform": py_platform.platform(),
            "profile": cfg.profile,
        }
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("system_status failed: %s", exc)
        return ToolResult.error(str(exc))


def engine_health() -> ToolResult:
    """Probe configured auto_start engines and return their health statuses."""
    try:
        cfg = get_config()
        statuses: dict[str, str] = {}
        for engine_name in cfg.engines.auto_start:
            spec = getattr(cfg.engines, engine_name, None)
            if spec is None:
                statuses[engine_name] = "unreachable"
                continue
            endpoint = spec.health_endpoint
            if not endpoint.startswith("/"):
                endpoint = f"/{endpoint}"
            url = f"http://127.0.0.1:{spec.port}{endpoint}"
            try:
                with urllib.request.urlopen(url, timeout=2) as resp:
                    statuses[engine_name] = "healthy" if 200 <= resp.status < 300 else "unreachable"
            except Exception:
                statuses[engine_name] = "unreachable"
        return ToolResult.json(statuses)
    except Exception as exc:
        logger.warning("engine_health failed: %s", exc)
        return ToolResult.error(str(exc))


def sync_status() -> ToolResult:
    """Return the offline-to-online synchronisation status."""
    try:
        from src.sync.engine import SyncEngine

        cfg = get_config()
        status_dict = SyncEngine(cfg).status()
        return ToolResult.json(status_dict)
    except Exception as exc:
        logger.warning("sync_status failed: %s", exc)
        return ToolResult.error(str(exc))


def register_platform_tools(registry: ToolRegistry) -> None:
    """Register all Aimran platform tools in *registry*."""
    registry.register(
        ToolDefinition(
            name="model_list",
            description="List registered ML models.",
            input_schema={
                "type": "object",
                "properties": {
                    "limit": {"type": "integer", "default": 50},
                    "champion_only": {"type": "boolean", "default": False},
                },
                "required": [],
            },
            handler=model_list,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="model_champion",
            description="Get the current champion model.",
            input_schema={
                "type": "object",
                "properties": {},
                "required": [],
            },
            handler=model_champion,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="model_promote",
            description="Promote a model version to champion by ID.",
            input_schema={
                "type": "object",
                "properties": {
                    "model_id": {"type": "string"},
                },
                "required": ["model_id"],
            },
            handler=model_promote,
            category="platform",
            operation="model_promote",
        )
    )
    registry.register(
        ToolDefinition(
            name="experiment_list",
            description="List tracked experiments.",
            input_schema={
                "type": "object",
                "properties": {
                    "limit": {"type": "integer", "default": 20},
                },
                "required": [],
            },
            handler=experiment_list,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="experiment_best_run",
            description="Get the best run for a given experiment and metric.",
            input_schema={
                "type": "object",
                "properties": {
                    "experiment_name": {"type": "string"},
                    "metric": {"type": "string"},
                    "minimize": {"type": "boolean", "default": False},
                },
                "required": ["experiment_name", "metric"],
            },
            handler=experiment_best_run,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="system_status",
            description="Return system CPU, memory, disk usage, Python version, and profile.",
            input_schema={
                "type": "object",
                "properties": {},
                "required": [],
            },
            handler=system_status,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="engine_health",
            description="Check health of configured compute engines.",
            input_schema={
                "type": "object",
                "properties": {},
                "required": [],
            },
            handler=engine_health,
            category="platform",
            operation="read_status",
        )
    )
    registry.register(
        ToolDefinition(
            name="sync_status",
            description="Return offline/online cloud sync queue status.",
            input_schema={
                "type": "object",
                "properties": {},
                "required": [],
            },
            handler=sync_status,
            category="platform",
            operation="read_status",
        )
    )
