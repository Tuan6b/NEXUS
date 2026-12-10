using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

// Run view: one run at a time (newest first in the sidebar), its subtasks as rows,
// the selected subtask in the detail panel. FR-31's realtime board is the subtask table.
public partial class MainWindowViewModel : ObservableObject
{
    private AppHost? _host;
    private string? _pendingInstruction;
    private readonly Dictionary<string, TaskCardViewModel> _cards = new();
    // Contracts are published before their task exists, so park them until it does.
    private readonly Dictionary<string, List<ContractRow>> _parkedContracts = new();

    [ObservableProperty] private string _taskInput = "";
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private bool _isComposing = true;
    [ObservableProperty] private RunViewModel? _selectedRun;
    [ObservableProperty] private TaskCardViewModel? _selectedTask;
    [ObservableProperty] private string _runSummary = "";

    public ObservableCollection<RunViewModel> Runs { get; } = new();
    public ObservableCollection<AgentStatusViewModel> Agents { get; } = new();
    // UC-03 step 3 / FR-32: activity log, newest entry first
    public ObservableCollection<string> ActivityLog { get; } = new();

    public StageViewModel[] Stages { get; } =
    [
        new() { Index = "01", Name = "Plan" },
        new() { Index = "02", Name = "Build" },
        new() { Index = "03", Name = "Review" },
        new() { Index = "04", Name = "Merged", IsLast = true }
    ];

    public bool HasRuns => Runs.Count > 0;
    public bool ShowRun => !IsComposing && SelectedRun is not null;

