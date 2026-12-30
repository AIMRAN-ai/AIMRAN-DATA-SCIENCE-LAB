# Safe Control Implementation Plan (step 1 of 4)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** AI can use every main feature of the lab through one guarded entry point that asks, undoes and logs.

**Architecture:** Lab operations that only look functional are made real first, in the services the pages already
use. A tool catalog then exposes those services, and `LabToolRunner` applies role, risk, approval, undo and logging
to every call. An MCP endpoint on 127.0.0.1 and an "AI control" page sit on top.

**Tech Stack:** .NET 10, Blazor, Microsoft.Data.Sqlite, ModelContextProtocol.Core 2.4.1, xUnit 2.9.3; FastAPI, pandas.

**Spec:** `docs/superpowers/specs/2026-12-30-ai-control-design.md`

## Global Constraints

- New tables go in schema version 6 in `DatabaseInitializer`.
- A call waits at most 45 seconds before returning "waiting for approval" or "still running".
- Approvals work once and expire after 10 minutes. Only the lab's window can grant one.
- File tools never leave the workspace folder. `.env*`, keys, certificates, `.git` and databases are refused.
- If undo can't be stored, the change doesn't happen. No tool reports success for work that didn't happen.
- Isolated engines stay isolated. Tools say what they can't do instead.
- User-facing messages are plain sentences that say what to do next.
- C# paths below are relative to `AIMRAN Data Science Lab/`; `Shared/` means `AimranDataScienceLab.Shared/`.

## Review Focus

1. **CSV files from real spreadsheets**: quoted commas, line breaks inside quotes, a byte-order mark, `;` separators,
   ragged rows. Preview must show true columns or a clear error, never shifted data. (Task 1)
2. **The Python engine is stopped** when AI cleans, trains or charts: a sentence saying to start it, not a socket error. (Task 2)
3. **The file changed after AI edited it**: undo must refuse rather than discard the person's newer work. (Task 6)
4. **The person answers late**, after the AI tool gave up waiting: approving still runs the action once, and the
   AI can fetch the result. (Task 5)
5. **Sign-out, role change or a closed window** while a call is waiting: the call must not run. (Task 5)

---

### Task 1: Real preview and counts

