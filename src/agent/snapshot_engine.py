"""
Pre-edit file snapshot and undo journal engine for Aimran Data Science Lab.
"""
from __future__ import annotations

import difflib
import logging
from pathlib import Path
from typing import Any

from src.repositories.backends.sqlite_backend import SQLiteBackend

logger = logging.getLogger(__name__)


class SnapshotEngine:
    """
    Pre-edit file snapshot system for safe AI agent operations.

    Every file mutation triggers a snapshot that is stored in the
    ``file_snapshots`` SQLite table (content zlib-compressed, SHA-256 hashed).
    Provides undo at single-file, N-step, and whole-session granularity.

    Args:
        db_path:    Path to the SQLite database (must have file_snapshots table).
        session_id: Default session ID to attach to snapshots.
    """

    def __init__(self, db_path: str | Path, session_id: str = "") -> None:
        """Initialise the snapshot engine with a SQLite database path and session ID."""
        self._db_path = Path(db_path)
        self._session_id = session_id
        self._backend = SQLiteBackend(self._db_path)

    def snapshot(
        self,
        file_path: str | Path,
        operation: str = "edit",
        session_id: str | None = None,
    ) -> int:
        """
        Take a pre-edit snapshot of *file_path*.

        If the file does not exist (operation='create'), stores an empty snapshot
        so that undo can delete the created file.

        Returns:
            snapshot_id (> 0 on success, 0 on failure).
        """
        try:
            target = Path(file_path)
            effective_op = operation
            if target.is_file():
                content = target.read_bytes()
            else:
                content = b""
                if operation == "edit":
                    effective_op = "create"

            eff_session = session_id if session_id is not None else self._session_id
            return self._backend.snapshot_insert(
                file_path=str(file_path),
                content=content,
                session_id=eff_session,
                operation=effective_op,
            )
        except Exception as exc:
            logger.warning("snapshot failed for %s: %s", file_path, exc)
            return 0

    def restore(self, snapshot_id: int) -> bool:
        """
        Restore a file to the state captured in *snapshot_id*.

        For operation='create' snapshots (empty content): deletes the file.
        For operation='delete' snapshots: recreates the file.
        For operation='edit' snapshots: overwrites the file.

        Returns True on success.
        """
        try:
            snap = self._backend.snapshot_get(snapshot_id)
            if snap is None:
                logger.warning("Snapshot %d not found", snapshot_id)
                return False

            target = Path(snap["file_path"])
            operation = snap.get("operation", "edit")
            raw_content = snap.get("content", b"")
            content = (
                bytes(raw_content)
                if isinstance(raw_content, (bytes, bytearray))
                else str(raw_content).encode("utf-8")
            )

            if operation == "create" and not content:
                if target.exists():
                    target.unlink()
                return True

            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
            return True
        except Exception as exc:
            logger.warning("restore failed for snapshot_id=%s: %s", snapshot_id, exc)
            return False

    def undo_last(self, file_path: str | Path | None = None) -> bool:
        """
        Restore the most recent snapshot for *file_path*, or the global most
        recent snapshot if *file_path* is None.

        Returns True if a snapshot was found and restored.
        """
        try:
            path_str = str(file_path) if file_path is not None else None
            snaps = self._backend.snapshot_list(file_path=path_str, limit=1)
            if not snaps:
                return False
            return self.restore(int(snaps[0]["id"]))
        except Exception as exc:
            logger.warning("undo_last failed for %s: %s", file_path, exc)
            return False

    def undo_n(self, n: int, file_path: str | Path | None = None) -> int:
        """
        Restore the *n* most recent snapshots (for *file_path* if given).

        Processes snapshots newest-first. Returns the count successfully restored.
        """
        try:
            if n <= 0:
                return 0
            path_str = str(file_path) if file_path is not None else None
            snaps = self._backend.snapshot_list(file_path=path_str, limit=n)
            restored = 0
            for snap in snaps:
                if self.restore(int(snap["id"])):
                    restored += 1
            return restored
        except Exception as exc:
            logger.warning("undo_n failed (n=%s, file_path=%s): %s", n, file_path, exc)
            return 0

    def undo_session(self, session_id: str) -> int:
        """
        Restore all files edited in *session_id* to their pre-session state.

        Processes newest-first so nested edits are unwound correctly.
        Returns the count of files restored.
        """
        try:
            snaps = self._backend.snapshot_list(session_id=session_id, limit=10_000)
            restored = 0
            for snap in snaps:
                if self.restore(int(snap["id"])):
                    restored += 1
            return restored
        except Exception as exc:
            logger.warning("undo_session failed for session %s: %s", session_id, exc)
            return 0

    def diff(self, snapshot_id: int) -> str:
        """
        Return a unified diff string between the current file state and *snapshot_id*.

        Returns an empty string if the snapshot or current file cannot be read.
        Uses ``difflib.unified_diff`` (stdlib only).
        """
        try:
            snap = self._backend.snapshot_get(snapshot_id)
            if snap is None:
                return ""

            file_path_str = str(snap["file_path"])
            target = Path(file_path_str)
            if not target.is_file():
                return ""

            raw_snap = snap.get("content", b"")
            snap_bytes = (
                bytes(raw_snap)
                if isinstance(raw_snap, (bytes, bytearray))
                else str(raw_snap).encode("utf-8")
            )
            snap_lines = snap_bytes.decode("utf-8", errors="replace").splitlines(
                keepends=True
            )
            curr_lines = (
                target.read_bytes()
                .decode("utf-8", errors="replace")
                .splitlines(keepends=True)
            )

            diff_lines = difflib.unified_diff(
                snap_lines,
                curr_lines,
                fromfile=f"{file_path_str} (snapshot {snapshot_id})",
                tofile=f"{file_path_str} (current)",
            )
            return "".join(diff_lines)
        except Exception as exc:
            logger.warning("diff failed for snapshot_id=%s: %s", snapshot_id, exc)
            return ""

    def list_snapshots(
        self,
        file_path: str | Path | None = None,
        limit: int = 20,
    ) -> list[dict[str, Any]]:
        """List recent snapshots (metadata only, no content)."""
        try:
            path_str = str(file_path) if file_path is not None else None
            return self._backend.snapshot_list(file_path=path_str, limit=limit)
        except Exception as exc:
            logger.warning("list_snapshots failed: %s", exc)
            return []