    public MainWindowViewModel()
    {
        Runs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRuns));
        RefreshStages();
    }

    public void SetHost(AppHost host)
    {
        _host = host;
        _host.TaskCreated += OnTaskCreated;
        _host.TaskStatusChanged += OnTaskStatusChanged;
        _host.TaskProgressUpdated += OnTaskProgressUpdated;
        _host.AgentRegistered += OnAgentRegistered;
        _host.TasksRestored += OnTasksRestored;
        _host.RunStarted += OnRunStarted;
        _host.ContractPublished += OnContractPublished;
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        if (_host is null || string.IsNullOrWhiteSpace(TaskInput)) return;
        IsSubmitting = true;
        var submitted = TaskInput;
        _pendingInstruction = submitted;
        try
        {
            Log($"Submitting: \"{submitted}\"");
            await _host.SubmitTaskAsync(submitted);
            TaskInput = "";
            IsComposing = false;
        }
        catch (InvalidOperationException ex)
        {
            // UC-01 Alt 4a: circular dependency or other submit-time validation error
            Log($"[Error] {ex.Message}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private bool CanSubmit() => !IsSubmitting && !string.IsNullOrWhiteSpace(TaskInput);

    [RelayCommand]
    private void NewRun() => IsComposing = true;

    [RelayCommand]
    private void CancelNewRun() => IsComposing = !HasRuns;

    // UC-07 Approve — merges the worktree into the real project repo (FR-28) after the
    // dev-edit guard (FR-29/UC-08) runs.
    [RelayCommand]
    private async Task ApproveAsync(string taskId)
    {
        if (_host is null) return;
        try
        {
            await _host.ApproveTaskAsync(taskId);
            if (_cards.TryGetValue(taskId, out var card))
            {
                card.Merged = true;
                RefreshRun(card.RunId);
            }
            Log($"Task '{taskId}' approved and merged into the project repo");
        }
        catch (DevEditConflictException ex)
        {
            // UC-08: full 3-choice resolution UI is a follow-up — surface it, leave the worktree.
            Log($"[Conflict] {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            Log($"[Error] {ex.Message}");
        }
    }

    // UC-07 Reject: discard the worktree, do not merge.
    [RelayCommand]
    private async Task RejectAsync(string taskId)
    {
        if (_host is null) return;
        try
        {
            await _host.RejectTaskAsync(taskId);
            Log($"Task '{taskId}' rejected — worktree discarded");
        }
        catch (InvalidOperationException ex)
        {
            Log($"[Error] {ex.Message}");
        }
    }

    partial void OnTaskInputChanged(string value) => SubmitCommand.NotifyCanExecuteChanged();
    partial void OnIsSubmittingChanged(bool value)
    {
        SubmitCommand.NotifyCanExecuteChanged();
        RefreshStages();
    }

    partial void OnIsComposingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRun));
        RefreshStages();
    }

    partial void OnSelectedRunChanged(RunViewModel? value)
    {
        OnPropertyChanged(nameof(ShowRun));
        SelectedTask = value?.Tasks.FirstOrDefault(t => t.IsRunning) ?? value?.Tasks.FirstOrDefault();
        RefreshStages();
    }

    private void Log(string message)
    {
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Dispatcher.UIThread.Post(() => ActivityLog.Insert(0, entry));
    }

    private RunViewModel GetOrAddRun(string runId, string title)
    {
        var run = Runs.FirstOrDefault(r => r.RunId == runId);
        if (run is not null) return run;
        run = new RunViewModel { RunId = runId, Title = title };
        Runs.Insert(0, run);
        SelectedRun = run;
        return run;
    }

    private void OnRunStarted(string runId, string instruction, DateTimeOffset startedAt) =>
        Dispatcher.UIThread.Post(() =>
        {
            var run = GetOrAddRun(runId, instruction);
            run.Title = instruction;
            run.StartedAt = startedAt.ToLocalTime().ToString("HH:mm");
            RefreshRun(runId);
        });

    private void OnContractPublished(string module, string method, string signature) =>
        Dispatcher.UIThread.Post(() =>
        {
            var row = new ContractRow(method, signature);
            if (_cards.TryGetValue(module, out var card)) card.Contracts.Add(row);
            else
            {
                if (!_parkedContracts.TryGetValue(module, out var list))
                    _parkedContracts[module] = list = new();
                list.Add(row);
            }
        });

    private void AddCard(TaskItem item)
    {
        var card = TaskCardViewModel.FromDomain(item);
        if (_parkedContracts.Remove(item.Id, out var parked))
            foreach (var c in parked) card.Contracts.Add(c);
        _cards[item.Id] = card;
        GetOrAddRun(item.RunId, _pendingInstruction ?? "Restored run").Tasks.Add(card);
    }

    private void OnTaskCreated(TaskItem item) =>
        Dispatcher.UIThread.Post(() =>
        {
            AddCard(item);
            RefreshRun(item.RunId);
            Log($"Task '{item.Id}' created → PENDING (owns: {string.Join(", ", item.OwnsFiles)})");
        });

    private void OnTaskStatusChanged(string taskId, TaskStatus newStatus) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_cards.TryGetValue(taskId, out var card)) return;
            card.Status = newStatus;
            RefreshRun(card.RunId);
            Log($"Task '{taskId}' → {newStatus}");
        });

    private void OnTaskProgressUpdated(string taskId, int percent, string note) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_cards.TryGetValue(taskId, out var card)) return;
            card.ProgressPercent = percent;
            card.StatusNote = note;
            if (percent == 100)
                Log($"Task '{taskId}' reached 100%");
        });

    private void OnAgentRegistered(AgentInfo info) =>
        Dispatcher.UIThread.Post(() =>
        {
            var existing = Agents.FirstOrDefault(a => a.AgentId == info.Id);
            if (existing is not null)
            {
                existing.LiveStatus = info.Live;
                existing.LastSeen = info.LastSeen.ToString("HH:mm:ss");
            }
            else
            {
                Agents.Add(AgentStatusViewModel.FromDomain(info));
            }
            Log($"Agent '{info.Id}' registered (type: {info.AdapterType}, status: {info.Live})");
        });

    private void OnTasksRestored(IEnumerable<TaskItem> tasks) =>
        Dispatcher.UIThread.Post(() =>
        {
            var list = tasks.ToList();
            foreach (var t in list) AddCard(t);
            foreach (var runId in list.Select(t => t.RunId).Distinct()) RefreshRun(runId);
            if (list.Count > 0)
            {
                IsComposing = false;
                Log($"Restored {list.Count} open task(s) from previous session");
            }
        });

    private void RefreshRun(string runId)
    {
        var run = Runs.FirstOrDefault(r => r.RunId == runId);
        if (run is null) return;
        var t = run.Tasks;
        run.State = t.Any(x => x.IsRunning || x.IsWaiting) ? "running"
            : t.Any(x => x.IsReviewable) ? "review"
            : t.Count > 0 && t.All(x => x.IsFailed) ? "failed"
            : t.Count > 0 ? "done" : "planned";
        if (run != SelectedRun) return;
        SelectedTask ??= t.FirstOrDefault(x => x.IsRunning) ?? t.FirstOrDefault();
        RefreshStages();
    }

    private void RefreshStages()
    {
        var t = IsComposing ? null : SelectedRun?.Tasks;
        var (plan, build, review, merge) = (Stages[0], Stages[1], Stages[2], Stages[3]);
        if (t is null || t.Count == 0)
        {
            foreach (var s in Stages) { s.IsActive = false; s.IsDone = false; }
            plan.IsActive = IsSubmitting;
            plan.Note = "decompose + contracts";
            build.Note = "agents write code";
            review.Note = "approve or reject";
            merge.Note = "into your repo";
            RunSummary = "";
            return;
        }

        int n = t.Count, running = t.Count(x => x.IsRunning), waiting = t.Count(x => x.IsWaiting),
            reviewable = t.Count(x => x.IsReviewable), failed = t.Count(x => x.IsFailed),
            merged = t.Count(x => x.Merged), contracts = t.Sum(x => x.Contracts.Count);
        bool building = running + waiting > 0;

        plan.IsDone = true; plan.IsActive = false;
        plan.Note = $"{n} subtasks · {contracts} contracts";
        build.IsActive = building; build.IsDone = !building;
        build.Note = building ? $"{running} running · {waiting} waiting"
            : failed > 0 ? $"finished · {failed} failed" : "all finished";
        review.IsActive = reviewable > 0; review.IsDone = !building && reviewable == 0;
        review.Note = $"{reviewable} awaiting you";
        merge.IsDone = merged > 0 && merged + failed == n; merge.IsActive = false;
        merge.Note = $"{merged} of {n} merged";

        RunSummary = $"{running} running · {waiting} waiting · {reviewable} to review · {failed} failed";
    }

