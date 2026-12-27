"""Managed package planning, cache, lockfile, and ownership service.

The service deliberately separates *discovering a package* from *executing an
installer*.  A package is only activated when an exact, hash-verified artifact
is already present in the local cache.  This makes the control plane usable
offline and prevents extension lifecycle code from mutating global runtimes.
"""

from __future__ import annotations

import builtins
import hashlib
import json
import os
import platform
import shutil
import sqlite3
import subprocess
import tempfile
import uuid
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterable

from src.db.sqlite_schema import init_sqlite

PACKAGE_MANAGERS = frozenset({"python", "rust", "r", "system", "container", "model"})
PACKAGE_STATUSES = frozenset({"cached", "installed"})


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


@dataclass(frozen=True)
class PackageRequirement:
    """A dependency requested by an extension or runtime component."""

    manager: str
    name: str
    version: str
    owner: str = "platform"
    sha256: str = ""
    source: str = "cache"

    def __post_init__(self) -> None:
        manager = self.manager.strip().lower()
        if manager not in PACKAGE_MANAGERS:
            raise ValueError(f"Unsupported package manager '{self.manager}'")
        if not self.name.strip() or not self.version.strip():
            raise ValueError("Package name and exact version are required")
        if self.sha256:
            if len(self.sha256) != 64:
                raise ValueError("Package sha256 must be a 64-character hex digest")
            try:
                int(self.sha256, 16)
            except ValueError as exc:
                raise ValueError("Package sha256 must be hexadecimal") from exc
        object.__setattr__(self, "manager", manager)
        object.__setattr__(self, "name", self.name.strip())
        object.__setattr__(self, "version", self.version.strip())
        object.__setattr__(self, "owner", self.owner.strip() or "platform")


@dataclass(frozen=True)
class ManagedPackage:
    manager: str
    name: str
    version: str
    source: str
    sha256: str
    artifact_path: str
    status: str
    owners: tuple[str, ...]
    updated_at: str

    def as_dict(self) -> dict[str, Any]:
        value = asdict(self)
        value["owners"] = list(self.owners)
        return value


@dataclass(frozen=True)
class PackagePlan:
    """Deterministic dry-run result for a package change."""

    requirements: tuple[PackageRequirement, ...]
    install: tuple[PackageRequirement, ...]
    retain: tuple[ManagedPackage, ...]
    missing: tuple[PackageRequirement, ...]
    conflicts: tuple[str, ...]
    offline: bool

    @property
    def can_apply(self) -> bool:
        return not self.missing and not self.conflicts

    def as_dict(self) -> dict[str, Any]:
        return {
            "requirements": [asdict(item) for item in self.requirements],
            "install": [asdict(item) for item in self.install],
            "retain": [item.as_dict() for item in self.retain],
            "missing": [asdict(item) for item in self.missing],
            "conflicts": list(self.conflicts),
            "offline": self.offline,
            "can_apply": self.can_apply,
        }


@dataclass(frozen=True)
class PackageRuntime:
    """Detected executable/runtime capability used by preflight."""

    manager: str
    executable: str
    available: bool
    version: str = ""
    detail: str = ""

    def as_dict(self) -> dict[str, Any]:
        return asdict(self)


