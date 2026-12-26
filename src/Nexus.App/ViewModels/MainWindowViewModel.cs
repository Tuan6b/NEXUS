using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Settings;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private AppHost? _host;

    [ObservableProperty] private string _taskInput = "";
    [ObservableProperty] private bool _isSubmitting;

    public ObservableCollection<TaskCardViewModel> PendingTasks { get; } = new();
    public ObservableCollection<TaskCardViewModel> RunningTasks { get; } = new();
    public ObservableCollection<TaskCardViewModel> DoneTasks { get; } = new();
    public ObservableCollection<TaskCardViewModel> FailedTasks { get; } = new();
    public ObservableCollection<AgentStatusViewModel> Agents { get; } = new();
    // UC-03 step 3 / FR-32: activity log, newest entry first
    public ObservableCollection<string> ActivityLog { get; } = new();

    // ── UC-03 Alt 1a/2a: task detail + filter ──
    [ObservableProperty] private string _taskFilter = "";
    [ObservableProperty] private bool _isDetailOpen;
    [ObservableProperty] private string _detailText = "";

    // ── UC-07/08 review panel state ──
    [ObservableProperty] private bool _isReviewOpen;
    [ObservableProperty] private string _reviewTaskId = "";
    [ObservableProperty] private string _reviewText = "";
    [ObservableProperty] private string _feedbackText = "";
    [ObservableProperty] private bool _hasConflict;
    [ObservableProperty] private string _conflictSummary = "";
    private IReadOnlyList<string> _conflictFiles = [];

    // ── UC-09 settings / UC-10 agents panel state ──
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private string _settingsProjectRoot = "";
    [ObservableProperty] private string _settingsMaxConcurrent = "5";
    [ObservableProperty] private string _settingsMaxRetries = "3";
    [ObservableProperty] private string _settingsWorkerAdapter = "auto";
    [ObservableProperty] private string _settingsWorkerModel = "";
    [ObservableProperty] private string _settingsFallbackModels = "";
    [ObservableProperty] private string _settingsCoordinatorModel = "";
    [ObservableProperty] private string _settingsCoordinatorAdapter = "auto";
    public IReadOnlyList<string> CoordinatorChoices => NexusSettings.KnownCoordinators;
    [ObservableProperty] private string _settingsErrors = "";
    public IReadOnlyList<string> WorkerAdapterChoices => NexusSettings.KnownAdapters;
    public ObservableCollection<AgentEntryViewModel> InstallableAgents { get; } =
        new(AgentCatalog.Entries.Select(e => new AgentEntryViewModel(e)));

    public void SetHost(AppHost host)
    {
        _host = host;
        _host.TaskCreated += OnTaskCreated;
        _host.TaskStatusChanged += OnTaskStatusChanged;
        _host.TaskProgressUpdated += OnTaskProgressUpdated;
        _host.AgentRegistered += OnAgentRegistered;
        _host.TasksRestored += OnTasksRestored;
        _host.ActivityLogged += Log;
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        if (_host is null || string.IsNullOrWhiteSpace(TaskInput)) return;
        IsSubmitting = true;
        var submitted = TaskInput;
        try
        {
            Log($"Submitting: \"{submitted}\"");
            await _host.SubmitTaskAsync(submitted);
            TaskInput = "";
        }
        catch (Exception ex)
        {
            // UC-01 Alt 4a / Exc 3a: circular dependency, unparseable coordinator output, etc.
            // Input is kept so the dev can retry.
            Log($"[Error] {ex.Message}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private bool CanSubmit() => !IsSubmitting && !string.IsNullOrWhiteSpace(TaskInput);

    partial void OnTaskInputChanged(string value) => SubmitCommand.NotifyCanExecuteChanged();
    partial void OnIsSubmittingChanged(bool value) => SubmitCommand.NotifyCanExecuteChanged();

    // ── UC-03 Monitor: detail + filter ─────────────────────────────────────────

    [RelayCommand]
    private async Task ShowDetailsAsync(string taskId)
    {
        if (_host is null) return;
        DetailText = "Loading…";
        IsDetailOpen = true;
        await Guard(async () =>
        {
            var marker = $"'{taskId}'";
            var log = ActivityLog.Where(l => l.Contains(marker, StringComparison.Ordinal)).Reverse().ToList();
            DetailText = await _host.GetTaskDetailsAsync(taskId) +
                         $"\n\nActivity ({log.Count}):\n  " + string.Join("\n  ", log);
        });
    }

    [RelayCommand] private void CloseDetails() => IsDetailOpen = false;

    partial void OnTaskFilterChanged(string value)
    {
        foreach (var card in PendingTasks.Concat(RunningTasks).Concat(DoneTasks).Concat(FailedTasks))
            card.MatchesFilter = card.Matches(value.Trim());
    }

    private void Place(TaskCardViewModel card)
    {
        card.MatchesFilter = card.Matches(TaskFilter.Trim());
        ColumnFor(card.Status).Add(card);
    }

    // ── UC-07 Review & approve ─────────────────────────────────────────────────

    [RelayCommand]
    private async Task ReviewAsync(string taskId)
    {
        if (_host is null) return;
        OpenReview(taskId);
        await Guard(async () => ReviewText = await _host.GetTaskDiffAsync(taskId));
    }

    [RelayCommand]
    private Task ApproveAsync(string? taskId) => MergeAsync(taskId ?? ReviewTaskId, MergeResolution.Guard);

    // UC-08 choices, offered only after the guard reported a conflict.
    [RelayCommand] private Task KeepMineAsync() => MergeAsync(ReviewTaskId, MergeResolution.KeepMine);
    [RelayCommand] private Task TakeAgentAsync() => MergeAsync(ReviewTaskId, MergeResolution.TakeAgent);

    [RelayCommand]
    private async Task ViewBothDiffsAsync()
    {
        if (_host is null) return;
        await Guard(async () => ReviewText = await _host.GetConflictDiffAsync(ReviewTaskId, _conflictFiles));
    }

    private async Task MergeAsync(string taskId, MergeResolution resolution)
    {
        if (_host is null || taskId.Length == 0) return;
        try
        {
            var outcome = await _host.ApproveTaskAsync(taskId, resolution);
            Log($"Task '{taskId}' approved — {outcome.CopiedFiles.Count} file(s) merged into the project repo" +
                (outcome.SkippedConflicts.Count > 0 ? $"; kept your version of {string.Join(", ", outcome.SkippedConflicts)}" : ""));
            if (outcome.DevEditedOtherFiles)
                Log($"[Notice] The project changed outside '{taskId}''s files since the run started — merged anyway (no overlap).");
            if (ReviewTaskId == taskId) CloseReview();
        }
        catch (DevEditConflictException ex)
        {
            // UC-08 step 3: stop, show the contested files and the three choices.
            OpenReview(taskId);
            _conflictFiles = ex.ConflictingFiles;
            HasConflict = true;
            ConflictSummary = $"You edited files this agent is about to merge:\n  {string.Join("\n  ", ex.ConflictingFiles)}";
            ReviewText = "Choose: keep your version, take the agent's version, or view both diffs. Close to postpone — the worktree is kept.";
            Log($"[Conflict] {ex.Message}");
        }
        catch (Exception ex)
        {
            Log($"[Error] {ex.Message}");
        }
    }

    // UC-07 Alt 3a: respawn the agent with feedback.
    [RelayCommand]
    private async Task RequestFixAsync()
    {
        if (_host is null) return;
        if (string.IsNullOrWhiteSpace(FeedbackText))
        {
            Log("[Error] Write feedback for the agent before requesting a fix.");
            return;
        }
        var taskId = ReviewTaskId;
        var feedback = FeedbackText.Trim();
        await Guard(async () =>
        {
            await _host.RequestFixAsync(taskId, feedback);
            Log($"Task '{taskId}' sent back for a fix: \"{feedback}\"");
            CloseReview();
        });
    }

    // UC-07 Alt 3b
    [RelayCommand]
    private async Task RejectAsync(string? taskId)
    {
        if (_host is null) return;
        var id = taskId ?? ReviewTaskId;
        await Guard(async () =>
        {
            await _host.RejectTaskAsync(id);
            Log($"Task '{id}' rejected — worktree discarded");
            if (ReviewTaskId == id) CloseReview();
        });
    }

    [RelayCommand]
    private void CloseReview()
    {
        IsReviewOpen = false;
        HasConflict = false;
        _conflictFiles = [];
        FeedbackText = "";
    }

    private void OpenReview(string taskId)
    {
        ReviewTaskId = taskId;
        ReviewText = "Loading diff…";
        HasConflict = false;
        ConflictSummary = "";
        IsReviewOpen = true;
    }

    // ── UC-09 Configure settings / UC-10 agents ────────────────────────────────

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        if (_host is null) return;
        var s = _host.Settings;
        SettingsProjectRoot = s.ProjectRoot ?? "";
        SettingsMaxConcurrent = s.MaxConcurrent.ToString();
        SettingsMaxRetries = s.MaxRetries.ToString();
        SettingsWorkerAdapter = s.WorkerAdapter;
        SettingsWorkerModel = s.WorkerModel ?? "";
        SettingsFallbackModels = string.Join(", ", s.FallbackModels);
        SettingsCoordinatorModel = s.CoordinatorModel ?? "";
        SettingsCoordinatorAdapter = s.CoordinatorAdapter;
        foreach (var a in InstallableAgents) a.IsEnabled = !s.DisabledAgents.Contains(a.Entry.Id);
        SettingsErrors = "";
        IsSettingsOpen = true;
        await RefreshAgentsAsync();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (_host is null) return;
        if (!int.TryParse(SettingsMaxConcurrent, out var maxConcurrent) || !int.TryParse(SettingsMaxRetries, out var maxRetries))
        {
            SettingsErrors = "Max concurrent and max retries must be whole numbers.";
            return;
        }
        var settings = new NexusSettings
        {
            ProjectRoot = NullIfBlank(SettingsProjectRoot),
            MaxConcurrent = maxConcurrent,
            MaxRetries = maxRetries,
            WorkerAdapter = SettingsWorkerAdapter,
            WorkerModel = NullIfBlank(SettingsWorkerModel),
            FallbackModels = SettingsFallbackModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            CoordinatorModel = NullIfBlank(SettingsCoordinatorModel),
            CoordinatorAdapter = SettingsCoordinatorAdapter,
            DisabledAgents = InstallableAgents.Where(a => !a.IsEnabled).Select(a => a.Entry.Id).ToArray(),
        };
        await Guard(async () =>
        {
            var errors = await _host.SaveSettingsAsync(settings);
            SettingsErrors = string.Join("\n", errors);
            if (errors.Count > 0) return;
            if (settings.CoordinatorModelWarning() is { } warning) Log($"[Warning] {warning}");
            Log("Settings saved — they apply to the next run.");
            IsSettingsOpen = false;
        });
    }

    [RelayCommand] private void CloseSettings() => IsSettingsOpen = false;

    private async Task RefreshAgentsAsync()
    {
        foreach (var a in InstallableAgents)
        {
            a.IsInstalled = await AgentCatalog.IsInstalledAsync(a.Entry);
            a.State = a.IsInstalled ? "installed" : "not installed";
        }
    }

    // FR-40 step 1: show source + size and wait for explicit confirmation.
    [RelayCommand]
    private async Task InstallAgentAsync(AgentEntryViewModel agent)
    {
        agent.IsBusy = true;
        agent.State = "checking package size…";
        var size = await AgentCatalog.GetPackageSizeAsync(agent.Entry, CancellationToken.None);
        agent.ConfirmText = $"Run `{agent.Entry.InstallCommandLine}`\nSource: {agent.Entry.Source}\n" +
                            $"Size: {size ?? "unknown (npm registry unreachable)"}";
        agent.State = "not installed";
        agent.IsBusy = false;
        agent.IsConfirming = true;
    }

    [RelayCommand]
    private async Task ConfirmInstallAsync(AgentEntryViewModel agent)
    {
        if (_host is null) return;
        agent.IsConfirming = false;
        agent.IsBusy = true;
        agent.State = "installing…";
        await _host.InstallAgentAsync(agent.Entry);
        agent.IsBusy = false;
        await RefreshAgentsAsync();
    }

    [RelayCommand] private void CancelInstall(AgentEntryViewModel agent) => agent.IsConfirming = false;

    private static string? NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // Relay commands are async void at the top — an escaped exception would crash the app.
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Log($"[Error] {ex.Message}"); }
    }

    // ── Event plumbing ─────────────────────────────────────────────────────────

    private void Log(string message)
    {
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Dispatcher.UIThread.Post(() => ActivityLog.Insert(0, entry));
    }

    private void OnTaskCreated(TaskItem item) =>
        Dispatcher.UIThread.Post(() =>
        {
            // Module names can repeat across runs — replace the old card rather than duplicate it.
            if (FindCard(item.Id) is { } old) RemoveFromAll(old);
            Place(TaskCardViewModel.FromDomain(item));
            Log($"Task '{item.Id}' created → PENDING (owns: {string.Join(", ", item.OwnsFiles)})");
        });

    private void OnTaskStatusChanged(string taskId, TaskStatus newStatus)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var card = FindCard(taskId);
            if (card is null) return;

            RemoveFromAll(card);
            card.Status = newStatus;
            Place(card);

            Log($"Task '{taskId}' → {newStatus}");
        });
    }

    private ObservableCollection<TaskCardViewModel> ColumnFor(TaskStatus status) => status switch
    {
        TaskStatus.Pending or TaskStatus.Orphaned => PendingTasks,
        TaskStatus.Running => RunningTasks,
        TaskStatus.Done or TaskStatus.Merged => DoneTasks,
        _ => FailedTasks, // Failed, Escalated, Rejected
    };

    private void OnTaskProgressUpdated(string taskId, int percent, string note)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var card = FindCard(taskId);
            if (card is null) return;
            card.ProgressPercent = percent;
            card.StatusNote = note;
        });
    }

    private void OnAgentRegistered(AgentInfo info) =>
        Dispatcher.UIThread.Post(() =>
        {
            var existing = Agents.FirstOrDefault(a => a.AgentId == info.Id);
            if (existing is null)
            {
                Agents.Add(AgentStatusViewModel.FromDomain(info));
                Log($"Agent '{info.Id}' registered (type: {info.AdapterType})");
                return;
            }
            if (existing.LiveStatus != info.Live)
                Log($"Agent '{info.Id}' → {info.Live}");
            existing.LiveStatus = info.Live;
            existing.LastSeen = info.LastSeen.ToLocalTime().ToString("HH:mm:ss");
        });

    private void OnTasksRestored(IEnumerable<TaskItem> tasks)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var list = tasks.ToList();
            foreach (var t in list)
                Place(TaskCardViewModel.FromDomain(t));
            if (list.Count > 0)
                Log($"Restored {list.Count} open task(s) from previous session");
        });
    }

    private TaskCardViewModel? FindCard(string taskId)
    {
        return PendingTasks.FirstOrDefault(c => c.TaskId == taskId)
            ?? RunningTasks.FirstOrDefault(c => c.TaskId == taskId)
            ?? DoneTasks.FirstOrDefault(c => c.TaskId == taskId)
            ?? FailedTasks.FirstOrDefault(c => c.TaskId == taskId);
    }

    private void RemoveFromAll(TaskCardViewModel card)
    {
        PendingTasks.Remove(card);
        RunningTasks.Remove(card);
        DoneTasks.Remove(card);
        FailedTasks.Remove(card);
    }
}
