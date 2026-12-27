"""W3 managed package and runtime control-plane tests."""

from __future__ import annotations

from pathlib import Path

import pytest

from src.packages import PackageManager, PackageRequirement


def _requirement(owner: str = "aimran.test") -> PackageRequirement:
    return PackageRequirement("python", "demo-package", "1.0.0", owner=owner)


def test_offline_plan_reports_missing_artifact(tmp_path: Path) -> None:
    manager = PackageManager(
        tmp_path / "aimran.db", cache_path=tmp_path / "cache", lockfile_path=tmp_path / "lock.json"
    )

    plan = manager.plan([_requirement()])

    assert plan.can_apply is False
    assert plan.missing[0].name == "demo-package"
    assert plan.offline is True


def test_cached_artifact_can_be_applied_and_lock_is_exact(tmp_path: Path) -> None:
    manager = PackageManager(
        tmp_path / "aimran.db", cache_path=tmp_path / "cache", lockfile_path=tmp_path / "lock.json"
    )
    artifact = tmp_path / "demo.whl"
    artifact.write_bytes(b"verified package bytes")
    requirement = _requirement()

    cached = manager.cache_artifact(requirement, artifact)
    assert cached.status == "cached"
    transaction_id, installed = manager.apply([requirement])

    assert transaction_id
    assert installed[0].status == "installed"
    assert installed[0].owners == ("aimran.test",)
    lock = (tmp_path / "lock.json").read_text(encoding="utf-8")
    assert '"version": "1.0.0"' in lock
    assert installed[0].sha256 in lock


def test_shared_artifact_survives_first_owner_release_and_rolls_back(tmp_path: Path) -> None:
    manager = PackageManager(
        tmp_path / "aimran.db", cache_path=tmp_path / "cache", lockfile_path=tmp_path / "lock.json"
    )
    artifact = tmp_path / "demo.whl"
    artifact.write_bytes(b"shared package")
    first = _requirement("extension.one")
    second = _requirement("extension.two")
    manager.cache_artifact(first, artifact)
    transaction_id, _ = manager.apply([first])
    second_transaction, _ = manager.apply([second])

    retained = manager.release("python", "demo-package", "1.0.0", owner="extension.one")
    assert retained is not None
    assert retained.status == "installed"
    assert retained.owners == ("extension.two",)
    manager.rollback(second_transaction)
    restored = manager.get("python", "demo-package", "1.0.0")
    assert restored is not None
    assert restored.owners == ("extension.one",)


def test_hash_mismatch_is_rejected_before_cache_mutation(tmp_path: Path) -> None:
    manager = PackageManager(
        tmp_path / "aimran.db", cache_path=tmp_path / "cache", lockfile_path=tmp_path / "lock.json"
    )
    artifact = tmp_path / "demo.whl"
    artifact.write_bytes(b"actual bytes")

    with pytest.raises(ValueError, match="hash mismatch"):
        manager.cache_artifact(_requirement(), artifact, expected_sha256="0" * 64)
    assert manager.list() == []
