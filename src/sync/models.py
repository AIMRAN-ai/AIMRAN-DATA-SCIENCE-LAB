"""
Data models for the Aimran sync engine (Pillar B, Phase 2).

All classes are plain dataclasses with no external dependencies.
"""

from __future__ import annotations

import json
import logging
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path

logger = logging.getLogger(__name__)


@dataclass
class ConflictRecord:
    """Represents a detected conflict between local and remote versions."""

    queue_id: int
    entity_type: str  # "model" | "experiment" | "run"
    entity_id: str
    operation: str  # "create" | "update" | "delete"
    local_version: int
    remote_version: int
    local_payload: dict
    remote_payload: dict
    detected_at: str = ""  # ISO datetime

    def __post_init__(self) -> None:
        if not self.detected_at:
            self.detected_at = datetime.now(timezone.utc).isoformat()


@dataclass
class SyncResult:
    """Result of a push or pull operation."""

    pushed: int = 0
    pulled: int = 0
    conflicts: int = 0
    errors: int = 0
    skipped: int = 0
    duration_ms: float = 0.0
    conflict_records: list[ConflictRecord] = field(default_factory=list)
    error_messages: list[str] = field(default_factory=list)
    dry_run: bool = False

    @property
    def success(self) -> bool:
        """Return True when no errors occurred."""
        return self.errors == 0

    def summary(self) -> str:
        """Return a one-line human-readable summary."""
        parts: list[str] = []
        if self.dry_run:
            parts.append("[DRY RUN]")
        if self.pushed:
            parts.append(f"pushed={self.pushed}")
        if self.pulled:
            parts.append(f"pulled={self.pulled}")
        if self.conflicts:
            parts.append(f"conflicts={self.conflicts}")
        if self.errors:
            parts.append(f"errors={self.errors}")
        if self.skipped:
            parts.append(f"skipped={self.skipped}")
        if not parts:
            parts.append("nothing to sync")
        parts.append(f"({self.duration_ms:.0f}ms)")
        return " | ".join(parts)

    def merge(self, other: SyncResult) -> SyncResult:
        """Return a new SyncResult combining self and other (used by sync())."""
        return SyncResult(
            pushed=self.pushed + other.pushed,
            pulled=self.pulled + other.pulled,
            conflicts=self.conflicts + other.conflicts,
            errors=self.errors + other.errors,
            skipped=self.skipped + other.skipped,
            duration_ms=self.duration_ms + other.duration_ms,
            conflict_records=self.conflict_records + other.conflict_records,
            error_messages=self.error_messages + other.error_messages,
            dry_run=self.dry_run or other.dry_run,
        )


@dataclass
class ArtifactManifestEntry:
    """A single entry in the artifact sync manifest."""

    local_path: str
    remote_key: str
    sha256: str
    size_bytes: int
    last_synced_at: str = ""
    sync_status: str = "local"  # "local" | "synced" | "conflict"

    def to_dict(self) -> dict:
        """Serialise to a plain dict suitable for JSON."""
        return {
            "local_path": self.local_path,
            "remote_key": self.remote_key,
            "sha256": self.sha256,
            "size_bytes": self.size_bytes,
            "last_synced_at": self.last_synced_at,
            "sync_status": self.sync_status,
        }

    @classmethod
    def from_dict(cls, d: dict) -> ArtifactManifestEntry:
        """Deserialise from a plain dict."""
        return cls(
            local_path=d.get("local_path", ""),
            remote_key=d.get("remote_key", ""),
            sha256=d.get("sha256", ""),
            size_bytes=int(d.get("size_bytes", 0)),
            last_synced_at=d.get("last_synced_at", ""),
            sync_status=d.get("sync_status", "local"),
        )


@dataclass
class SyncManifest:
    """Tracks which local artifacts have been pushed to cloud storage."""

    entries: list[ArtifactManifestEntry] = field(default_factory=list)
    last_updated: str = ""

    # ------------------------------------------------------------------
    # Public API
    # ------------------------------------------------------------------

    def get(self, local_path: str) -> ArtifactManifestEntry | None:
        """Return the manifest entry for *local_path*, or None if absent."""
        for entry in self.entries:
            if entry.local_path == local_path:
                return entry
        return None

    def upsert(self, entry: ArtifactManifestEntry) -> None:
        """Insert *entry* or replace an existing entry with the same local_path."""
        for i, existing in enumerate(self.entries):
            if existing.local_path == entry.local_path:
                self.entries[i] = entry
                return
        self.entries.append(entry)

    def to_dict(self) -> dict:
        """Serialise the manifest to a JSON-compatible dict."""
        return {
            "last_updated": self.last_updated,
            "entries": [e.to_dict() for e in self.entries],
        }

    @classmethod
    def from_dict(cls, d: dict) -> SyncManifest:
        """Deserialise a manifest from a plain dict."""
        entries = [ArtifactManifestEntry.from_dict(e) for e in d.get("entries", [])]
        return cls(
            entries=entries,
            last_updated=d.get("last_updated", ""),
        )

    @classmethod
    def load(cls, path: str | Path) -> SyncManifest:
        """Load manifest from a JSON file; return an empty manifest if the file is missing."""
        p = Path(path)
        if not p.exists():
            logger.debug("Manifest file not found at %s — starting empty.", p)
            return cls()
        try:
            with p.open("r", encoding="utf-8") as fh:
                data = json.load(fh)
            logger.debug(
                "Loaded manifest with %d entries from %s.", len(data.get("entries", [])), p
            )
            return cls.from_dict(data)
        except Exception as exc:  # noqa: BLE001
            logger.warning("Failed to load manifest from %s: %s — starting empty.", p, exc)
            return cls()

    def save(self, path: str | Path) -> None:
        """Persist the manifest to a JSON file, creating parent directories as needed."""
        p = Path(path)
        try:
            p.parent.mkdir(parents=True, exist_ok=True)
            self.last_updated = datetime.now(timezone.utc).isoformat()
            with p.open("w", encoding="utf-8") as fh:
                json.dump(self.to_dict(), fh, indent=2)
            logger.debug("Saved manifest with %d entries to %s.", len(self.entries), p)
        except Exception as exc:  # noqa: BLE001
            logger.warning("Failed to save manifest to %s: %s", p, exc)
