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

1. **Settings** (top right): project root, max concurrent agents (default 5), max retries (default 3), coordinator (`auto` / `claude` / `opencode` / `stub`) and its model, worker agent (`auto` / `opencode` / `claude` / `stub`) and its model, quota fallback models. Agents can be enabled or disabled. Saved to `.nexus/settings.json`; applies to the next run. The **Agents** section detects OpenCode / Claude Code and installs a missing one via `npm install -g` after showing source + size and asking for confirmation.
2. Type a task and **Submit**. The coordinator (`claude -p`, or a stub if Claude Code isn't installed) decomposes it, forks a fresh shadow worktree per module from the project's committed HEAD, writes an interface + JUnit test into each, and the tasks appear as PENDING.
3. Tasks start as soon as their dependencies are Done and a slot is free. When a task starts, its dependencies' finished code is merged into its worktree, and its contract was generated against their interfaces, so it builds on the real types. Its own changes are still checked on their own. Workers report back over the embedded MCP server; `report_done` runs a test-tamper check, a scope check, then `mvn compile` + `mvn test`.
4. A failed attempt (red build/tests, `report_failed`, no report, or >90 s without heartbeat/progress) is respawned with a resume hint (task, contract, diff so far, failure reason). Quota errors fail over to the next fallback model. After *max retries* the task is ESCALATED. Scope violations and test tampering fail immediately.
5. On a Done card: **Review** shows the changed files + diff, with **Approve**, **Request fix** (respawn with your feedback) and **Reject** (discard the worktree). Approve copies the files into the project with one commit. Approve a dependency before the tasks that use it, or the project won't compile in between. If you edited the same files since the run started (committed or not), you choose **Keep mine** / **Take agent's** / **View both diffs**, or close to postpone.
6. Each run is exported to `.nexus/history/run-*.json`, updated when you approve or reject.
7. Click a task name for its details (status, agent, retries, scope, instruction, log lines). The filter box narrows the board by task, agent or status. The agent panel shows one agent per task: ALIVE while it reports, IDLE when done, DISCONNECTED when it failed or went silent.
8. If NEXUS is closed or crashes mid-run, unfinished tasks resume on the next start from their saved context and the work left in their worktree. Tasks waiting for review stay reviewable. On Windows, agent and build processes are killed when NEXUS exits.
9. **Agent profiles (optional):** to give one agent type its own model, fallbacks or scope, copy `profiles/opencode.yaml` or `profiles/claude.yaml` to `.nexus/profiles/` next to `state.db` and edit it. Fields you leave out fall back to the global Settings. `scope.owns` is an outer limit: a task that changes a file outside it is rejected, even if the file is within its own scope. A broken profile blocks saving Settings and is ignored at startup, with a log line saying so.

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
| UC-11 API / local-model agents | Not planned. NEXUS only drives agent CLIs headlessly. |
| Uninstalling an agent (FR-42) | Agents can be enabled or disabled in Settings. There is no uninstall. |
| Kill-on-exit on Linux/macOS (NFR-Po2) | Windows uses a kill-on-close Job Object. Elsewhere it is best effort on exit, which doesn't survive `kill -9`. |
| agy (Antigravity) | Not supported: its provider no longer permits headless driving. |
