"""
FastAPI application implementing the MCP (Model Context Protocol) HTTP transport.
"""

from __future__ import annotations

import logging
import os
import secrets
from contextlib import asynccontextmanager
from datetime import datetime, timezone
from typing import Any, AsyncGenerator, Awaitable, Callable
from urllib.parse import urlsplit

from fastapi import FastAPI, Request, Response
from fastapi.responses import JSONResponse
from pydantic import BaseModel

from src.aimran_config import get_config
from src.mcp.registry import ToolRegistry
from src.mcp.tools import (
    register_codebase_tools,
    register_platform_tools,
    register_snapshot_tools,
)
from src.repositories.factory import get_repositories

logger = logging.getLogger(__name__)

_registry = ToolRegistry()


_LOCAL_HOSTS = frozenset(["127.0.0.1", "localhost", "::1"])


def access_token() -> str:
    """Return the secret callers must send: AIMRAN_MCP_TOKEN, or one kept next to the database."""
    if token := os.environ.get("AIMRAN_MCP_TOKEN"):
        return token
    path = get_config().sqlite_path.parent / "mcp.token"
    path.parent.mkdir(parents=True, exist_ok=True)
    try:
        with open(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w") as file:
            file.write(secrets.token_hex(32))
    except FileExistsError:
        pass
    if token := path.read_text().strip():
        return token
    raise RuntimeError(f"{path} is empty. Delete it and start the server again.")


def _refusal(request: Request) -> int | None:
    """Return the status to refuse a request with, or None to let it through."""
    # A web page can reach this computer's ports, but can't hide its origin or the name it used.
    if urlsplit(f"//{request.headers.get('host', '')}").hostname not in _LOCAL_HOSTS:
        return 403
    origin = request.headers.get("origin")
    if origin is not None and urlsplit(origin).hostname not in _LOCAL_HOSTS:
        return 403
    if request.url.path == "/health":
        return None
    scheme, _, sent = request.headers.get("authorization", "").partition(" ")
    if scheme.lower() != "bearer" or not secrets.compare_digest(
        sent.strip().encode(), access_token().encode()
    ):
        return 401
    return None


class MCPRequest(BaseModel):
    """JSON-RPC 2.0 request envelope for MCP calls."""

    jsonrpc: str = "2.0"
    id: int | str | None = None
    method: str
    params: dict[str, Any] | None = None


def _populate_registry(registry: ToolRegistry) -> None:
    """Register all codebase, platform, and snapshot tools into *registry*."""
    register_codebase_tools(registry)
    register_platform_tools(registry)
    register_snapshot_tools(registry)


_populate_registry(_registry)


@asynccontextmanager
async def _lifespan(app: FastAPI) -> AsyncGenerator[None, None]:
    """Initialise config, repositories, and MCP tool registry on startup."""
    config = get_config()
    get_repositories(config)
    _populate_registry(_registry)
    access_token()  # So that whoever sets up a tool can read it.
    logger.info("MCP Tool Server ready with %d tools on :8900", len(_registry))
    yield


def create_mcp_app() -> FastAPI:
    """Factory that creates and configures the MCP FastAPI app."""
    mcp_app = FastAPI(
        title="Aimran MCP Tool Server",
        description="Model Context Protocol tool server for AI agent integration",
        version="3.0.0",
        lifespan=_lifespan,
    )

    @mcp_app.middleware("http")
    async def guard(
        request: Request, call_next: Callable[[Request], Awaitable[Response]]
    ) -> Response:
        """Turn away requests without the secret, and those that come from web pages."""
        try:
            status = _refusal(request)
        except ValueError:
            status = 400
        if status is None:
            return await call_next(request)
        headers = {"WWW-Authenticate": "Bearer"} if status == 401 else None
        return JSONResponse({"error": "Request refused"}, status_code=status, headers=headers)

    @mcp_app.get("/")
    async def server_info() -> dict[str, Any]:
        """Return MCP server discovery metadata."""
        return {
            "name": "aimran-mcp",
            "version": "3.0.0",
            "protocolVersion": "2024-11-05",
            "tool_count": len(_registry),
            "timestamp": datetime.now(timezone.utc).isoformat(),
        }

    @mcp_app.get("/health")
    async def health() -> dict[str, Any]:
        """Health check endpoint."""
        return {
            "status": "ok",
            "tool_count": len(_registry),
            "server": "aimran-mcp/3.0.0",
        }

    @mcp_app.get("/tools")
    async def list_tools_http() -> dict[str, Any]:
        """Convenience HTTP GET endpoint listing registered MCP tools."""
        return {"tools": _registry.list_tools(), "count": len(_registry)}

    @mcp_app.post("/")
    async def mcp_endpoint(request: MCPRequest) -> JSONResponse:
        """JSON-RPC 2.0 dispatcher for MCP methods."""
        req_id = request.id
        method = request.method
        params = request.params or {}

        if method == "initialize":
            return JSONResponse(
                content={
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {
                        "protocolVersion": "2024-11-05",
                        "serverInfo": {
                            "name": "aimran-mcp",
                            "version": "3.0.0",
                        },
                        "capabilities": {
                            "tools": {"listChanged": False},
                        },
                    },
                }
            )

        if method == "tools/list":
            return JSONResponse(
                content={
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {"tools": _registry.list_tools()},
                }
            )

        if method == "tools/call":
            tool_name = params.get("name", "")
            arguments = params.get("arguments") or {}
            if not isinstance(arguments, dict):
                result = _registry.call(tool_name, {})
            else:
                result = _registry.call(tool_name, arguments)
            return JSONResponse(
                content={
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {
                        "content": result.content,
                        "isError": result.is_error,
                    },
                }
            )

        return JSONResponse(
            content={
                "jsonrpc": "2.0",
                "id": req_id,
                "error": {
                    "code": -32601,
                    "message": f"Method not found: {method}",
                },
            }
        )

    return mcp_app


app = create_mcp_app()
