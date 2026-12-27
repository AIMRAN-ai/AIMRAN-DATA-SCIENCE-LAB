"""
Agent session lifecycle management for Aimran Data Science Lab.

Persists working sessions as JSON files under ``{data_dir}/sessions/``.
"""
from __future__ import annotations

import enum
import json
import logging
import uuid
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

logger = logging.getLogger(__name__)


class AgentMode(str, enum.Enum):
    """Operational modes for an AI agent session."""

    BUILD = "build"      # Read + Write: implement features, fix bugs
    PLAN = "plan"        # Read-only: analysis, architecture review
    EXPLORE = "explore"  # Read-only + search: navigation, dead-code detection
    LAB = "lab"          # Platform API: train models, promote champion, run AutoML


@dataclass
class AgentSession:
    """
    Represents a single AI agent working session.

    Tracks which files were touched, which snapshots were taken, and
    which shell commands were run — enabling full session rollback.
    """

    id: str
    mode: AgentMode
    started_at: str
    ended_at: str | None = None
    files_edited: list[str] = field(default_factory=list)
    snapshot_ids: list[int] = field(default_factory=list)
    commands_run: list[str] = field(default_factory=list)

    @classmethod
    def new(cls, mode: AgentMode | str = AgentMode.BUILD) -> AgentSession:
        """Create a new session with a fresh UUID and current timestamp."""
        try:
            resolved_mode = (
                mode if isinstance(mode, AgentMode) else AgentMode(str(mode).lower())
            )
        except Exception as exc:
            logger.warning("Invalid mode %r (%s); defaulting to BUILD", mode, exc)
            resolved_mode = AgentMode.BUILD

        return cls(
            id=str(uuid.uuid4()),
            mode=resolved_mode,
            started_at=datetime.now(timezone.utc).isoformat(),
        )

    def record_file_edit(self, path: str, snapshot_id: int) -> None:
        """Track a file edit + its snapshot ID."""
        try:
            norm_path = str(path)
            if norm_path not in self.files_edited:
                self.files_edited.append(norm_path)
            if snapshot_id and snapshot_id not in self.snapshot_ids:
                self.snapshot_ids.append(int(snapshot_id))
        except Exception as exc:
            logger.warning("Failed to record file edit for %r: %s", path, exc)

    def record_command(self, cmd: str) -> None:
        """Track an executed shell command."""
        try:
            self.commands_run.append(str(cmd))
        except Exception as exc:
            logger.warning("Failed to record command %r: %s", cmd, exc)

    def close(self) -> None:
        """Mark the session as ended."""
        try:
            if self.ended_at is None:
                self.ended_at = datetime.now(timezone.utc).isoformat()
        except Exception as exc:
            logger.warning("Failed to close session %s: %s", self.id, exc)

    def to_dict(self) -> dict[str, Any]:
        """Serialise the session to a JSON-compatible dictionary."""
        try:
            mode_val = (
                self.mode.value if isinstance(self.mode, AgentMode) else str(self.mode)
            )
            return {
                "id": self.id,
                "mode": mode_val,
                "started_at": self.started_at,
                "ended_at": self.ended_at,
                "files_edited": list(self.files_edited),
                "snapshot_ids": list(self.snapshot_ids),
                "commands_run": list(self.commands_run),
            }
        except Exception as exc:
            logger.warning("Failed to convert session to dict: %s", exc)
            return {}

    @classmethod
    def from_dict(cls, d: dict[str, Any]) -> AgentSession:
        """Deserialise an ``AgentSession`` from a dictionary."""
        try:
            raw_mode = d.get("mode", AgentMode.BUILD.value)
            try:
                mode = (
                    raw_mode
                    if isinstance(raw_mode, AgentMode)
                    else AgentMode(str(raw_mode).lower())
                )
            except ValueError:
                mode = AgentMode.BUILD

            return cls(
                id=str(d.get("id", str(uuid.uuid4()))),
                mode=mode,
                started_at=str(
                    d.get("started_at", datetime.now(timezone.utc).isoformat())
                ),
                ended_at=d.get("ended_at"),
                files_edited=[str(p) for p in d.get("files_edited", [])],
                snapshot_ids=[int(s) for s in d.get("snapshot_ids", [])],
                commands_run=[str(c) for c in d.get("commands_run", [])],
            )
        except Exception as exc:
            logger.warning("Failed to parse AgentSession from dict: %s", exc)
            return cls.new()

    def summary(self) -> str:
        """Return a one-line human-readable session summary."""
        try:
            status = "closed" if self.ended_at else "open"
            mode_val = (
                self.mode.value if isinstance(self.mode, AgentMode) else str(self.mode)
            )
            return (
                f"Session {self.id[:8]} [{mode_val}/{status}] — "
                f"{len(self.files_edited)} file(s) edited, "
                f"{len(self.snapshot_ids)} snapshot(s), "
                f"{len(self.commands_run)} command(s)"
            )
        except Exception as exc:
            logger.warning("Failed to build session summary: %s", exc)
            return f"Session {self.id}"


