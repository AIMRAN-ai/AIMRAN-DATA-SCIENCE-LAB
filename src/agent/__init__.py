"""
AI Agent infrastructure for Aimran Data Science Lab (Pillar C, Phase 3).

Components:
  SnapshotEngine   — pre-edit file snapshots + undo journal
  PermissionBoundary — 4-zone permission model (Green/Yellow/Orange/Red)
  SessionManager   — agent session lifecycle management
  LLMRouter        — provider selection (Ollama → Cloud fallback)
  AgentsMdGenerator — AGENTS.md auto-generation

Usage::

    from src.agent import SnapshotEngine, PermissionBoundary
    snap = SnapshotEngine(db_path="./data/aimran.db", session_id="sess-001")
    snap_id = snap.snapshot("src/api/main.py")
    snap.restore(snap_id)  # undo
"""

from __future__ import annotations

import logging

from src.agent.agents_md import AgentsMdGenerator
from src.agent.llm_router import LLMResponse, LLMRouter
from src.agent.permissions import (
    PermissionBoundary,
    PermissionDeniedError,
    PermissionZone,
)
from src.agent.session import AgentSession, SessionManager
from src.agent.snapshot_engine import SnapshotEngine

logger = logging.getLogger(__name__)

__all__ = [
    "SnapshotEngine",
    "PermissionBoundary",
    "PermissionZone",
    "PermissionDeniedError",
    "AgentSession",
    "SessionManager",
    "LLMRouter",
    "LLMResponse",
    "AgentsMdGenerator",
]
