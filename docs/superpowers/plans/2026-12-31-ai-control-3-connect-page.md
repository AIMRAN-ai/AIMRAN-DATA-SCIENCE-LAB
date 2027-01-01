# AI control step 3: Connect page

**Goal:** a person connects Codex, OpenCode, Claude Code, Cursor or VS Code by copying one thing, and can test it.

**Spec:** `docs/superpowers/specs/2026-12-30-ai-control-design.md`

**Decisions**
- It lives on the AI control page, where tools already get their secret. A second page would split one task in two.
- Every setup goes in the person's own settings, never in a project file that could be shared with the secret in it.
- Codex gets a settings block rather than `codex mcp add`, because that command only takes a secret from an environment variable.
- The connection test makes a real MCP round trip with a throwaway secret. Whether the *tool* got through is shown separately, by its last use.

## Tasks
1. `ConnectGuide.For(app, url, token)`: where it goes and what to copy. Tests: each setup parses and holds the address and secret.
2. `LabConnectionTest.RunAsync(user)`: tests for success, not running, and no secret left behind.
3. The page: setup with copy button, test button, "hasn't connected yet" until the tool does.
4. Check with the real Codex, OpenCode and Claude Code programs, then update the documents.
