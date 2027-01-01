"""
Codebase MCP tools: file operations, directory tree, shell execution, and git.
"""

from __future__ import annotations

import fnmatch
import logging
import os
import re
import shlex
import subprocess
from pathlib import Path
from typing import Any

from src.agent.permissions import PermissionBoundary, PermissionZone
from src.aimran_config import AgentPermissionsConfig, get_config
from src.mcp.project import git_paths, is_protected
from src.mcp.registry import ToolDefinition, ToolRegistry, ToolResult

logger = logging.getLogger(__name__)

_SKIP_DIRS = frozenset(["__pycache__", ".git", "env", "env1", "env2", "node_modules"])


def file_read(
    path: str,
    start_line: int | None = None,
    end_line: int | None = None,
) -> ToolResult:
    """Read a file and return line-numbered contents."""
    try:
        file_path = Path(path)
        if not file_path.exists():
            return ToolResult.error(f"File not found: {path}")
        if not file_path.is_file():
            return ToolResult.error(f"Path is not a file: {path}")

        text = file_path.read_text(encoding="utf-8", errors="replace")
        lines = text.splitlines()

        start_idx = max(0, (start_line - 1)) if start_line is not None else 0
        end_idx = min(len(lines), end_line) if end_line is not None else len(lines)

        selected = lines[start_idx:end_idx]
        numbered = [f"{idx:>6}\t{line}" for idx, line in enumerate(selected, start=start_idx + 1)]
        return ToolResult.ok("\n".join(numbered))
    except Exception as exc:
        logger.warning("file_read failed for %s: %s", path, exc)
        return ToolResult.error(str(exc))


def file_write(
    path: str,
    content: str,
    session_id: str = "",
) -> ToolResult:
    """Write content to a file after saving a snapshot, which undoes the change."""
    try:
        file_path = Path(path)
        from src.agent.snapshot_engine import SnapshotEngine

        engine = SnapshotEngine(db_path=get_config().sqlite_path, session_id=session_id)
        snapshot_id = engine.snapshot(str(file_path), operation="edit")
        if snapshot_id <= 0:
            return ToolResult.error(
                "The file wasn't changed, because its undo copy couldn't be saved."
            )

        if file_path.parent:
            file_path.parent.mkdir(parents=True, exist_ok=True)
        file_path.write_text(content, encoding="utf-8")
        return ToolResult.ok(f"Wrote {len(content)} chars to {path} (snapshot_id={snapshot_id})")
    except Exception as exc:
        logger.warning("file_write failed for %s: %s", path, exc)
        return ToolResult.error(str(exc))


def file_search(
    pattern: str,
    path: str = ".",
    include: str = "*.py",
    max_results: int = 50,
) -> ToolResult:
    """Search files matching *include* glob for case-insensitive regex *pattern*."""
    try:
        regex = re.compile(pattern, re.IGNORECASE)
        root_path = Path(path)
        if not root_path.exists():
            return ToolResult.error(f"Search path does not exist: {path}")

        matches: list[str] = []
        for dirpath, dirnames, filenames in os.walk(root_path):
            dirnames[:] = [d for d in dirnames if d not in _SKIP_DIRS and not is_protected(d)]
            for fname in sorted(filenames):
                if not fnmatch.fnmatch(fname, include):
                    continue
                fpath = Path(dirpath) / fname
                if is_protected(fname) or fpath.is_symlink():
                    continue
                try:
                    lines = fpath.read_text(encoding="utf-8", errors="replace").splitlines()
                except Exception:
                    continue
                for lineno, line_content in enumerate(lines, start=1):
                    if regex.search(line_content):
                        matches.append(f"{fpath}:{lineno}: {line_content}")
                        if len(matches) >= max_results:
                            return ToolResult.ok("\n".join(matches))

        if not matches:
            return ToolResult.ok("No matches found.")
        return ToolResult.ok("\n".join(matches))
    except re.error as exc:
        return ToolResult.error(f"Invalid regex pattern '{pattern}': {exc}")
    except Exception as exc:
        logger.warning("file_search failed: %s", exc)
        return ToolResult.error(str(exc))


