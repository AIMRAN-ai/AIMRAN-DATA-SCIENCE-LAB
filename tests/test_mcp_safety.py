"""The MCP server must keep AI inside the project and inside its permissions."""

import json
import os
import subprocess
from unittest.mock import patch

import pytest
from fastapi.testclient import TestClient

import src.mcp.server as server
from src.agent.permissions import PermissionBoundary, PermissionZone
from src.aimran_config import AgentPermissionsConfig, get_config
from src.db.sqlite_schema import init_sqlite
from src.mcp.registry import ToolDefinition, ToolRegistry, ToolResult

LOCAL = "http://127.0.0.1:8900"


@pytest.fixture
def project(tmp_path, monkeypatch):
    """A project folder with a server for it, and a secret file next to it."""
    root = tmp_path / "project"
    root.mkdir()
    (tmp_path / "outside.txt").write_text("secret")
    monkeypatch.chdir(root)
    monkeypatch.setenv("AIMRAN_MCP_TOKEN", "t" * 40)
    config = get_config()
    monkeypatch.setattr(config.storage, "sqlite_path", str(tmp_path / "lab.db"))
    monkeypatch.setattr(config.ai_agent, "permissions", AgentPermissionsConfig())
    init_sqlite(config.sqlite_path)
    return root


@pytest.fixture
def call(project):
    return lambda name, **arguments: server._registry.call(name, arguments)


def text(result):
    return result.content[0]["text"]


def snapshot_id(result):
    return int(text(result).split("snapshot_id=")[1].rstrip(")"))


def test_confirm_actions_are_refused(call):
    with patch("src.mcp.tools.platform.get_repositories") as repositories:
        assert "approval" in text(call("model_promote", model_id="m1"))
        repositories.assert_not_called()
    with patch("src.mcp.tools.codebase.subprocess.run") as run:
        assert call("shell_exec", command="pip install seaborn").is_error
        assert call("shell_exec", command="rm notes.txt").is_error
        run.assert_not_called()


def test_a_tool_that_names_no_operation_is_refused():
    registry = ToolRegistry()
    registry.register(ToolDefinition("new", "New", {}, lambda: ToolResult.ok("ran")))
    assert registry.call("new", {}).is_error


def test_every_tool_names_its_operation():
    assert all(server._registry.get(t["name"]).operation for t in server._registry.list_tools())


def test_reading_and_writing_in_the_project_work(call, project):
    assert not call("file_write", path="notes/a.txt", content="one").is_error
    assert "one" in text(call("file_read", path="notes/a.txt"))
    assert "a.txt" in text(call("file_tree"))
    assert "a.txt:1" in text(call("file_search", pattern="ONE", include="*.txt"))
    assert not call("system_status").is_error


@pytest.mark.parametrize("path", ["../outside.txt", "a/../../outside.txt", "ABSOLUTE"])
def test_write_outside_project_is_refused(call, project, path):
    if path == "ABSOLUTE":
        path = str(project.parent / "outside.txt")
    assert call("file_write", path=path, content="x").is_error
    assert call("file_read", path=path).is_error
    assert call("file_search", pattern="secret", path="..", include="*").is_error
    assert call("file_tree", path="..").is_error
    assert call("shell_exec", command="git status", cwd="..").is_error
    assert (project.parent / "outside.txt").read_text() == "secret"


def test_link_out_of_project_is_refused(call, project):
    try:
        (project / "link.txt").symlink_to(project.parent / "outside.txt")
        (project / "up").symlink_to(project.parent, target_is_directory=True)
    except OSError:
        pytest.skip("Links can't be made here.")
    assert call("file_read", path="link.txt").is_error
    assert call("file_write", path="up/new.txt", content="x").is_error
    assert "secret" not in text(call("file_search", pattern="secret", include="*"))


@pytest.mark.parametrize(
    "path", [".env", ".env.local", ".git/config", "keys/server.pem", "data/lab.db"]
)
def test_protected_files_are_refused(call, project, path):
    (project / path).parent.mkdir(exist_ok=True)
    (project / path).write_text("hidden")
    assert call("file_read", path=path).is_error
    assert call("file_write", path=path, content="x").is_error
    assert "hidden" not in text(call("file_search", pattern="hidden", include="*"))
    assert (project / path).name not in text(call("file_tree", include_hidden=True))
    assert (project / path).read_text() == "hidden"


def test_settings_that_limit_ai_cannot_be_changed_by_ai(call, project):
    (project / "aimran.toml").write_text("[ai_agent]")
    assert "approval" in text(call("file_write", path="aimran.toml", content="x"))
    assert (project / "aimran.toml").read_text() == "[ai_agent]"


@pytest.mark.parametrize(
    "command",
    [
        "rm -r -f x",
        "rm -fr x",
        "rm  -rf x",
        "/bin/rm --recursive x",
        "git push origin main -f",
        "git reset  --hard",
    ],
)
def test_rm_dash_r_dash_f_is_denied(command):
    allowed = PermissionBoundary(AgentPermissionsConfig(shell_write="always"))
    assert allowed.classify_shell_command(command) == PermissionZone.RED


@pytest.mark.parametrize(
    "command",
    [
        "git status; rm x",
        "git status && rm x",
        "git log > x",
        "git diff --output=x",
        "git diff --no-index /etc/passwd x",
        "git diff",
        "git diff --staged",
        "git show HEAD:.env",
        "git branch new",
        "python -c 'print(1)'",
        "pytest",
        "cat /etc/passwd",
        "ls /",
        "'unclosed",
    ],
)
def test_shell_operators_are_not_read_only(command):
    boundary = PermissionBoundary(AgentPermissionsConfig())
    assert boundary.classify_shell_command(command) == PermissionZone.ORANGE


