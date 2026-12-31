# AI Control, Step 2: Chat Panel Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** A chat docked beside the workbench that runs the lab through the step 1 tools.

**Architecture:** `LabChat` (one per window) owns the messages and the loop: ask the model, run the tools it names through
`LabToolRunner`, answer, repeat. Each provider keeps the conversation in its own wire format, so what must be sent back
unchanged (thinking blocks, signatures, reasoning items) is never translated. The panel only draws `LabChat`.

**Tech Stack:** .NET 10, Blazor, `Anthropic` 13.25.0 (official SDK), `Markdig` 1.8.0, plain `HttpClient` for Ollama, OpenAI and Gemini.

**Spec:** `docs/superpowers/specs/2026-12-30-ai-control-design.md`, "Step 2 — Chat panel".

## Global Constraints

- Chat acts only through `LabToolRunner`: the same approvals, undo and activity log as outside tools.
- Keys are stored per user in `ISecretStore`, never shown again, never logged, and never sent on after a redirect.
- Model names come from the provider. No model is chosen for the person; the last choice is remembered.
- A provider that fails says so. No switch to another provider or model, on the server side either.
- The panel always says where messages go. An Ollama cloud model, or an Ollama on another computer, is not "this computer".
- Changing the model starts a new chat, so a chat held on this computer is never sent elsewhere by a menu choice.
- Model output is untrusted: no HTML, no remote pictures, only http(s) links.

## Review Focus

- Stop during a tool call: the next message must still work (every call needs an answer).
- A reply cut off in the middle of a tool call: the call must not run.
- Signing out while a reply streams: the reply stops and the next person sees an empty chat.
- A picture link in a reply that would carry data to a website: not loaded.
- A wrong key, no credit, no internet, Ollama not running: each says what to do.

## Interfaces (namespace `AIMRAN_Data_Science_Lab.Services.Agent.Chat`, folder `Services/Agent/Chat`)

```csharp
record ChatModel(string Id, string Name, string? SentTo = null, int? Context = null, int? MostOutput = null);
record ChatToolCall(string Id, string Name, string Arguments);
record ChatToolAnswer(ChatToolCall Call, string Text, bool IsError);
record ChatReply(IReadOnlyList<ChatToolCall> Calls, string? Problem = null);
interface IChatConversation { void Say(string text); void Answer(IReadOnlyList<ChatToolAnswer> answers);
    Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct); }
interface IChatProvider { string Id; string Name; string? KeyPage; string SentTo;
    Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct);
    IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools); }
class ChatProblem(string message) : Exception;   // text for the person
```

### Task 1: The loop
`LabChat`, `LabToolResult.CallId/CanUndo`, `LabCalls.CancelWaiting(user, channel)`. Tests (`ChatTests.cs`, scripted provider): streams text;
runs a tool and sends its result back; waits for approval; Stop answers every open call and withdraws its approval cards; a cut-off reply runs nothing;
stops after 40 rounds and says so; sign-out clears; changing the model starts over; `Undo` from a card.

### Task 2: Keys and choice
`ChatKeys` over `ISecretStore`. Tests: separate per user; the key never appears in what the panel can read; the key file is readable by its owner only.

### Task 3: Ollama — `/api/tags`, `/api/show`, `/api/chat` (NDJSON)
Tests against a stub server: only tool-capable models; cloud models are labelled; tool call and `tool_name` answer; context length asked for, no silent
truncation; not running; error line in the middle of a stream.

### Task 4: OpenAI — `/v1/models`, `/v1/responses` (SSE), `store:false`, `reasoning.encrypted_content`
### Task 5: Gemini — `v1beta/models`, `:streamGenerateContent?alt=sse`, `parametersJsonSchema`, parts sent back unchanged
### Task 6: Claude — `Anthropic` SDK, streaming, caching, blocks sent back unchanged
Tests for each, against a stub server: model list; text stream; tool round trip with the provider's own items unchanged; refusal; cut-off; 401, 429, 500; no redirect.

### Task 7: The panel
`Components/Assistant/ChatPanel.razor`, `ChatMarkdown.cs`, `wwwroot/chatDock.js`, a button in the workbench's top bar, approval cards inside the panel while it is open.
Tests for `ChatMarkdown`: HTML shown as text, pictures as links' text, `javascript:` dropped. Browser run at 1440 and 390 px, dark and light.

### Task 8: Real check and documents
A real Ollama server with a tiny model for the wire format, `docs/ai-control.md`, `CHANGELOG.md`, all suites, push, PR.
