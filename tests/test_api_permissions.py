"""Access checks shared by FastAPI route modules."""

import pytest
from fastapi import HTTPException, Request

from src.api.dependencies import require_admin, require_analyst, require_auth
from src.security.auth import User, UserRole


@pytest.mark.parametrize("dependency", [require_auth, require_analyst, require_admin])
def test_active_user_required(dependency):
    request = Request({"type": "http"})
    for user in (None, User("1", "alice", "alice@example.org", UserRole.ADMIN, is_active=False)):
        request.state.user = user
        with pytest.raises(HTTPException) as exc:
            dependency(request)
        assert exc.value.status_code == 401


@pytest.mark.parametrize(
    "role, allowed",
    [
        (UserRole.VIEWER, {require_auth}),
        (UserRole.DATA_SCIENTIST, {require_auth, require_analyst}),
        (UserRole.ADMIN, {require_auth, require_analyst, require_admin}),
    ],
)
def test_role_access(role, allowed):
    request = Request({"type": "http"})
    request.state.user = User("1", "alice", "alice@example.org", role)
    for dependency in (require_auth, require_analyst, require_admin):
        if dependency in allowed:
            assert dependency(request) is request.state.user
        else:
            with pytest.raises(HTTPException) as exc:
                dependency(request)
            assert exc.value.status_code == 403
