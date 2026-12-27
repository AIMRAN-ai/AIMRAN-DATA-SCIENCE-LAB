"""API-level auth helpers (separate from security.auth business logic)."""

from __future__ import annotations

import logging
import os

from fastapi import HTTPException, Request

from src.security.auth import User, UserRole

logger = logging.getLogger(__name__)


def init_auth() -> None:
    """
    Perform any startup-time auth initialisation.

    Currently a no-op — the AuthManager bootstraps itself lazily.
    Called from the FastAPI lifespan if needed.
    """
    logger.info(
        "Auth subsystem initialised (REQUIRE_API_KEY=%s)", os.getenv("REQUIRE_API_KEY", "false")
    )


def require_auth(request: Request) -> User:
    """Use only the principal validated by AuthMiddleware."""
    user = getattr(request.state, "user", None)
    if not isinstance(user, User) or not user.is_active:
        raise HTTPException(status_code=401, detail="Authentication required")
    return user


def require_analyst(request: Request) -> User:
    user = require_auth(request)
    if user.role not in {UserRole.DATA_SCIENTIST, UserRole.ADMIN}:
        raise HTTPException(status_code=403, detail="Analyst access required")
    return user


def require_admin(request: Request) -> User:
    user = require_auth(request)
    if user.role != UserRole.ADMIN:
        raise HTTPException(status_code=403, detail="Administrator access required")
    return user
