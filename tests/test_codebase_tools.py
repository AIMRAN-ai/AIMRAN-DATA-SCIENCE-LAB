"""Regression tests for direct process execution."""

import subprocess
from unittest.mock import patch

from src.mcp.tools.codebase import shell_exec


def test_command_uses_no_interpreter():
    with patch("src.mcp.tools.codebase.subprocess.run") as run:
        run.return_value = subprocess.CompletedProcess([], 0, stdout="ok", stderr="")
        result = shell_exec("git status")
        assert not result.is_error
        assert run.call_args.kwargs["shell"] is False


def test_empty_command_is_rejected():
    with patch("src.mcp.tools.codebase.subprocess.run") as run:
        assert shell_exec(" ").is_error
        run.assert_not_called()