class PackageManager:
    """SQLite-backed package state with a content-addressed offline cache."""

    def __init__(
        self,
        db_path: str | Path,
        *,
        cache_path: str | Path = "data/package-cache",
        lockfile_path: str | Path = "data/aimran-packages.lock",
        platform_name: str | None = None,
    ) -> None:
        self.db_path = Path(db_path)
        self.cache_path = Path(cache_path)
        self.lockfile_path = Path(lockfile_path)
        self.platform_name = (
            platform_name or f"{platform.system().lower()}-{platform.machine().lower()}"
        )
        self.cache_path.mkdir(parents=True, exist_ok=True)
        init_sqlite(self.db_path, wal=True)
        self._ensure_lockfile()

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA journal_mode=WAL")
        return conn

    def _ensure_lockfile(self) -> None:
        if not self.lockfile_path.exists():
            self._write_lockfile([], revision=0)

    def cache_artifact(
        self,
        requirement: PackageRequirement,
        artifact_path: str | Path,
        *,
        expected_sha256: str | None = None,
    ) -> ManagedPackage:
        """Copy a local artifact into the content-addressed cache.

        No package code is executed.  The returned record is ``cached`` until
        an explicit :meth:`apply` operation claims it for an owner.
        """
        source = Path(artifact_path)
        if not source.is_file():
            raise FileNotFoundError(f"Package artifact not found: {source}")
        digest = _sha256_file(source)
        expected = expected_sha256 or requirement.sha256
        if expected and digest != expected:
            raise ValueError(f"Package hash mismatch for {requirement.name} {requirement.version}")
        destination = self.cache_path / digest[:2] / digest
        destination.parent.mkdir(parents=True, exist_ok=True)
        if not destination.exists():
            shutil.copy2(source, destination)
        return self._upsert_cached(requirement, digest, destination)

    def plan(
        self, requirements: Iterable[PackageRequirement], *, offline: bool = True
    ) -> PackagePlan:
        """Resolve exact requirements against installed records and cache."""
        normalized = self._unique_requirements(requirements)
        install: builtins.list[PackageRequirement] = []
        retain: builtins.list[ManagedPackage] = []
        missing: builtins.list[PackageRequirement] = []
        conflicts: builtins.list[str] = []
        for requirement in normalized:
            record = self.get(requirement.manager, requirement.name, requirement.version)
            if record is None:
                missing.append(requirement)
                continue
            if requirement.sha256 and record.sha256 != requirement.sha256:
                conflicts.append(
                    f"{requirement.manager}:{requirement.name}@{requirement.version} hash differs"
                )
                continue
            if not Path(record.artifact_path).is_file():
                missing.append(requirement)
                continue
            if record.status == "installed":
                retain.append(record)
            else:
                install.append(requirement)
        # Online resolution is intentionally not implicit; a caller can use a
        # marketplace adapter to populate the cache, then plan again.
        if not offline:
            missing = list(missing)
        return PackagePlan(
            tuple(normalized),
            tuple(install),
            tuple(retain),
            tuple(missing),
            tuple(conflicts),
            offline,
        )

    def apply(
        self,
        requirements: Iterable[PackageRequirement],
        *,
        offline: bool = True,
        requested_by: str = "administrator",
    ) -> tuple[str, builtins.list[ManagedPackage]]:
        """Claim cached artifacts for owners and write one exact lock revision."""
        plan = self.plan(requirements, offline=offline)
        if not plan.can_apply:
            reasons = [
                f"missing {item.manager}:{item.name}@{item.version}" for item in plan.missing
            ]
            reasons.extend(plan.conflicts)
            raise RuntimeError("Package plan cannot be applied: " + "; ".join(reasons))
        transaction_id = str(uuid.uuid4())
        conn = self._connect()
        try:
            conn.execute("BEGIN IMMEDIATE")
            before = self._rows(conn)
            for requirement in plan.requirements:
                row = conn.execute(
                    "SELECT * FROM package_records WHERE manager=? AND name=? AND version=?",
                    (requirement.manager, requirement.name, requirement.version),
                ).fetchone()
                if row is None:
                    raise RuntimeError("Package disappeared while applying the plan")
                owners = set(json.loads(row["owners"] or "[]"))
                owners.add(requirement.owner)
                conn.execute(
                    """UPDATE package_records SET status='installed', owners=?, updated_at=?
                       WHERE manager=? AND name=? AND version=?""",
                    (
                        json.dumps(sorted(owners)),
                        _now(),
                        requirement.manager,
                        requirement.name,
                        requirement.version,
                    ),
                )
            after = self._rows(conn)
            revision = self._next_revision(conn)
            self._write_lockfile(after, revision=revision)
            conn.execute(
                """INSERT INTO package_locks (revision, scope, platform, packages)
                   VALUES (?, 'platform', ?, ?)""",
                (revision, self.platform_name, json.dumps(after, sort_keys=True)),
            )
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, status, before_state,
                       after_state, rollback_state, logs, created_at, completed_at)
                   VALUES (?, 'package.apply', 'committed', ?, ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    json.dumps(before, sort_keys=True),
                    json.dumps(after, sort_keys=True),
                    json.dumps(before, sort_keys=True),
                    json.dumps(
                        [f"requested_by={requested_by}", f"lock_revision={revision}"],
                        sort_keys=True,
                    ),
                    _now(),
                    _now(),
                ),
            )
            conn.commit()
            records = [
                self.get(item.manager, item.name, item.version) for item in plan.requirements
            ]
            if any(record is None for record in records):
                raise RuntimeError("Missing package record after installation")
            return transaction_id, [record for record in records if record is not None]
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def release(
        self, manager: str, name: str, version: str, *, owner: str
    ) -> ManagedPackage | None:
        """Release one owner while retaining the cache artifact and shared record."""
        record = self.get(manager, name, version)
        if record is None:
            return None
        owners = set(record.owners)
        owners.discard(owner)
        status = "installed" if owners else "cached"
        conn = self._connect()
        transaction_id = str(uuid.uuid4())
        try:
            conn.execute("BEGIN IMMEDIATE")
            before = self._rows(conn)
            conn.execute(
                """UPDATE package_records SET owners=?, status=?, updated_at=?
                   WHERE manager=? AND name=? AND version=?""",
                (json.dumps(sorted(owners)), status, _now(), manager, name, version),
            )
            after = self._rows(conn)
            revision = self._next_revision(conn)
            self._write_lockfile(after, revision=revision)
            conn.execute(
                "INSERT INTO package_locks (revision, scope, "
                "platform, packages) VALUES (?, 'platform', ?, ?)",
                (revision, self.platform_name, json.dumps(after, sort_keys=True)),
            )
            conn.execute(
                """INSERT INTO runtime_transactions
                   (id, operation, status, before_state,
                       after_state, rollback_state, logs, created_at, completed_at)
                   VALUES (?, 'package.release', 'committed', ?, ?, ?, ?, ?, ?)""",
                (
                    transaction_id,
                    json.dumps(before, sort_keys=True),
                    json.dumps(after, sort_keys=True),
                    json.dumps(before, sort_keys=True),
                    json.dumps([f"owner={owner}", f"lock_revision={revision}"], sort_keys=True),
                    _now(),
                    _now(),
                ),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
        return self.get(manager, name, version)

    def rollback(self, transaction_id: str) -> builtins.list[ManagedPackage]:
        """Restore the package records captured by a package transaction."""
        conn = self._connect()
        try:
            row = conn.execute(
                """SELECT rollback_state FROM runtime_transactions
                   WHERE id=? AND operation IN ('package.apply', 'package.release')""",
                (transaction_id,),
            ).fetchone()
            if row is None:
                raise ValueError(f"Package transaction '{transaction_id}' was not found")
            snapshot = json.loads(row["rollback_state"])
            conn.execute("BEGIN IMMEDIATE")
            conn.execute("DELETE FROM package_records")
            for item in snapshot:
                conn.execute(
                    """INSERT INTO package_records
                       (manager, name, version, source, sha256,
                           artifact_path, status, owners, updated_at)
                       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                    (
                        item["manager"],
                        item["name"],
                        item["version"],
                        item["source"],
                        item["sha256"],
                        item["artifact_path"],
                        item["status"],
                        json.dumps(item["owners"]),
                        item["updated_at"],
                    ),
                )
            revision = self._next_revision(conn)
            after = self._rows(conn)
            self._write_lockfile(after, revision=revision)
            conn.execute(
                "INSERT INTO package_locks (revision, scope, "
                "platform, packages) VALUES (?, 'platform', ?, ?)",
                (revision, self.platform_name, json.dumps(after, sort_keys=True)),
            )
            conn.execute(
                "UPDATE runtime_transactions SET status='rolled_back', completed_at=? WHERE id=?",
                (_now(), transaction_id),
            )
            conn.commit()
            return [self._record_from_dict(item) for item in after]
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def get(self, manager: str, name: str, version: str) -> ManagedPackage | None:
        conn = self._connect()
        try:
            row = conn.execute(
                "SELECT * FROM package_records WHERE manager=? AND name=? AND version=?",
                (manager, name, version),
            ).fetchone()
            return self._row_to_record(row) if row else None
        finally:
            conn.close()

    def list(self, *, status: str | None = None) -> builtins.list[ManagedPackage]:
        conn = self._connect()
        try:
            if status is not None and status not in PACKAGE_STATUSES:
                raise ValueError(f"Unknown package status '{status}'")
            query = "SELECT * FROM package_records"
            params: tuple[Any, ...] = ()
            if status:
                query += " WHERE status=?"
                params = (status,)
            query += " ORDER BY manager, name, version"
            return [self._row_to_record(row) for row in conn.execute(query, params).fetchall()]
        finally:
            conn.close()

    def detect_runtimes(self) -> builtins.list[PackageRuntime]:
        """Detect runtimes without installing or changing the environment."""
        candidates = {
            "python": ["python"],
            "rust": ["rustc"],
            "r": ["Rscript"],
            "container": ["docker"],
        }
        runtimes: builtins.list[PackageRuntime] = []
        for manager, executables in candidates.items():
            executable = next(
                (shutil.which(item) for item in executables if shutil.which(item)), None
            )
            if not executable:
                runtimes.append(
                    PackageRuntime(manager, executables[0], False, detail="not found on PATH")
                )
                continue
            try:
                result = subprocess.run(
                    [executable, "--version"],
                    capture_output=True,
                    text=True,
                    timeout=3,
                    check=False,
                )
                detail = (result.stdout or result.stderr).strip()
                version = detail.split()[-1] if detail else ""
                runtimes.append(
                    PackageRuntime(manager, executable, result.returncode == 0, version, detail)
                )
            except (OSError, subprocess.SubprocessError) as exc:
                runtimes.append(PackageRuntime(manager, executable, False, detail=str(exc)))
        return runtimes

    def _upsert_cached(
        self, requirement: PackageRequirement, digest: str, destination: Path
    ) -> ManagedPackage:
        conn = self._connect()
        try:
            conn.execute(
                """INSERT INTO package_records (manager,
                    name, version, source, sha256, artifact_path, status, owners, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, 'cached', '[]', ?)
                   ON CONFLICT(manager, name, version) DO UPDATE SET source=excluded.source,
                   sha256=excluded.sha256, artifact_path=excluded.artifact_path,
                       updated_at=excluded.updated_at""",
                (
                    requirement.manager,
                    requirement.name,
                    requirement.version,
                    requirement.source,
                    digest,
                    str(destination),
                    _now(),
                ),
            )
            conn.commit()
        finally:
            conn.close()
        record = self.get(requirement.manager, requirement.name, requirement.version)
        if record is None:
            raise RuntimeError("Missing package record after installation")
        return record

    @staticmethod
    def _unique_requirements(
        requirements: Iterable[PackageRequirement],
    ) -> builtins.list[PackageRequirement]:
        unique: dict[tuple[str, str, str], PackageRequirement] = {}
        for requirement in requirements:
            key = (requirement.manager, requirement.name, requirement.version)
            existing = unique.get(key)
            if (
                existing
                and existing.sha256
                and requirement.sha256
                and existing.sha256 != requirement.sha256
            ):
                raise ValueError(f"Conflicting hashes for {requirement.name} {requirement.version}")
            unique[key] = requirement if not existing or requirement.sha256 else existing
        return list(unique.values())

    @staticmethod
    def _row_to_record(row: sqlite3.Row) -> ManagedPackage:
        return ManagedPackage(
            manager=str(row["manager"]),
            name=str(row["name"]),
            version=str(row["version"]),
            source=str(row["source"]),
            sha256=str(row["sha256"]),
            artifact_path=str(row["artifact_path"]),
            status=str(row["status"]),
            owners=tuple(json.loads(row["owners"] or "[]")),
            updated_at=str(row["updated_at"] or ""),
        )

    def _rows(self, conn: sqlite3.Connection) -> builtins.list[dict[str, Any]]:
        return [
            self._row_to_record(row).as_dict()
            for row in conn.execute(
                "SELECT * FROM package_records ORDER BY manager, name, version"
            ).fetchall()
        ]

    def _next_revision(self, conn: sqlite3.Connection) -> int:
        row = conn.execute(
            "SELECT COALESCE(MAX(revision), 0) + 1 AS revision FROM package_locks"
        ).fetchone()
        return int(row["revision"])

    def _write_lockfile(self, packages: builtins.list[dict[str, Any]], *, revision: int) -> None:
        self.lockfile_path.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            "schema_version": 1,
            "revision": revision,
            "platform": self.platform_name,
            "packages": packages,
        }
        fd, temp_name = tempfile.mkstemp(
            prefix="aimran-packages-", suffix=".tmp", dir=self.lockfile_path.parent
        )
        try:
            with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as handle:
                json.dump(payload, handle, indent=2, sort_keys=True)
                handle.write("\n")
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temp_name, self.lockfile_path)
        finally:
            Path(temp_name).unlink(missing_ok=True)

    @staticmethod
    def _record_from_dict(item: dict[str, Any]) -> ManagedPackage:
        return ManagedPackage(
            manager=item["manager"],
            name=item["name"],
            version=item["version"],
            source=item["source"],
            sha256=item["sha256"],
            artifact_path=item["artifact_path"],
            status=item["status"],
            owners=tuple(item["owners"]),
            updated_at=item["updated_at"],
        )


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


__all__ = [
    "ManagedPackage",
    "PackageManager",
    "PackagePlan",
    "PackageRequirement",
    "PackageRuntime",
]
