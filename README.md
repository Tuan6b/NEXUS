# NEXUS — Multi-Agent Coding Orchestrator

> One control tower. Many agents. No chaos.

NEXUS is a cross-platform desktop app (.NET 8 / Avalonia) that orchestrates multiple AI coding-agent CLIs working in parallel on one codebase. Work happens in **sessions**: each has its own chat, git worktree, environment and terminals. Agents are Claude Code, OpenCode, or any connected API or local model, which OpenCode runs headlessly with your key.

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

1. **Open a folder**, then describe the work. A new session gets its own git worktree on a `nexus/<name>` branch (or uses the project folder if you choose that), plus an environment: a setup script, files to copy, variables, and Test, Build and Run actions that open in the built-in terminal.
   - **Chat** talks to one agent. *Ask first*, *Accept edits*, *Plan only* and *Full access* set what it may do. Claude Code asks in the conversation; OpenCode cannot ask headlessly, so it is refused instead and says so.
   - **Task** splits the work into subtasks that agents build in parallel, as described below. It works for any kind of project. It needs git: in a folder without it NEXUS offers to set it up, and if the repository is in a folder inside, to work there.
   - **Settings** connects providers (or a custom base URL), installs agents, and picks the coordinator, fallback models, limits, MCP servers, theme and home background.
