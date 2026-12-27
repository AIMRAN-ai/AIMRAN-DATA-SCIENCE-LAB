"""
Snapshot MCP tools: list snapshots, restore files, view diffs, and rollback sessions.
"""
from __future__ import annotations

import logging

from src.aimran_config import get_config
from src.mcp.registry import ToolDefinition, ToolRegistry, ToolResult
from src.repositories.backends.sqlite_backend import SQLiteBackend

logger = logging.getLogger(__name__)


def snapshot_list(
    file_path: str | None = None,
    session_id: str | None = None,
    limit: int = 20,
) -> ToolResult:
    """List file snapshots filtered by path or session ID."""
    try:
        cfg = get_config()
        rows = SQLiteBackend(cfg.sqlite_path).snapshot_list(
            file_path=file_path, session_id=session_id, limit=limit
        )
        payload = [
            {
                "id": r.get("id"),
                "file_path": r.get("file_path"),
                "operation": r.get("operation"),
                "created_at": r.get("created_at"),
                "content_hash": r.get("content_hash"),
            }
            for r in rows
        ]
        return ToolResult.json(payload)
    except Exception as exc:
        logger.warning("snapshot_list failed: %s", exc)
        return ToolResult.error(str(exc))


def snapshot_restore(snapshot_id: int) -> ToolResult:
    """Restore a file from a snapshot by ID."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        cfg = get_config()
        ok = SnapshotEngine(cfg.sqlite_path).restore(snapshot_id)
        if not ok:
            return ToolResult.error(f"Failed to restore snapshot {snapshot_id}")
        return ToolResult.ok(f"Restored snapshot {snapshot_id}")
    except Exception as exc:
        logger.warning("snapshot_restore failed for %s: %s", snapshot_id, exc)
        return ToolResult.error(str(exc))


def snapshot_diff(snapshot_id: int) -> ToolResult:
    """Return a unified diff between a snapshot and the current file on disk."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        cfg = get_config()
        diff_str = SnapshotEngine(cfg.sqlite_path).diff(snapshot_id)
        if not diff_str:
            return ToolResult.ok("No diff available")
        return ToolResult.ok(diff_str)
    except Exception as exc:
        logger.warning("snapshot_diff failed for %s: %s", snapshot_id, exc)
        return ToolResult.error(str(exc))


def session_rollback(session_id: str) -> ToolResult:
    """Roll back all file modifications recorded in *session_id*."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        cfg = get_config()
        count = SnapshotEngine(cfg.sqlite_path).undo_session(session_id)
        return ToolResult.ok(
            f"Rolled back {count} file(s) from session {session_id}"
        )
    except Exception as exc:
        logger.warning("session_rollback failed for %s: %s", session_id, exc)
        return ToolResult.error(str(exc))


def register_snapshot_tools(registry: ToolRegistry) -> None:
    """Register all snapshot and undo tools in *registry*."""
    registry.register(
        ToolDefinition(
            name="snapshot_list",
            description="List pre-edit file snapshots filtered by path or session.",
            input_schema={
                "type": "object",
                "properties": {
                    "file_path": {"type": "string"},
                    "session_id": {"type": "string"},
                    "limit": {"type": "integer", "default": 20},
                },
                "required": [],
            },
            handler=snapshot_list,
            category="snapshot",
        )
    )
    registry.register(
        ToolDefinition(
            name="snapshot_restore",
            description="Restore a file to a previous snapshot.",
            input_schema={
                "type": "object",
                "properties": {
                    "snapshot_id": {"type": "integer"},
                },
                "required": ["snapshot_id"],
            },
            handler=snapshot_restore,
            category="snapshot",
        )
    )
    registry.register(
        ToolDefinition(
            name="snapshot_diff",
            description="Compute diff between a snapshot and current file on disk.",
            input_schema={
                "type": "object",
                "properties": {
                    "snapshot_id": {"type": "integer"},
                },
                "required": ["snapshot_id"],
            },
            handler=snapshot_diff,
            category="snapshot",
        )
    )
    registry.register(
        ToolDefinition(
            name="session_rollback",
            description="Roll back all file changes made during an agent session.",
            input_schema={
                "type": "object",
                "properties": {
                    "session_id": {"type": "string"},
                },
                "required": ["session_id"],
            },
            handler=session_rollback,
            category="snapshot",
        )
    )