@pytest.mark.parametrize(
    "command", ["git status", "git log --oneline -5", "git diff --stat --staged", "pip list"]
)
def test_plain_reading_commands_still_run(call, command):
    with patch("src.mcp.tools.codebase.subprocess.run") as run:
        run.return_value = subprocess.CompletedProcess([], 0, stdout="ok", stderr="")
        assert text(call("shell_exec", command=command)) == "ok"


def change_after_git_add(folder, *names):
    """Leaves "old <name>" in Git's index and "new <name>" in the files."""
    for state in ("old", "new"):
        for name in names:
            (folder / name).parent.mkdir(parents=True, exist_ok=True)
            (folder / name).write_text(f"{state} {name}\n")
        if state == "old":
            for words in (["init"], ["add", "."]):
                subprocess.run(["git", *words], cwd=folder, check=True, capture_output=True)


@pytest.mark.parametrize("staged", [False, True])
def test_changes_in_protected_files_are_not_shown(call, project, staged):
    protected = [".env", "app/.env.local", "Keys/Server.PEM", "credentials/site.txt", "lab.db"]
    change_after_git_add(project, "notes.txt", "app/main.py", *protected)
    diff = text(call("git_diff", staged=staged))
    assert "old notes.txt" in diff and "old app/main.py" in diff
    assert [name for name in protected if f"old {name}" in diff or f"new {name}" in diff] == []


def test_changes_outside_the_project_are_not_shown(call, project):
    change_after_git_add(project.parent, "other/plan.txt", "project/notes.txt")
    diff = text(call("git_diff"))
    assert "new project/notes.txt" in diff
    assert "plan" not in diff


def test_new_file_can_be_undone(call, project):
    made = call("file_write", path="new.txt", content="one")
    assert not call("snapshot_restore", snapshot_id=snapshot_id(made)).is_error
    assert not (project / "new.txt").exists()


def test_write_is_refused_when_snapshot_fails(call, project):
    (project / "a.txt").write_text("before")
    with patch("src.agent.snapshot_engine.SnapshotEngine.snapshot", return_value=0):
        assert call("file_write", path="a.txt", content="after").is_error
    assert (project / "a.txt").read_text() == "before"


def test_rollback_returns_a_session_to_its_start(call, project):
    (project / "a.txt").write_text("start")
    for content in ("one", "two", "three"):
        call("file_write", path="a.txt", content=content, session_id="s1")
    call("file_write", path="b.txt", content="other", session_id="s2")
    assert not call("session_rollback", session_id="s1").is_error
    assert (project / "a.txt").read_text() == "start"
    assert (project / "b.txt").exists()


def test_rollback_without_a_session_is_refused(call, project):
    call("file_write", path="b.txt", content="other", session_id="s2")
    assert call("session_rollback", session_id="").is_error
    assert (project / "b.txt").exists()


def test_snapshot_from_outside_the_project_is_not_restored(call, project):
    from src.agent.snapshot_engine import SnapshotEngine

    outside = project.parent / "outside.txt"
    saved = SnapshotEngine(get_config().sqlite_path, "s9").snapshot(outside)
    outside.write_text("newer")
    assert call("snapshot_restore", snapshot_id=saved).is_error
    assert "secret" not in text(call("snapshot_diff", snapshot_id=saved))
    call("session_rollback", session_id="s9")
    assert outside.read_text() == "newer"


def request(client, headers=None, path="/", method="tools/list"):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method})
    sent = {"Authorization": "Bearer " + "t" * 40, "Content-Type": "application/json"}
    sent.update(headers or {})
    return client.post(path, content=body, headers={k: v for k, v in sent.items() if v})


def test_request_without_token_is_refused(project):
    client = TestClient(server.create_mcp_app(), base_url=LOCAL)
    assert request(client).status_code == 200
    assert request(client, {"Authorization": None}).status_code == 401
    assert request(client, {"Authorization": "Bearer wrong"}).status_code == 401
    assert request(client, {"Authorization": "Bearer é".encode()}).status_code == 401
    assert client.get("/tools").status_code == 401
    assert client.get("/health").status_code == 200


def test_foreign_origin_is_refused(project):
    client = TestClient(server.create_mcp_app(), base_url=LOCAL)
    assert request(client, {"Origin": "http://localhost:3000"}).status_code == 200
    for origin in ("http://evil.example", "null", "http://127.0.0.1.evil.example"):
        assert request(client, {"Origin": origin}).status_code == 403
    assert request(client, {"Host": "evil.example:8900"}).status_code == 403


def test_token_is_made_once_and_kept_private(project, monkeypatch):
    monkeypatch.delenv("AIMRAN_MCP_TOKEN")
    token = server.access_token()
    assert len(token) >= 40 and server.access_token() == token
    kept = get_config().sqlite_path.parent / "mcp.token"
    assert kept.read_text().strip() == token
    if hasattr(os, "getuid"):
        assert kept.stat().st_mode & 0o077 == 0


def test_the_secret_exists_once_the_server_has_started(project, monkeypatch):
    monkeypatch.delenv("AIMRAN_MCP_TOKEN")
    with patch("src.mcp.server.get_repositories"), TestClient(server.create_mcp_app()):
        assert (get_config().sqlite_path.parent / "mcp.token").exists()