#if DEBUG
    // NEXUS_UI_DEMO=1: fill the view through the real event handlers, no host, no agents.
    public void LoadDemo()
    {
        _pendingInstruction = "Add JWT login to the shop API";
        var now = DateTimeOffset.Now;
        OnContractPublished("auth-contracts", "interface", "auth/api/AuthApi.java");
        OnContractPublished("jwt-service", "issue", "String issue(UserId id)");
        OnContractPublished("jwt-service", "verify", "Claims verify(String token)");
        OnContractPublished("login-controller", "login", "ResponseEntity<Token> login(LoginRequest req)");
        OnContractPublished("user-repository", "findByEmail", "Optional<User> findByEmail(String email)");
        TaskItem T(string id, string[] files, string[] deps, TaskStatus s, int pct, int retry = 0) =>
            new(id, "claude-cli", s, pct, files, deps, retry, "r0142a9c");
        OnTaskCreated(T("auth-contracts", ["auth/api/AuthApi.java"], [], TaskStatus.Done, 100));
        OnTaskCreated(T("jwt-service", ["auth/JwtService.java", "auth/JwtConfig.java"], ["auth-contracts"], TaskStatus.Running, 64));
        OnTaskCreated(T("login-controller", ["web/LoginController.java"], ["auth-contracts"], TaskStatus.Running, 30));
        OnTaskCreated(T("user-repository", ["data/UserRepository.java"], ["auth-contracts"], TaskStatus.Failed, 12, 1));
        OnTaskCreated(T("login-tests", ["test/auth/LoginIT.java"], ["jwt-service", "login-controller"], TaskStatus.Pending, 0));
        OnRunStarted("r0142a9c", _pendingInstruction, now.AddMinutes(-11));
        OnTaskProgressUpdated("jwt-service", 64, "Implementing verify(String token)");
        OnTaskProgressUpdated("login-controller", 30, "Wiring POST /login");
        OnAgentRegistered(new AgentInfo("claude-cli-agent-1", "claude-cli", AgentSource.Cli, AgentLiveStatus.Alive, now));
        OnAgentRegistered(new AgentInfo("opencode-agent-1", "opencode", AgentSource.Cli, AgentLiveStatus.Idle, now));
        Dispatcher.UIThread.Post(() => IsComposing = false);
    }
#endif
}
