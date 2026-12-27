"""
Offline-to-online sync engine for Aimran Data Science Lab (Pillar B, Phase 2).

Core components:
  SyncEngine           — processes sync_queue, pushes to PostgreSQL/cloud, pulls remote changes
  ArtifactSync         — pushes/pulls model artifacts to S3, GCS, or Azure Blob
  ConnectivityDetector — probes for network availability without blocking
  ConflictResolver     — resolves sync conflicts using configurable strategies

Usage::

    from src.sync import SyncEngine, SyncResult
    from src.aimran_config import get_config

    engine = SyncEngine(get_config())
    result = engine.push()
    print(f"Pushed: {result.pushed}, Conflicts: {result.conflicts}")
"""

from __future__ import annotations

from src.sync.artifact_sync import ArtifactSync
from src.sync.conflict import ConflictResolver, ConflictStrategy
from src.sync.connectivity import ConnectivityDetector
from src.sync.engine import SyncEngine
from src.sync.models import ConflictRecord, SyncManifest, SyncResult

__all__ = [
    "SyncEngine",
    "ArtifactSync",
    "ConnectivityDetector",
    "ConflictResolver",
    "ConflictStrategy",
    "SyncResult",
    "ConflictRecord",
    "SyncManifest",
]