def file_tree(
    path: str = ".",
    depth: int = 3,
    include_hidden: bool = False,
) -> ToolResult:
    """Generate a directory tree representation up to *depth*."""
    try:
        root_path = Path(path)
        if not root_path.exists():
            return ToolResult.error(f"Path not found: {path}")
        if not root_path.is_dir():
            return ToolResult.error(f"Path is not a directory: {path}")

        lines: list[str] = [f"{root_path.name or str(root_path)}/"]

        def _walk(current: Path, prefix: str, current_depth: int) -> None:
            if current_depth > depth:
                return
            try:
                entries = sorted(
                    current.iterdir(),
                    key=lambda p: (not p.is_dir(), p.name.lower()),
                )
            except PermissionError:
                return

            filtered: list[Path] = []
            for entry in entries:
                if entry.name in _SKIP_DIRS or is_protected(entry.name) or entry.is_symlink():
                    continue
                if not include_hidden and entry.name.startswith("."):
                    continue
                filtered.append(entry)

            for idx, entry in enumerate(filtered):
                is_last = idx == len(filtered) - 1
                connector = "└── " if is_last else "├── "
                suffix = "/" if entry.is_dir() else ""
                lines.append(f"{prefix}{connector}{entry.name}{suffix}")
                if entry.is_dir() and current_depth < depth:
                    next_prefix = prefix + ("    " if is_last else "│   ")
                    _walk(entry, next_prefix, current_depth + 1)

        _walk(root_path, "", 1)
        return ToolResult.ok("\n".join(lines))
    except Exception as exc:
        logger.warning("file_tree failed for %s: %s", path, exc)
        return ToolResult.error(str(exc))


def shell_exec(
    command: str,
    cwd: str = ".",
    timeout: int = 30,
) -> ToolResult:
    """Execute a shell command that the tool registry has allowed."""
    try:
        # Windows CreateProcess handles native command lines. On POSIX, split
        # quoted arguments without evaluating shell expressions.
        args = command if os.name == "nt" else shlex.split(command)
        if not command.strip() or not args:
            return ToolResult.error("An executable is required")
        proc = subprocess.run(
            args,
            shell=False,
            capture_output=True,
            text=True,
            timeout=timeout,
            cwd=cwd,
        )
        combined = (proc.stdout or "") + (proc.stderr or "")
        output = combined[:10_000].strip()
        if proc.returncode != 0 and not output:
            output = f"Command exited with code {proc.returncode}"
        return ToolResult.ok(output)
    except subprocess.TimeoutExpired:
        return ToolResult.error(f"Command timed out after {timeout}s")
    except Exception as exc:
        logger.warning("shell_exec failed: %s", exc)
        return ToolResult.error(str(exc))


def git_status() -> ToolResult:
    """Run `git --no-pager status` and return the output."""
    try:
        proc = subprocess.run(
            ["git", "--no-pager", "status"],
            capture_output=True,
            text=True,
            timeout=15,
        )
        combined = ((proc.stdout or "") + (proc.stderr or "")).strip()
        if proc.returncode != 0:
            return ToolResult.error(combined or "git status failed")
        return ToolResult.ok(combined)
    except Exception as exc:
        logger.warning("git_status failed: %s", exc)
        return ToolResult.error(str(exc))


def git_diff(staged: bool = False) -> ToolResult:
    """Run `git --no-pager diff` (or `--cached` when *staged* is True) without protected files."""
    try:
        cmd = ["git", "--no-pager", "diff"]
        if staged:
            cmd.append("--cached")
        proc = subprocess.run(
            cmd + git_paths(),
            capture_output=True,
            text=True,
            timeout=15,
        )
        combined = (proc.stdout or "") + (proc.stderr or "")
        if proc.returncode != 0:
            return ToolResult.error(combined.strip() or "git diff failed")
        return ToolResult.ok(combined[:20_000])
    except Exception as exc:
        logger.warning("git_diff failed: %s", exc)
        return ToolResult.error(str(exc))