class SessionManager:
    """
    Manages agent sessions, persisting them as JSON in the data directory.

    Sessions are stored in ``{data_dir}/sessions/`` as individual JSON files
    named by session ID. No database required — plain files.
    """

    def __init__(self, data_dir: str | Path = "./data") -> None:
        """Initialise the session manager with a base data directory."""
        self._data_dir = Path(data_dir)

    def create(self, mode: AgentMode | str = AgentMode.BUILD) -> AgentSession:
        """Create a new session, persist it, and return it."""
        session = AgentSession.new(mode=mode)
        try:
            self._save(session)
        except Exception as exc:
            logger.warning("Failed to persist new session %s: %s", session.id, exc)
        return session

    def get(self, session_id: str) -> AgentSession | None:
        """Load a session by ID from disk. Returns None if not found."""
        try:
            path = self._session_path(session_id)
            if not path.is_file():
                return None
            data = json.loads(path.read_text(encoding="utf-8"))
            return AgentSession.from_dict(data)
        except Exception as exc:
            logger.warning("Failed to load session %s: %s", session_id, exc)
            return None

    def current(self) -> AgentSession | None:
        """Return the most recently created open session, or None."""
        try:
            for session in self.list_recent(limit=100):
                if session.ended_at is None:
                    return session
            return None
        except Exception as exc:
            logger.warning("Failed to locate current session: %s", exc)
            return None

    def close(self, session_id: str) -> bool:
        """Mark a session as ended and persist the update."""
        try:
            session = self.get(session_id)
            if session is None:
                return False
            session.close()
            self._save(session)
            return True
        except Exception as exc:
            logger.warning("Failed to close session %s: %s", session_id, exc)
            return False

    def list_recent(self, limit: int = 10) -> list[AgentSession]:
        """Return the most recent sessions, newest first."""
        try:
            sessions_dir = self._sessions_dir()
            if not sessions_dir.is_dir():
                return []
            sessions: list[AgentSession] = []
            for file_path in sessions_dir.glob("*.json"):
                try:
                    data = json.loads(file_path.read_text(encoding="utf-8"))
                    sessions.append(AgentSession.from_dict(data))
                except Exception as inner_exc:
                    logger.warning(
                        "Skipping unreadable session file %s: %s", file_path, inner_exc
                    )
            sessions.sort(key=lambda s: s.started_at, reverse=True)
            return sessions[: max(0, int(limit))]
        except Exception as exc:
            logger.warning("Failed to list recent sessions: %s", exc)
            return []

    def _sessions_dir(self) -> Path:
        """Return the directory path where session files are stored."""
        return self._data_dir / "sessions"

    def _session_path(self, session_id: str) -> Path:
        """Return the JSON file path for a given session ID."""
        safe_id = Path(str(session_id)).name
        return self._sessions_dir() / f"{safe_id}.json"

    def _save(self, session: AgentSession) -> None:
        """Persist a session to disk as formatted JSON."""
        sessions_dir = self._sessions_dir()
        sessions_dir.mkdir(parents=True, exist_ok=True)
        path = self._session_path(session.id)
        path.write_text(
            json.dumps(session.to_dict(), indent=2),
            encoding="utf-8",
        )
