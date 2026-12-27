"""
4-zone permission model for AI agent operations in Aimran Data Science Lab.
"""

from __future__ import annotations

import enum
import logging
from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from src.aimran_config import AgentPermissionsConfig

logger = logging.getLogger(__name__)


class PermissionZone(str, enum.Enum):
    """Security zones governing AI agent tool execution."""

    GREEN = "green"  # always allowed, no prompt
    YELLOW = "yellow"  # auto-snapshot then proceed without prompt
    ORANGE = "orange"  # requires explicit user confirmation
    RED = "red"  # always denied


class PermissionDeniedError(Exception):
    """Raised when an agent attempts a RED-zone operation."""

    def __init__(self, operation: str, reason: str = "") -> None:
        """Initialise with the denied operation name and optional reason."""
        super().__init__(f"Operation '{operation}' is in RED zone and is always denied. {reason}")
        self.operation = operation


class PermissionBoundary:
    """
    Enforces the 4-zone permission model for AI agent operations.

    Zone mapping is loaded from AgentPermissionsConfig:
      "always"   → GREEN
      "snapshot" → YELLOW
      "confirm"  → ORANGE
      "deny"     → RED

    Shell commands are classified by content:
      - read-only (git status, ls, cat, echo, python --version …) → GREEN
      - write commands (pip install, npm, cargo build …) → ORANGE
      - dangerous (rm -rf, DROP, format, del /f …) → RED
    """

    # Read-only shell command prefixes/patterns (GREEN zone)
    _READ_ONLY_COMMANDS = frozenset(
        [
            "git status",
            "git log",
            "git diff",
            "git show",
            "git branch",
            "ls",
            "dir",
            "cat",
            "type",
            "echo",
            "pwd",
            "which",
            "where",
            "python --version",
            "python -c",
            "pip list",
            "pip show",
            "pytest",
            "python -m pytest",
        ]
    )

    # Dangerous shell fragments (RED zone — checked as substrings)
    _DANGEROUS_FRAGMENTS = frozenset(
        [
            "rm -rf",
            "del /f",
            "format c",
            "DROP TABLE",
            "DROP DATABASE",
            "git push --force",
            "git reset --hard",
            "> /dev/null",
            "rmdir /s",
        ]
    )

    _KNOWN_OPERATIONS = frozenset(
        [
            "file_read",
            "file_write",
            "file_delete",
            "file_create",
            "shell_read_only",
            "shell_write",
            "shell_dangerous",
            "model_train",
            "model_delete",
            "model_promote",
            "config_modify",
        ]
    )

    def __init__(self, config: AgentPermissionsConfig) -> None:
        """Initialise the boundary from an ``AgentPermissionsConfig`` instance."""
        self._config = config

    def zone_for(self, operation: str) -> PermissionZone:
        """
        Return the PermissionZone for a named operation.

        Recognised operations: file_read, file_write, file_delete, file_create,
        shell_read_only, shell_write, shell_dangerous, model_train, model_delete,
        model_promote, config_modify.

        For shell commands, use classify_shell_command() instead.
        """
        try:
            op = str(operation).strip()
            if op in self._KNOWN_OPERATIONS and hasattr(self._config, op):
                raw_value = str(getattr(self._config, op))
                return self._config_value_to_zone(raw_value)
            logger.warning("Unrecognised operation %r; defaulting to ORANGE zone", operation)
            return PermissionZone.ORANGE
        except Exception as exc:
            logger.warning("zone_for(%r) failed: %s", operation, exc)
            return PermissionZone.ORANGE

    def classify_shell_command(self, command: str) -> PermissionZone:
        """
        Classify an arbitrary shell command string into a permission zone.

        1. Check for DANGEROUS_FRAGMENTS → RED
        2. Check if starts with a READ_ONLY_COMMANDS prefix → GREEN (shell_read_only zone)
        3. Default → ORANGE (shell_write zone)
        """
        try:
            cmd_stripped = str(command).strip()
            if not cmd_stripped:
                return self.zone_for("shell_read_only")

            cmd_lower = cmd_stripped.lower()
            for fragment in self._DANGEROUS_FRAGMENTS:
                if fragment.lower() in cmd_lower:
                    return PermissionZone.RED

            for prefix in self._READ_ONLY_COMMANDS:
                prefix_lower = prefix.lower()
                if cmd_lower == prefix_lower or cmd_lower.startswith(prefix_lower + " "):
                    return self.zone_for("shell_read_only")

            return self.zone_for("shell_write")
        except Exception as exc:
            logger.warning("classify_shell_command failed: %s", exc)
            return PermissionZone.ORANGE

    def check(self, operation: str, context: dict[str, Any] | None = None) -> PermissionZone:
        """Return the zone for an operation, using context for shell commands."""
        try:
            if operation == "shell_exec" and context and "command" in context:
                return self.classify_shell_command(str(context["command"]))
            return self.zone_for(operation)
        except Exception as exc:
            logger.warning("Permission check failed for %r: %s", operation, exc)
            return PermissionZone.ORANGE

    def assert_allowed(
        self, operation: str, context: dict[str, Any] | None = None
    ) -> PermissionZone:
        """
        Check permission and raise PermissionDeniedError if RED.
        Returns the zone otherwise (for YELLOW/ORANGE handling by caller).
        """
        zone = self.check(operation, context)
        if zone == PermissionZone.RED:
            raise PermissionDeniedError(operation)
        return zone

    @staticmethod
    def _config_value_to_zone(value: str) -> PermissionZone:
        """Map aimran.toml permission string to PermissionZone."""
        return {
            "always": PermissionZone.GREEN,
            "snapshot": PermissionZone.YELLOW,
            "confirm": PermissionZone.ORANGE,
            "deny": PermissionZone.RED,
        }.get(value, PermissionZone.ORANGE)
