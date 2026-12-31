"""
Central registry and data structures for MCP tools.
"""

from __future__ import annotations

import json
import logging
from dataclasses import dataclass
from typing import Any, Callable

from src.agent.permissions import PermissionBoundary, PermissionZone
from src.aimran_config import get_config
from src.mcp.project import resolve

logger = logging.getLogger(__name__)


@dataclass
class ToolResult:
    """Result returned by every MCP tool handler."""

    content: list[dict[str, Any]]  # [{"type": "text", "text": "..."}]
    is_error: bool = False

    @classmethod
    def ok(cls, text: str) -> ToolResult:
        """Create a successful text ToolResult."""
        return cls(content=[{"type": "text", "text": text}])

    @classmethod
    def error(cls, text: str) -> ToolResult:
        """Create an error ToolResult."""
        return cls(content=[{"type": "text", "text": f"Error: {text}"}], is_error=True)

    @classmethod
    def json(cls, data: Any) -> ToolResult:
        """Serialise *data* to JSON and return as a text result."""
        return cls(
            content=[
                {
                    "type": "text",
                    "text": json.dumps(data, indent=2, default=str),
                }
            ]
        )


@dataclass
class ToolDefinition:
    """Describes a single MCP tool: its schema and handler function."""

    name: str
    description: str
    input_schema: dict[str, Any]  # JSON Schema object for the 'arguments' parameter
    handler: Callable[..., ToolResult]
    category: str = "general"
    # What the call does, as named in [ai_agent.permissions], or a function that tells from the
    # arguments. "read_status" is for reading that has no setting. Without one, calls are refused.
    operation: str | Callable[[dict[str, Any]], str] = ""
    paths: tuple[str, ...] = ()  # arguments that name a file or folder in the project


class ToolRegistry:
    """
    Central registry of all MCP tools.

    Tools are registered via register() and looked up by name in call().
    """

    def __init__(self) -> None:
        self._tools: dict[str, ToolDefinition] = {}

    def register(self, tool: ToolDefinition) -> None:
        """Register a tool, overwriting any existing entry with the same name."""
        self._tools[tool.name] = tool
        logger.debug("ToolRegistry: registered tool '%s'", tool.name)

    def get(self, name: str) -> ToolDefinition | None:
        """Return a registered ToolDefinition by name, or None."""
        return self._tools.get(name)

    def list_tools(self) -> list[dict[str, Any]]:
        """Return MCP-format tool descriptors for the tools/list response."""
        return [
            {
                "name": t.name,
                "description": t.description,
                "inputSchema": t.input_schema,
            }
            for t in self._tools.values()
        ]

    def call(self, name: str, arguments: dict[str, Any]) -> ToolResult:
        """
        Call a registered tool by name, if permissions allow it.

        Permissions and paths are checked here, so that no tool can forget to. Returns a
        ToolResult.error if the call is refused, the tool is not found or the handler raises.
        """
        tool = self._tools.get(name)
        if tool is None:
            return ToolResult.error(f"Unknown tool: '{name}'. Available: {list(self._tools)}")
        try:
            arguments = dict(arguments)
            for path in tool.paths:
                if arguments.get(path) is None:
                    arguments[path] = tool.input_schema["properties"][path].get("default")
                if arguments[path] is not None:
                    arguments[path] = str(resolve(arguments[path]))
            operation = (
                tool.operation if isinstance(tool.operation, str) else tool.operation(arguments)
            )
            if operation != "read_status":
                zone = PermissionBoundary(get_config().ai_agent.permissions).zone_for(operation)
                if zone == PermissionZone.RED:
                    return ToolResult.error(f"'{name}' is not allowed for AI here.")
                if zone == PermissionZone.ORANGE:
                    return ToolResult.error(
                        f"'{name}' needs a person's approval, which this server can't ask for. "
                        "The person can do it, or use the AIMRAN workbench, which asks."
                    )
            return tool.handler(**arguments)
        except TypeError as exc:
            return ToolResult.error(f"Invalid arguments for '{name}': {exc}")
        except Exception as exc:
            logger.warning("Tool '%s' raised: %s", name, exc)
            return ToolResult.error(str(exc))

    def __len__(self) -> int:
        return len(self._tools)
