"""
MCP (Model Context Protocol) Tool Server for Aimran Data Science Lab (Pillar C).

Provides a FastAPI-based JSON-RPC 2.0 server on :8900 that exposes
platform-aware tools to any MCP-compatible AI agent (Zed, Claude, Cursor, etc.).

Tool categories:
  Codebase tools  — file_read, file_write, file_search, file_tree,
                    shell_exec, git_status, git_diff
  Platform tools  — model_list, model_champion, model_promote,
                    experiment_list, experiment_best_run,
                    system_status, engine_health, sync_status
  Snapshot tools  — snapshot_list, snapshot_restore, snapshot_diff,
                    session_rollback

Start the server::

    uvicorn src.mcp.server:app --host 127.0.0.1 --port 8900

Every request needs ``Authorization: Bearer <secret>``. The secret is ``AIMRAN_MCP_TOKEN``, or
``mcp.token`` next to the database, which the server makes on first use. Tools stay inside the
folder the server was started in. Actions set to "confirm" in ``[ai_agent.permissions]`` are
refused, because this server can't ask anyone. The workbench's own MCP server can.

Or via CLI::

    python cli.py lab   # starts MCP server automatically alongside FastAPI
"""

from __future__ import annotations

import logging

from src.mcp.registry import ToolDefinition, ToolRegistry, ToolResult
from src.mcp.server import app, create_mcp_app

logger = logging.getLogger(__name__)

__all__ = ["app", "create_mcp_app", "ToolRegistry", "ToolDefinition", "ToolResult"]
