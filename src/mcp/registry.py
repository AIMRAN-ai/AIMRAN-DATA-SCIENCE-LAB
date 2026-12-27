"""
Central registry and data structures for MCP tools.
"""
from __future__ import annotations

import json
import logging
from dataclasses import dataclass
from typing import Any, Callable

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
        Call a registered tool by name.

        Returns a ToolResult.error if the tool is not found or the handler raises.
        """
        tool = self._tools.get(name)
        if tool is None:
            return ToolResult.error(
                f"Unknown tool: '{name}'. Available: {list(self._tools)}"
            )
        try:
            return tool.handler(**arguments)
        except TypeError as exc:
            return ToolResult.error(f"Invalid arguments for '{name}': {exc}")
        except Exception as exc:
            logger.warning("Tool '%s' raised: %s", name, exc)
            return ToolResult.error(str(exc))

    def __len__(self) -> int:
        return len(self._tools)
