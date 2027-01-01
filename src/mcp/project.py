"""
Which files the MCP tools may touch: those in the project, except secrets and databases.
"""

from __future__ import annotations

import fnmatch
from pathlib import Path

# The workbench has the same list in LabWorkspace.cs.
_PROTECTED = (
    ".env*",
    ".git",
    ".ssh",
    ".secrets*",
    ".npmrc",
    ".pypirc",
    "credentials",
    "credentials.*",
    "id_rsa*",
    "id_ed25519*",
    "id_ecdsa*",
    "*.pem",
    "*.key",
    "*.pfx",
    "*.p12",
    "*.kdbx",
    "*.token",
    "*.db",
    "*.db-*",
    "*.sqlite",
    "*.sqlite3",
    "*.sqlite-*",
    "*.sqlite3-*",
)


def is_protected(name: str) -> bool:
    """True for names that usually hold passwords, keys or the platform's own data."""
    # Windows ignores dots and spaces at the end, and opens a file by what is before a colon.
    plain = name.split(":")[0].rstrip(". ").lower()
    return any(fnmatch.fnmatchcase(plain, pattern) for pattern in _PROTECTED)


def git_paths() -> list[str]:
    """Arguments that keep a Git command to the project's files, without the protected ones."""
    protected = [f"**/{name}{inside}" for name in _PROTECTED for inside in ("", "/**")]
    return ["--", ".", *(f":(exclude,icase,glob){path}" for path in protected)]


def resolve(path: str) -> Path:
    """Return the full path of a file or folder in the project, or raise ValueError."""
    if not isinstance(path, str) or not path.strip() or "\0" in path:
        raise ValueError("Give a file or folder path.")
    root = Path.cwd().resolve()
    full = (root / path).resolve()
    if full != root and root not in full.parents:
        raise ValueError(f"{path} is outside the project, so it can't be used here.")
    for name in full.relative_to(root).parts + tuple(p for p in Path(path).parts if p != ".."):
        if is_protected(name):
            raise ValueError(f"{name} is protected, because files like it hold secrets or data.")
    return full
