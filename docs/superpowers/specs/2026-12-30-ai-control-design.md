# AI control of the lab — design

Status: approved 2026-12-30. Built in four steps, each finished and tested before the next.

## Intent

The lab's owner wants to do data work by asking for it instead of clicking through pages: from a chat
panel inside the lab, and from AI coding tools they already use (Codex, OpenCode, Claude Code, Cursor,
VS Code). They also want a marketplace that really installs things.

Today none of that works. There is no chat panel. Clients for Ollama, Claude, Gemini and OpenAI exist in
`src/agent/llm_router.py` but nothing calls them. The MCP server in `src/mcp` can list and promote models
but cannot load data, train or chart. The marketplace searches eight sources and installs from none.

Two findings shape everything below:

1. **"Ask first" does not ask.** In a test, an action marked *confirm* ran straight away, and a file was
   written outside the project. That must be fixed before AI gets more control.
2. **Several pages only look functional.** Dataset preview always returns `Column1/2/3`. Cleaning reports
   counts and changes no data. Starting an experiment sets a status and trains nothing. Testing a model
   returns accuracy 0. AI control over these would be control over nothing, so step 1 makes them real.

## Goals

- AI can reach every main feature: load, clean and profile data; train, compare, evaluate and promote
  models; make charts; manage experiments, packages, workspace files and engines.
- One set of rules decides what runs, for the chat panel and for outside tools alike.
- What AI does appears on the normal pages, because it uses the same services as the pages.
- Everything works in the web workbench and the Windows app, and with no internet when Ollama is used.

## Non-goals

- Running Codex or OpenCode inside the lab's window.
- Running VS Code extensions. The lab's editor is not VS Code.
- Remote access. Outside tools connect only from the same computer.
- Letting AI manage users, roles, secrets, or its own permissions.

## Anti-goals

These would make it a failure even if it demos well:

- An action that needs approval runs without one, or AI can approve itself.
- A tool reports success for something that did not happen.
- Data goes to a cloud provider the user did not choose. The Python router does this today when Ollama is
  down; the lab must never do it.
- The Windows isolated mode gets weaker so that an AI tool can work.

## Decided with the owner

- **Codex and OpenCode are used in their own apps**, controlling the lab over MCP.
- **Safe control.** Reading runs freely. File edits can be undone. Training, installs and promotions show
  **Approve / Deny**. Deleting models stays blocked. File access stays inside the project.
- **Chat panel** docked beside the workbench on Windows and web, using Ollama (offline) or the user's own
  Claude, OpenAI or Gemini key, showing each action as it happens.
- **Connect page** with ready-made setup for Codex, OpenCode, Claude Code, Cursor and VS Code, plus a
  connection test.
- **Marketplace** where AI tool servers, Python packages and Hugging Face models are installable, showing
  source, version and permissions before approval. VS Code extensions are labelled "not compatible".
- "Complete control" means AI can reach every main feature and the user approves the risky steps.

## Approaches

**Where the control layer lives**

| Option | For | Against |
|---|---|---|
| **C# in the shared library (chosen)** | Acts on the data the user sees. One copy serves web and Windows. Ships in the offline ZIP. | Windows build can't be checked on Linux; needs CI. |
| Extend `src/mcp` (Python platform) | Already speaks MCP. | Separate database from the workbench, and not in the ZIP. AI would train models the user never sees. |
| Extend `ai-engine` | Has pandas and scikit-learn. | No access to accounts, the lab database or the UI, so it can't ask for approval. |

**How outside tools connect**

| Option | For | Against |
|---|---|---|
| **MCP over HTTP on 127.0.0.1 (chosen)** | Supported by all five tools. Works against the running lab. | Needs a token and browser-attack checks. |
| MCP over stdio | No port. | The tool would start its own copy of the lab, with no window to approve in. |
| Drive each tool's CLI from the lab | One window. | A separate integration, install and login per tool. The owner agreed to skip it. |

**MCP implementation:** the official C# SDK (`ModelContextProtocol.Core` 2.4.1) rather than hand-written
JSON-RPC. Step 4 needs an MCP client too, and protocol versions change. 2.5.0 is skipped because it pulls
11.x `Microsoft.Extensions` packages into a .NET 10 app.

## Step 1 — Safe control

### Make the operations real

