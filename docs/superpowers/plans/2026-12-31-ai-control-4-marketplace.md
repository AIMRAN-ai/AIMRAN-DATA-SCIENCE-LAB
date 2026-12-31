# AI control step 4: Marketplace

**Goal:** find and add AI tool servers, Python packages and Hugging Face models, seeing the source, version and permissions first.

**Spec:** `docs/superpowers/specs/2026-12-30-ai-control-design.md`

**Decisions**
- C# services that talk to each source directly, so the page works without the platform service on port 8000.
- Tool servers: npm (`npx`) and PyPI (`uvx`) packages at an exact version, and remote HTTPS servers. Docker, NuGet and bundles are shown as not supported.
- A tool server starts in an empty folder of its own with a minimal environment, so it isn't handed the lab's keys. It still runs with the account's rights, and the page says so.
- Its tools appear in the lab's chat only, always as *Ask*, whatever they claim about themselves.
- Values a person fills in (keys, paths) are kept in the encrypted store. AI can add only servers that need none.
- Models: a GGUF file is pulled by Ollama; other files go to `models/` in the lab's folder at a fixed revision, checked against their hash. Files that can run code when opened are left out.
- The conda, crates.io and NuGet searches go: they only listed names, and the lab can't use Rust or .NET packages. AIMRAN's own catalog stays on the Extensions page; it has no address yet.

## Tasks
1. Sources: registry, PyPI, Hugging Face, Open VSX. Tests with recorded formats and hostile entries.
2. Tool servers: add, start, list, call, remove; the runner and chat use them. Tests against a real MCP endpoint.
3. Model downloads and Ollama pulls, with hash checks. Tests.
4. AI tools: `marketplace_search`, `tool_server_add`, `model_download`.
5. The page. Browser check at 1440 and 390 px.
6. Real check with `npx` and `uvx` servers and a real PyPI install; documents.
