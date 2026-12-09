# NEXUS — Multi-Agent Coding Orchestrator

> One control tower. Many agents. No chaos.

NEXUS is a cross-platform desktop app (.NET 8 / Avalonia) that orchestrates multiple AI coding-agent CLIs working in parallel on one codebase. Every LLM call goes through a CLI in headless mode (`claude -p`, `opencode run`) — never an HTTP API.

---

## Running

**Prerequisites:** .NET 8 SDK

```bash
# Clone and build
git clone <repo>
cd nexus
dotnet build

# Run tests
dotnet test

# Launch the app
dotnet run --project src/Nexus.App
```

The app creates `.nexus/state.db` (SQLite, WAL mode) in the application's base directory on first launch. Kill and relaunch — open tasks reload automatically from the database.

---

## Usage

1. **Settings** (top right): project root, max concurrent agents (default 5), max retries (default 3), worker agent (`auto` / `opencode` / `claude` / `stub`), worker model, quota fallback models, coordinator model. Saved to `.nexus/settings.json`; applies to the next run. The **Agents** section detects OpenCode / Claude Code and installs a missing one via `npm install -g` after showing source + size and asking for confirmation.
2. Type a task and **Submit**. The coordinator (`claude -p`, or a stub if Claude Code isn't installed) decomposes it, forks a fresh shadow worktree per module from the project's committed HEAD, writes an interface + JUnit test into each, and the tasks appear as PENDING.
3. Tasks start as soon as their dependencies are Done and a slot is free. Workers report back over the embedded MCP server; `report_done` runs a test-tamper check, a scope check, then `mvn compile` + `mvn test`.
4. A failed attempt (red build/tests, `report_failed`, no report, or >90 s without heartbeat/progress) is respawned with a resume hint (task, contract, diff so far, failure reason). Quota errors fail over to the next fallback model. After *max retries* the task is ESCALATED. Scope violations and test tampering fail immediately.
5. On a Done card: **Review** shows the changed files + diff, with **Approve**, **Request fix** (respawn with your feedback) and **Reject** (discard the worktree). Approve copies the files into the project with one commit. If you edited the same files since the run started (committed or not), you choose **Keep mine** / **Take agent's** / **View both diffs**, or close to postpone.
6. Each run is exported to `.nexus/history/run-*.json`, updated when you approve or reject.

## Architecture

```
┌─────────────────── NEXUS.exe (Avalonia .NET 8) ──────────────────┐
│  Task Input  ──►  StubCoordinator  ──►  NexusOrchestrator         │
│                                              │                     │
│               ChannelWriter<StateEvent>  ◄───┘  (IEventSink)      │
│                      ├─ channel_critical  (bounded, no drop)       │
│                      └─ channel_progress  (bounded, DropOldest)   │
│                                ▼                                   │
│              Single consumer loop (ONLY SQLite writer)             │
│                      ├─ TaskRepository  (Dapper + SQLite)          │
│                      ├─ AgentRepository (Dapper + SQLite)          │
│                      └─ UI notification callbacks                  │
│                                ▼                                   │
│              MainWindowViewModel  ──►  Avalonia UI (Dispatcher)    │
│              [Pending | Running | Done | Failed] + Agent list      │
└───────────────────────────────────────────────────────────────────┘
                               ▼
                         StubAdapter
                   (simulates work, emits progress)
```

**Single-writer invariant:** The only path to SQLite is through the channel consumer loop in `AppHost.HandleEventAsync`. No UI code, no adapter, no MCP code writes the database directly.

---

## Project Structure

```
Nexus.sln
src/
  Nexus.App/        Avalonia UI — Views, ViewModels, AppHost
  Nexus.Core/       Domain model, adapters, pipeline, orchestrator, parsing
  Nexus.Mcp/        Embedded MCP server (7 tools) workers report back to
  Nexus.State/      SQLite + Dapper repositories
tests/
  Nexus.Core.Tests/ xUnit tests (120)
```

---

## Not built yet

| | |
|---|---|
| UC-11 API / local-model agents | API keys in the OS keychain, ollama/lmstudio endpoints. Kept out because NEXUS only drives CLIs headlessly. |
| Resume after a NEXUS restart | Open tasks are restored and marked ESCALATED, because their instruction and contract context isn't persisted. Resubmit them. |
| Per-agent profile YAML (FR-09) | The model and fallbacks are global settings for now. |
| Agent uninstall/remove (FR-42) | Choose the worker in Settings instead. |
| Coordinator adapter choice (FR-36) | The coordinator is always Claude Code (or the stub). Only its model can be configured. |
| Task detail view and filters (UC-03 1a/2a) | Not built. |
| Zombie-process Job Objects / PDEATHSIG | Child processes are killed on cancel, but not if NEXUS itself is hard-killed. |
| agy (Antigravity) | Not supported: its provider no longer permits headless driving. |
