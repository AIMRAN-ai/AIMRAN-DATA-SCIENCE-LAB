"""
Snapshot MCP tools: list snapshots, restore files, view diffs, and rollback sessions.
"""

from __future__ import annotations

import logging
from typing import Any

from src.aimran_config import get_config
from src.mcp.project import resolve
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


def _in_project(snapshot: dict[str, Any] | None) -> bool:
    try:
        return snapshot is not None and bool(resolve(str(snapshot["file_path"])))
    except ValueError:
        return False


def snapshot_restore(snapshot_id: int) -> ToolResult:
    """Restore a file from a snapshot by ID."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        path = get_config().sqlite_path
        snapshot = SQLiteBackend(path).snapshot_get(snapshot_id)
        if snapshot is None or not _in_project(snapshot):
            return ToolResult.error(f"There is no snapshot {snapshot_id} of a file in this project")
        engine = SnapshotEngine(path)
        redo_id = engine.snapshot(snapshot["file_path"])
        if redo_id <= 0 or not engine.restore(snapshot_id):
            return ToolResult.error(f"Failed to restore snapshot {snapshot_id}")
        return ToolResult.ok(f"Restored snapshot {snapshot_id} (snapshot_id={redo_id})")
    except Exception as exc:
        logger.warning("snapshot_restore failed for %s: %s", snapshot_id, exc)
        return ToolResult.error(str(exc))


def snapshot_diff(snapshot_id: int) -> ToolResult:
    """Return a unified diff between a snapshot and the current file on disk."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        path = get_config().sqlite_path
        if not _in_project(SQLiteBackend(path).snapshot_get(snapshot_id)):
            return ToolResult.error(f"There is no snapshot {snapshot_id} of a file in this project")
        diff_str = SnapshotEngine(path).diff(snapshot_id)
        if not diff_str:
            return ToolResult.ok("No diff available")
        return ToolResult.ok(diff_str)
    except Exception as exc:
        logger.warning("snapshot_diff failed for %s: %s", snapshot_id, exc)
        return ToolResult.error(str(exc))


def session_rollback(session_id: str) -> ToolResult:
    """Return every file changed in *session_id* to how it was before that session."""
    try:
        from src.agent.snapshot_engine import SnapshotEngine

        if not session_id:
            return ToolResult.error("Give the session_id that was used for the changes.")
        path = get_config().sqlite_path
        engine = SnapshotEngine(path)
        rows = SQLiteBackend(path).snapshot_list(session_id=session_id, limit=10_000)
        first = {row["file_path"]: int(row["id"]) for row in rows if _in_project(row)}
        restored = [
            file
            for file, saved in first.items()
            if engine.snapshot(file) > 0 and engine.restore(saved)
        ]
        text = f"Rolled back {len(restored)} of {len(first)} file(s) from session {session_id}"
        return ToolResult.ok(text) if len(restored) == len(first) else ToolResult.error(text)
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
            operation="file_read",
            paths=("file_path",),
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
            operation="file_write",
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
            operation="file_read",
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
            operation="file_write",
        )
    )