2. In Task mode the coordinator (set in **Settings, Team and roles**) decomposes the task, forks a fresh shadow worktree per module from the session's committed HEAD, and says how the parts fit together. In a Maven project that is an interface + JUnit test in each worktree; in any other project every agent gets the list of all parts with the files, names and formats each one promises. The earlier messages of the session go along, and so does what the team did before (see Team memory). It calls only the roles a request needs, and the conversation says who was called and who was not. A question that changes no file it answers itself. A change to work that waits for your approval goes to the agent that made it. The agent in the message box does the work, together with the rest of the team (see below).
3. Tasks start as soon as their dependencies are Done and a slot is free. When a task starts, its dependencies' finished code is merged into its worktree, and its contract was generated against their interfaces, so it builds on the real types. Its own changes are still checked on their own. Workers report back over the embedded MCP server; `report_done` runs a test-tamper check, a scope check, then `mvn compile` + `mvn test`. A project without `pom.xml` is checked with the Setup, Build and Test commands of the session's environment instead; without a Build or Test command nothing is run, and the session says so. NEXUS never runs a script only because it is in the project, since an agent may have written it.
4. A failed attempt (red build/tests, `report_failed`) is respawned with a resume hint (task, contract, diff so far, failure reason). After *max retries* the task is ESCALATED. When a model gives no answer at all (nothing for more than 90 s, it stops without a result, or its quota is used up) **the next model takes over** and continues from the files so far, and the conversation says so. First come the fallback models from Settings for the worker (unless they are Claude Code's), then up to three of the other models you can use: the next weaker one, then one from each other provider, because a whole provider may be down (your code then goes to that provider too; work on a local model only moves to another local one). Claude Code always comes last, and it takes over only while it is under its limit (**Roles per model**, below); if nobody else is left, the task stops and the conversation says why. A takeover does not count as a retry. The agent that lost the task is ended, and every attempt has its own id: if the old one still calls, for example because its quota is back, NEXUS tells it that the task is finished or with another model and refuses its reports and all its tool calls. An OpenCode model that is writing one long file gets up to 5 minutes more, because OpenCode says nothing meanwhile. If Claude Code is the coordinator and fails or takes longer than 10 minutes, OpenCode plans instead if the coordinator is Automatic, and last Sonnet. Scope violations and test tampering fail immediately.
5. When a subtask is ready, click it: **Changes** shows its files and diff, with **Approve and merge**, **Request a fix** and **Reject** (discards its work). Approving makes one commit on the session's branch. Approve a dependency before the subtasks that use it, or the session won't compile in between. If you edited the same files since the run started, you choose **Keep mine**, **Take the agent's** or **Compare**. When the session is done, commit it or open a pull request from its action button.
6. Each run is exported to `.nexus/history/run-*.json`, updated when you approve or reject.
7. **Plan** and **Log** show a subtask's contract, scope, attempt and what its agent reported. Ctrl K searches sessions, subtasks and commands; Settings lists the other shortcuts.
8. If NEXUS is closed or crashes mid-run, unfinished tasks resume on the next start from their saved context and the work left in their worktree. Tasks waiting for review stay reviewable. On Windows, agent and build processes are killed when NEXUS exits.
9. **Agent profiles (optional):** to give one agent type its own model, fallbacks or scope, copy `profiles/opencode.yaml` or `profiles/claude.yaml` to `.nexus/profiles/` next to `state.db` and edit it. Fields you leave out fall back to the global Settings. `scope.owns` is an outer limit: a task that changes a file outside it is rejected, even if the file is within its own scope. A broken profile blocks saving Settings and is ignored at startup, with a log line saying so.

### Team and roles

**Settings, Team and roles** holds the builders beside the one in the message box. Add the same provider as often as you like with different models, for example Claude Code with Sonnet, Claude Code with Haiku and two OpenCode models, and say what each is good for. The coordinator gives every subtask to one of them, and they work at the same time up to the parallel limit. OpenCode processes start one after another because they share a database; once started they run side by side.

| Role | When | What it does |
|---|---|---|
| Researcher | before the plan | Looks up current versions, APIs and pitfalls on the internet. Cannot read the project. |
| Designer | before the plan, beside the researcher | Reads the project and writes a design brief: reference, voice, fonts, color tokens, grid, motion, states and a list of forbidden defaults. The coordinator and every builder get it. Says so and stops if nothing visible changes. |
| Tester | after the builders | Writes tests across the subtasks in `src/test/java/integration` or `tests/integration`, and NEXUS runs them. If the project cannot run tests, it reads how the parts fit together. |
| Information assurance | after the builders | Reviews the combined result for secrets, access checks, injection and personal data. |
| Lawyer | after the builders | Checks licenses, privacy rules, notices and terms of service. Not legal advice. |

Each role can be switched off or given its own agent and model. **Auto, best models** shares out the strongest models you can use when the task starts: Claude Code if it is signed in, and the models you switched on for your connected providers. **Roles per model** (1 to 5, normally 2) is how many roles may use the same one before Auto takes the next best. Claude Code counts as one model here, because Opus, Sonnet and Haiku use the same account. It also gets at most that many subtasks, if another builder or connected model can take the rest, and it takes over from models that fail only up to the same number: as many roles and as many subtasks per run. Designer, information assurance and tester choose first; roles you gave a model yourself count too; when all are full, the least used goes on. There is no neutral measure of strength, so it goes by the maker's price and by age from the bundled model list; it never picks a model that list doesn't know, and uses the session's agent if nothing is left. All are on by default, which means they may be called. If a check finds problems, merging asks you first: send the findings to the agents, which fix them and are checked again, or approve anyway. OpenCode's web search sends its queries to Exa.

### Team memory

What the team makes and learns stays in the project, in its `.nexus` folder, so the next request builds on it, also from another session:

| File | What is in it |
|---|---|
| `memory.md` | Decisions and facts the coordinator noted, one per line |
| `design.md`, `research.md` | The designer's and the researcher's last report. Builders get them until a new one replaces them, so those two are not called again for the same thing |
| `runs/` | One file per run: the request, who did what, whether you approved it, and all reports |
| `chats/` | One file per session with the conversation |

The coordinator gets the facts and the last five runs with every request, and a chat gets them when it starts or when the team worked since its last answer. You can edit or delete any of these files. Git ignores the folder, and strings that look like keys are removed before writing. An agent that wants to change these files needs your yes.

API models you connect in Settings run without your own `opencode.json`, so a mistake in that file cannot stop them. The OpenCode agent itself still uses it. Both need OpenCode **1**; version 2 has another config format and is shown in Settings as not usable.

### Guard

Before an agent of Claude Code or OpenCode uses a tool, NEXUS judges the action, also in *Full access* and inside subagents. Reading keys and passwords, cloud credentials, turning off protection and running a downloaded script are examples of what it stops. In a chat it asks you when an action may be fine, such as `git push`; in Task mode, where nobody is there to answer, it refuses. An agent that keeps trying dangerous actions is stopped. If the guard cannot be reached or did not load, the agent does not run. **Settings, Guard** has the switch and the log.

The guard judges by rules and is not a sandbox: a program that an allowed command starts is not watched, and neither is what you type in the terminal. It checks where a web address leads before an agent opens it, but not where the site redirects to afterwards.

## Architecture

```
Message box ─► AppHost ─┬─ Chat ─► ChatRunner ──────────► claude / opencode, in the session's folder
                        └─ Task ─► NexusOrchestrator ─┬─► coordinator: plan, contracts, tests
                                                      └─► workers: one shadow worktree per subtask
agents ─► NexusMcpServer (progress, contracts, permission) ─┐
AppHost, orchestrator, chat ────────────────────────────────┴─► event channels ─► one consumer ─► SQLite ─► UI
```

**Single-writer invariant:** The only path to SQLite is through the channel consumer loop in `AppHost.HandleEventAsync`. No UI code, no adapter, no MCP code writes the database directly.

---

## Project Structure

```
Nexus.sln
src/
  Nexus.App/        Avalonia UI — Views, ViewModels, AppHost
  Nexus.Core/       Domain model, adapters, pipeline, orchestrator, parsing
  Nexus.Mcp/        Embedded MCP server: workers report back, chats ask for permission
  Nexus.State/      SQLite + Dapper repositories
tests/
  Nexus.Core.Tests/ xUnit tests of everything below the UI
  Nexus.App.Tests/  the real window driven headlessly; set NEXUS_SHOTS to a folder for screenshots
```

---

## Not built yet

| | |
|---|---|
| Shared files between copies | Every agent works in a full copy of the repository, so a project with many large files needs that space several times until you approve or reject the work. |
| Commands for Task agents | They read and write text files only. They cannot install packages, download or make images. Chat can. |
| Remote environments | Sessions run on this machine. There is no WSL, SSH or container environment. |
| A sandbox for agents | The guard judges each action by rules. It does not isolate the process. |
| API keys on Linux/macOS | Keys are saved in Windows Credential Manager. Elsewhere, set the provider's environment variable. |
| Uninstalling an agent (FR-42) | Agents can be enabled or disabled in Settings. There is no uninstall. |
| Kill-on-exit on Linux/macOS (NFR-Po2) | Windows uses a kill-on-close Job Object. Elsewhere it is best effort on exit, which doesn't survive `kill -9`. |
| agy (Antigravity) | Not supported: its provider no longer permits headless driving. |