- **Preview** reads the file: CSV, TSV and JSON in-process, so it works with every engine stopped; Parquet
  and Excel through the Python engine. Import records true row and column counts.
- **Cleaning** is applied by the Python engine and written to a *new* file, recorded as the dataset's next
  version. The original is never modified.
- **Training** goes through one service that trains, records the run and metrics on an experiment, and
  registers the model. It creates the project and experiment if there is none.
- **Model test** evaluates through the engine and returns real metrics, or an error. Never zeros.
- Engine error messages reach the caller. Today they are thrown away, and "remove rows with missing
  labels" is exactly what an AI needs to fix its own mistake.

### One entry point

Every tool call, from chat or MCP, goes through `LabToolRunner`:

    find tool → check arguments → check role → check risk → approval if needed
      → save undo → run → log

| Risk | Behaviour | Tools |
|---|---|---|
| Free | Runs | list, preview, profile, find outliers, compare, evaluate, predict, read files, status |
| Undoable | Runs; one click undoes it | import from the workspace, clean, chart, create project or experiment, write file |
| Ask | Approve / Deny | train, install or remove a package, promote, run code, start or stop an engine, delete a dataset, experiment or file, import from outside the workspace |
| Blocked | Refused with the reason | delete a model, protected files |

- **Caller.** A call runs as the signed-in person who opened the chat or created the connection. Their
  role is read from the database on every call. Nothing runs unless they are signed in to an open lab window.
- **Approval** is tied to person, connection, tool and exact arguments. It works once and expires after ten
  minutes. Only that person sees it, and only the lab's window can grant it; no tool can.
- **Waiting.** A call waits up to 45 seconds for approval and completion, because Codex gives up at 60.
  After that it returns "waiting for approval" or a job number, and work continues in the background.
- **Workspace.** File tools see one folder. Paths are resolved through links before checking. `.env*`, keys,
  certificates, `.git` and databases are refused even inside it.
- **Undo** is stored on disk before the change. If it can't be stored, the change doesn't happen.
- **Log.** Every call is recorded: who, from which tool, arguments (long text shortened), result, and undo.

### Python platform server

`src/mcp` stays, with the same promises: permission checks happen in `ToolRegistry.call`, *confirm* actions
are refused because that server has no window to ask in, paths are confined, and requests need a token and a
local origin.

## Step 2 — Chat panel

- A dock at the right of the workbench, on every page, that can be resized and hidden.
- The user picks a provider and a model. Model names come from the provider, not from a list in the code.
- Replies stream. Each action shows as a card: what, with which arguments, result, and Undo or Approve/Deny.
- Keys are kept in the existing secret store, per user, and never shown again.
- The panel says where data goes: "Stays on this computer" or "Sent to Anthropic".
- If the provider fails, it says so. It never switches to another one.

## Step 3 — Connect page

- One card per tool with the exact command or file, a copy button, and when it last connected.
- Each tool gets its own token, stored hashed, shown once, revocable by itself.
- **Test connection** makes a real MCP round trip and reports what failed in plain words.
- The connection is off until someone turns it on.

## Step 4 — Marketplace

- A C# service, so it works without the platform service on port 8000.
- **AI tool servers:** the exact command, its source and version are shown before approval. Its tools then
  appear in chat, always as *Ask*, because the lab can't know what they do.
- **Python packages** install through the engine. The offline build's engine forbids live package changes;
  that rule stays and the page says so.
- **Hugging Face:** GGUF models are pulled by Ollama. Other files are downloaded into the workspace.
- **Open VSX** results stay visible and are labelled "not compatible".

## Constraints

- .NET 10, Blazor, SQLite. New tables go in schema version 6.
- `docs/local-runtimes.md` stays true. When engines are isolated and can't open workspace files, tools say so.
- No approval, permission or isolation check may be skipped to make a tool work.
- Plain language in every message a user sees.

## Left to the builder

Tool names and argument schemas, page layout within the existing theme, table design, file layout, and how
each provider is called. Policy levels are fixed in code for now, matching `aimran.toml`.

## Known limits

- Files opened in the workbench's own editor and data viewer live in the browser, not on disk. AI sees a
  file only after it is imported or saved into the workspace.
- The Windows app can't be built on Linux, so it is checked by Windows CI, not by hand.