**Files:** Create `Shared/Services/Data/TableReader.cs`, `AimranDataScienceLab.Shared.Tests/` (xUnit project, added to
`.slnx`, `workbench.yml`, and the MAUI project's exclude lists). Modify `Shared/Services/Sqlite/SqliteDatasetService.cs`,
`Shared/Components/Pages/Datasets.razor`, `ai-engine/routers/tables.py` (new), `ai-engine/main.py`.

**Interfaces — produces:**
- `record TableSlice(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, int TotalRows)`
- `static class TableReader { bool CanRead(string path); Task<TableSlice> ReadAsync(string path, int maxRows, CancellationToken ct); }` for `.csv .tsv .txt .json .jsonl`; throws `InvalidDataException` with a plain message.
- `POST /api/tables/preview {dataset_path, rows}` → `{columns, rows, total_rows}` for the formats `read_table` accepts.
- `IPythonEngineClient.PreviewTableAsync(string path, int rows, CancellationToken)`.

- [ ] Tests: `Reads_quoted_commas_and_line_breaks`, `Drops_byte_order_mark`, `Detects_semicolon_separator`,
  `Rejects_rows_with_more_cells_than_the_header` (message names the line), `Pads_short_rows`, `Counts_all_rows_but_returns_only_the_first`,
  `Reads_json_records_and_json_lines`, `Import_records_true_counts`, `Preview_returns_real_columns`.
- [ ] Implement. `CreateAsync` fails for a missing or unreadable file instead of recording it.
- [ ] Datasets page: show the preview, and show the error when an import fails.
- [ ] Run `dotnet test AimranDataScienceLab.Shared.Tests` and the ai-engine tests. Commit.

### Task 2: Engine errors and timeouts reach the caller

**Files:** Modify `AimranDataScienceLab.Gateway/Clients/PythonEngineClient.cs`, `Configuration/GatewayOptions.cs`, `GatewayServiceExtensions.cs`.

**Interfaces — produces:** `class EngineRequestException : HttpRequestException` whose `Message` is FastAPI's `detail`;
`PythonEngineConfig.LongTimeout` (30 minutes) for train, clean, run code, install and uninstall.

- [ ] Tests with a stub `HttpMessageHandler`: `Detail_text_becomes_the_message`, `Validation_list_becomes_readable`,
  `Stopped_engine_says_to_start_it`, `Training_is_not_cut_off_at_the_short_timeout`.
- [ ] Implement with one private `PostAsync<T>` used by every POST method. Commit.

### Task 3: Workspace folder and path guard

**Files:** Create `Shared/Services/LabWorkspace.cs`. Modify `Shared/Engine/EngineManager.cs`, `SqliteDatasetService.cs`.

**Interfaces — produces:** `sealed class LabWorkspace(string? root = null)` with `Root`, `Resolve(string path)` (throws
`WorkspaceException`), `Relative(string fullPath)`, `Contains(string fullPath)`, `NewFile(string folder, string name, string extension)`,
`static bool IsProtected(string path)`. Default root: `AIMRAN_WORKSPACE`, else the portable build's `Data`, else `Documents/AIMRAN Lab`.

- [ ] Tests: `Refuses_parent_and_absolute_paths_outside`, `Refuses_a_link_that_leaves_the_folder`, `Refuses_protected_names`
  (`.env`, `.env.local`, `id_rsa`, `x.pem`, `.git/config`, `lab.db`), `Refuses_a_sibling_folder_with_the_same_prefix`,
  `Refuses_alternate_streams_and_device_names`, `Never_reuses_an_existing_name`.
- [ ] Dataset import copies files from elsewhere into `datasets/`. The engine starts with `AIMRAN_DATA_DIR` set to the
  root, except when isolated. Commit.

### Task 4: Cleaning, training and model tests do the work

**Files:** Create `ai-engine/cleaning_ops.py`, `ai-engine/tests/test_cleaning.py`, `Shared/Services/MachineLearning/ModelTraining.cs`.
Modify `ai-engine/routers/cleaning.py`, `schemas.py`, `Shared/Services/Local/LocalDataCleaningService.cs`,
`Sqlite/SqliteExperimentService.cs`, `Sqlite/SqliteModelService.cs`, `IExperimentService.cs`, `IModelService.cs`, and the
`DataCleaningStudio`, `Experiments`, `Models` pages.

**Interfaces — produces:**
- `POST /api/cleaning/apply {dataset_path, output_path, steps:[{operation, columns, options}]}` → row, column and cell
  counts before, after and per step. Never overwrites a file.
- `IDataCleaningService.ApplyAsync(Guid datasetId, IReadOnlyList<CleaningStep> steps, CancellationToken)` →
  `CleaningOutcome(Dataset Result, int RowsBefore, int RowsAfter, IReadOnlyList<CleaningStepOutcome> Steps)`.
- `IModelTraining.TrainAsync(TrainingRequest, CancellationToken)` → `TrainingOutcome(MlModel Model, Experiment Experiment, int RunNumber, …)`.
- `IExperimentService.RecordRunAsync(Guid, ExperimentRun, …)`; `IModelService.SetStatusAsync(Guid, ModelStatus, …)`.

- [ ] Python tests: one per operation, plus `test_original_file_is_untouched`, `test_refuses_existing_output`, `test_unknown_column_is_named`.
- [ ] C# tests against a stub engine: `Cleaning_creates_the_next_version`, `Failed_training_is_recorded_as_failed`,
  `Training_registers_the_model_with_its_metrics`, `Test_returns_engine_metrics_or_throws`.
- [ ] Operations the engine can't do return `Success = false` with the reason. Commit.

### Task 5: Tool runner, approvals and presence

**Files:** Create under `Shared/Services/Agent/`: `LabTool.cs`, `LabToolCatalog.cs`, `LabCalls.cs`, `LabPresence.cs`, `LabToolRunner.cs`.

**Interfaces — produces:**
- `enum ToolRisk { Free, Undoable, Ask, Blocked }`
- `record LabCaller(Guid UserId, string Client, string Channel)`; `record LabToolResult(string Text, bool IsError, byte[]? Image)`
- `record LabTool(string Name, string Title, string Description, IReadOnlyList<ToolParameter> Parameters, AimranPermission Permission, …)`
- `LabToolRunner.CallAsync(LabCaller caller, string tool, JsonElement arguments, TimeSpan patience, CancellationToken ct) : Task<LabToolResult>`
- `LabCalls`: `WaitingFor(Guid userId)`, `Decide(Guid userId, string callId, bool approve)`, `event Action<Guid> Changed`.
- `LabPresence.FindAsync(Guid userId)` → the signed-in window, or null. `LabWindow` is scoped and registers itself.

A call *is* its approval: approving starts that stored call, so nothing can be swapped in later. The same call sent
again while the first is open joins it instead of asking twice.

- [ ] Tests: `Ask_does_not_run_until_approved`, `Denied_call_never_runs`, `Approval_runs_exactly_once`,
  `Late_approval_still_runs_and_result_can_be_fetched`, `Another_person_cannot_approve`, `Expired_call_never_runs`,
  `Role_change_while_waiting_stops_the_call`, `Signed_out_owner_is_refused`, `Viewer_is_refused`, `Blocked_tool_never_runs`,
  `Unknown_and_wrong_arguments_are_named`, `Tool_error_text_is_returned`, `Same_call_twice_asks_once`.
- [ ] Implement. Commit.

### Task 6: Undo and activity log

**Files:** Modify `AimranDataScienceLab.Engine/Data/DatabaseInitializer.cs` (V6: `agent_activity`, `agent_undo`, `agent_connections`).
Create `Shared/Services/Agent/UndoStore.cs`, `ActivityLog.cs`.

**Interfaces — produces:** `UndoScope.BeforeChangeAsync(string fullPath)`, `UndoScope.Created(string kind, Guid id)`;
`UndoStore.UndoAsync(Guid userId, string undoId)`; `ActivityLog.Recent(Guid userId, int count)`.

- [ ] Tests: `Undo_restores_an_overwritten_file`, `Undo_removes_a_new_file`, `Undo_restores_a_deleted_file`,
  `Undo_removes_a_created_dataset_and_its_copy`, `Undo_refuses_when_the_file_changed_since`, `Undo_works_once`,
  `Change_is_refused_when_undo_cannot_be_stored`, `Upgrade_from_version_5_keeps_data`, `Long_arguments_are_shortened_in_the_log`,
  `Calls_left_open_by_a_crash_are_marked_interrupted`.
- [ ] Implement. Commit.

### Task 7: The tools

**Files:** Create `Shared/Services/Agent/Tools/{DatasetTools,ModelTools,FileTools,SystemTools}.cs`.

| Risk | Tools |
|---|---|
| Free | `lab_status` `dataset_list` `dataset_preview` `dataset_profile` `dataset_outliers` `project_list` `experiment_list` `model_list` `model_compare` `model_evaluate` `model_predict` `package_list` `file_list` `file_read` `file_search` `call_status` |
| Undoable | `dataset_import` `dataset_clean` `chart_create` `project_create` `experiment_create` `file_write` `undo` |
| Ask | `dataset_import` from outside the workspace, `dataset_delete` `experiment_delete` `file_delete` `model_train` `model_promote` `package_install` `package_uninstall` `code_run` `runtime_control` |
| Blocked | `model_delete` |

- [ ] Tests: `Every_tool_has_a_valid_schema_and_a_permission`, `Risk_table_matches_the_plan` (the table above, literally),
  one behaviour test per tool against a temporary database and workspace, `Datasets_can_be_named_or_given_by_id`,
  `Ambiguous_names_list_the_choices`.
- [ ] Implement. `code_run` goes through `IExecutionSandbox`, so its existing rules still apply. Commit.

### Task 8: MCP endpoint

**Files:** Create `Shared/Services/Agent/Mcp/LabMcpServer.cs`, `LabConnections.cs`. Modify the Shared project file.

**Interfaces — produces:** `LabMcpServer.StartAsync(int port)`, `StopAsync()`, `Url`; `LabConnections.Create(Guid userId, string app)`
→ `(Connection, string Token)`, `Find(string token)`, `Revoke`, `List`. Default port 8901. Only the token's SHA-256 is stored.

- [ ] Tests with the SDK's own client: `Lists_and_calls_tools`, `Wrong_or_missing_token_is_refused`, `Revoked_token_is_refused`,
  `Foreign_origin_and_host_are_refused`, `Busy_port_gives_a_clear_error`, `Waiting_call_returns_before_the_client_gives_up`.
- [ ] Implement. Commit.

### Task 9: AI control page and approval cards

**Files:** Create `Shared/Components/Assistant/ApprovalCards.razor`, `Shared/Components/Pages/AiControl.razor`. Modify `MainLayout.razor`,
`NavMenu.razor`, `AccessRoute.razor`, `DataScienceLabServiceExtensions.cs`.

- [ ] Cards appear on every page and show who is asking, what will happen in one sentence, the exact arguments, and Approve / Deny.
- [ ] The page turns the outside connection on and off, creates and revokes a connection, and lists activity with Undo.
- [ ] Check in a browser at 1440 px and 390 px, in the dark and light themes. Commit.

### Task 10: Python platform server

**Files:** Modify `src/mcp/registry.py`, `src/mcp/server.py`, `src/mcp/tools/{codebase,platform,snapshot}.py`, `src/agent/permissions.py`.
Test: `tests/test_mcp_safety.py`.

- [ ] Tests: `test_confirm_actions_are_refused`, `test_write_outside_project_is_refused`, `test_link_out_of_project_is_refused`,
  `test_protected_files_are_refused`, `test_rm_dash_r_dash_f_is_denied`, `test_shell_operators_are_not_read_only`,
  `test_new_file_can_be_undone`, `test_write_is_refused_when_snapshot_fails`, `test_request_without_token_is_refused`,
  `test_foreign_origin_is_refused`.
- [ ] Implement in `ToolRegistry.call`, so no tool can forget it. Run the whole Python suite. Commit.

### Task 11: Check it for real

- [ ] Start the web workbench and Python engine. With an MCP client: import a CSV, profile, clean, train (approve in the
  browser), compare, chart, then undo. Confirm each result on the normal pages.
- [ ] Run every suite, plus flake8, black, isort, mypy and bandit as CI does. Update `CHANGELOG.md` and `docs/`.