def _write_operation(arguments: dict[str, Any]) -> str:
    path = Path(str(arguments.get("path")))
    if path.name.lower() == "aimran.toml":
        return "config_modify"
    return "file_write" if path.exists() else "file_create"


def _shell_operation(arguments: dict[str, Any]) -> str:
    boundary = PermissionBoundary(AgentPermissionsConfig())
    zone = boundary.classify_shell_command(str(arguments.get("command", "")))
    return {
        PermissionZone.GREEN: "shell_read_only",
        PermissionZone.RED: "shell_dangerous",
    }.get(zone, "shell_write")


def register_codebase_tools(registry: ToolRegistry) -> None:
    """Register all codebase tools in *registry*."""
    registry.register(
        ToolDefinition(
            name="file_read",
            description="Read a file with optional start/end line range.",
            input_schema={
                "type": "object",
                "properties": {
                    "path": {"type": "string"},
                    "start_line": {"type": "integer"},
                    "end_line": {"type": "integer"},
                },
                "required": ["path"],
            },
            handler=file_read,
            category="codebase",
            operation="file_read",
            paths=("path",),
        )
    )
    registry.register(
        ToolDefinition(
            name="file_write",
            description="Write UTF-8 content to a file with automatic pre-edit snapshot.",
            input_schema={
                "type": "object",
                "properties": {
                    "path": {"type": "string"},
                    "content": {"type": "string"},
                    "session_id": {"type": "string", "default": ""},
                },
                "required": ["path", "content"],
            },
            handler=file_write,
            category="codebase",
            operation=_write_operation,
            paths=("path",),
        )
    )
    registry.register(
        ToolDefinition(
            name="file_search",
            description="Search files using a case-insensitive regular expression.",
            input_schema={
                "type": "object",
                "properties": {
                    "pattern": {"type": "string"},
                    "path": {"type": "string", "default": "."},
                    "include": {"type": "string", "default": "*.py"},
                    "max_results": {"type": "integer", "default": 50},
                },
                "required": ["pattern"],
            },
            handler=file_search,
            category="codebase",
            operation="file_read",
            paths=("path",),
        )
    )
    registry.register(
        ToolDefinition(
            name="file_tree",
            description="Generate a directory tree structure.",
            input_schema={
                "type": "object",
                "properties": {
                    "path": {"type": "string", "default": "."},
                    "depth": {"type": "integer", "default": 3},
                    "include_hidden": {"type": "boolean", "default": False},
                },
                "required": [],
            },
            handler=file_tree,
            category="codebase",
            operation="file_read",
            paths=("path",),
        )
    )
    registry.register(
        ToolDefinition(
            name="shell_exec",
            description="Run one executable with arguments. Shell syntax is unsupported.",
            input_schema={
                "type": "object",
                "properties": {
                    "command": {"type": "string"},
                    "cwd": {"type": "string", "default": "."},
                    "timeout": {"type": "integer", "default": 30},
                },
                "required": ["command"],
            },
            handler=shell_exec,
            category="codebase",
            operation=_shell_operation,
            paths=("cwd",),
        )
    )
    registry.register(
        ToolDefinition(
            name="git_status",
            description="Return the working tree status via git status.",
            input_schema={
                "type": "object",
                "properties": {},
                "required": [],
            },
            handler=git_status,
            category="codebase",
            operation="shell_read_only",
        )
    )
    registry.register(
        ToolDefinition(
            name="git_diff",
            description=(
                "Return git diff output (unstaged or staged). "
                "Changes in protected files, such as .env and databases, are left out."
            ),
            input_schema={
                "type": "object",
                "properties": {
                    "staged": {"type": "boolean", "default": False},
                },
                "required": [],
            },
            handler=git_diff,
            category="codebase",
            operation="shell_read_only",
        )
    )
