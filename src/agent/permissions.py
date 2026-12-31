"""
4-zone permission model for AI agent operations in Aimran Data Science Lab.
"""

from __future__ import annotations

import enum
import logging
import re
import shlex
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
      - read-only (git status, git log --oneline, pip list …) → GREEN
      - dangerous (rm -rf, DROP, format, del /f …) → RED
      - everything else → ORANGE
    """

    # Commands that only read, and only things in the project (GREEN zone). Options outside
    # _HARMLESS_OPTION, such as --output or a path, make them ask like any other command.
    # So does a plain git diff, which shows protected files. The git_diff tool leaves them out.
    _READ_ONLY_COMMANDS = (
        "git status",
        "git log",
        "git diff --stat",
        "git diff --name-only",
        "git diff --name-status",
        "pwd",
        "python --version",
        "pip list",
    )
    _HARMLESS_OPTION = re.compile(
        r"-s|--short|--oneline|--stat|--name-only|--name-status|--staged|--cached|--graph|-\d+"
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
        2. Check for a READ_ONLY_COMMANDS entry with harmless options → GREEN (shell_read_only zone)
        3. Default → ORANGE (shell_write zone)
        """
        try:
            cmd_stripped = str(command).strip()
            if not cmd_stripped:
                return self.zone_for("shell_read_only")

            cmd_lower = " ".join(cmd_stripped.lower().split())
            for fragment in self._DANGEROUS_FRAGMENTS:
                if fragment.lower() in cmd_lower:
                    return PermissionZone.RED

            try:
                words = shlex.split(cmd_stripped)
            except ValueError:
                return self.zone_for("shell_write")
            if self._destroys(words):
                return PermissionZone.RED

            for command_words in map(str.split, self._READ_ONLY_COMMANDS):
                rest = words[len(command_words) :]
                if words[: len(command_words)] == command_words and all(
                    self._HARMLESS_OPTION.fullmatch(word) for word in rest
                ):
                    return self.zone_for("shell_read_only")

            return self.zone_for("shell_write")
        except Exception as exc:
            logger.warning("classify_shell_command failed: %s", exc)
            return PermissionZone.ORANGE

    @staticmethod
    def _destroys(words: list[str]) -> bool:
        """True for deleting folders and for Git commands that lose work, in any spelling."""
        program = re.split(r"[/\\\\]", words[0].lower())[-1].removesuffix(".exe") if words else ""
        options = {word for word in words[1:] if word.startswith("-")}
        letters = {
            letter for word in options if not word.startswith("--") for letter in word[1:].lower()
        }
        if program == "rm":
            return "r" in letters or "--recursive" in options
        if program == "git" and "push" in words:
            return (
                "f" in letters
                or any(word.startswith("--force") for word in options)
                or any(word.startswith("+") for word in words)
            )
        return program == "git" and "reset" in words and "--hard" in options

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
