using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Workspace;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public partial class FileViewModel(ChangedFile f) : ObservableObject
{
    public string Path { get; } = f.Path;
    public string Added { get; } = $"+{f.Added}";
    public string Deleted { get; } = $"−{f.Deleted}";
    [ObservableProperty] private bool _isCurrent;
}

public sealed record DiffRow(string Number, string Sign, string Text, bool IsAdd, bool IsDelete);
public sealed record Fact(string Name, string Value);

// The pane on the right: one subtask's changes, plan and log, or the whole session's changes.
public partial class SideViewModel(MainWindowViewModel main) : ObservableObject
{
    [ObservableProperty] private string _tab = "Changes";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTask), nameof(NoTask), nameof(CanReview), nameof(ShowsReview), nameof(PaneName), nameof(Report), nameof(HasReport), nameof(CanSendFindings), nameof(CanRerun))] private TaskViewModel? _task;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasFiles), nameof(ReportHeight))] private IReadOnlyList<FileViewModel> _files = [];
    [ObservableProperty] private IReadOnlyList<DiffRow> _lines = [];
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _isFixing;
    [ObservableProperty] private string _fixText = "";
    [ObservableProperty] private bool _hasConflict;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsReview))] private bool _hasConcern; // a check has not passed
    [ObservableProperty] private string _concernText = "";
    private bool _despiteChecks;
    [ObservableProperty] private string _conflictText = "";
    [ObservableProperty] private IReadOnlyList<Fact> _facts = [];
    [ObservableProperty] private string _contract = "";
    [ObservableProperty] private string _instruction = "";
    private IReadOnlyList<string> _conflictFiles = [];
    private int _load; // a slower, older load must not overwrite a newer one

    public bool HasTask => Task is not null;
    public bool NoTask => Task is null;
    public bool HasFiles => Files.Count > 0;
    public bool CanReview => Task?.CanReview == true;
    public bool ShowsReview => CanReview && !HasConcern;
    public string PaneName => Task?.Name ?? "Whole session";
    public string Report => Task is { IsActive: false } t ? t.Item.Report : "";
    public bool HasReport => Report.Length > 0;
    public double ReportHeight => HasFiles ? 260 : double.PositiveInfinity;
    public bool CanSendFindings => Task?.Status == TaskStatus.Flagged;
    public bool CanRerun => Task is { Role.Checks: true, Status: TaskStatus.Flagged or TaskStatus.Failed or TaskStatus.Escalated };

    [RelayCommand] private void PickTab(string tab) => Tab = tab;
    [RelayCommand] private void ShowSession() => Show(null);

    public void Show(TaskViewModel? task)
    {
        if (Task is not null) Task.IsCurrent = false;
        Task = task;
        if (task is not null) task.IsCurrent = true;
        IsFixing = false;
        FixText = "";
        ClearConflict();
        _ = RefreshAsync();
    }

    private void ClearConflict() { HasConcern = _despiteChecks = false; HasConflict = false; _conflictFiles = []; ConflictText = ""; }

    public async Task RefreshAsync()
    {
        foreach (var p in new[] { nameof(CanReview), nameof(ShowsReview), nameof(Report), nameof(HasReport), nameof(CanSendFindings), nameof(CanRerun) }) OnPropertyChanged(p);
        if (main.Host is not { } host || main.Current is not { IsSideOpen: true } session) return;
        var load = ++_load;
        var task = Task;
        try
        {
            IReadOnlyList<ChangedFile> files = [];
            if (task is null) files = await SessionGit.HasCommitsAsync(session.Model.WorkDir) ? await SessionGit.ChangesAsync(session.Model.WorkDir, session.Model.BaseRef) : [];
            else
            {
                var gone = task.Status is TaskStatus.Merged or TaskStatus.Rejected;
                if (!gone && !task.Role.Reports) files = await host.GetTaskFilesAsync(task.Id);
                var d = await host.GetTaskDetailsAsync(task.Id);
                if (load != _load) return;
                Instruction = d.Instruction;
                Contract = d.Contract.Length > 0 ? d.Contract : "No contract files.";
                Facts =
                [
                    new("Role", task.Role.Name), new("Agent", task.AgentName), new("Model", task.Item.Model ?? "default"), new("Status", task.State), new("Attempt", $"{task.Item.RetryCount + 1}"),
                    new("Owns", task.Role.Reports ? "nothing, it only reports" : string.Join("\n", task.Item.OwnsFiles)), new("Waits for", task.Item.DependsOn.Length == 0 ? "nothing" : string.Join(", ", task.Item.DependsOn)),
                    new("Last signal", task.LastSignal.Length > 0 ? task.LastSignal : "none yet"), new("Worktree", gone ? "removed" : d.Worktree),
                ];
            }
            if (load != _load) return;
            var keep = Files.FirstOrDefault(f => f.IsCurrent)?.Path;
            Files = files.Select(f => new FileViewModel(f)).ToList();
            Note = task?.Status switch
            {
                null when Files.Count == 0 => session.Model.BaseRef is null ? "No uncommitted changes." : "No changes yet.",
                null => session.Model.Branch is { } b ? $"Everything on {b} so far." : "Uncommitted changes in the project folder.",
                TaskStatus.Passed when !task.Role.Checks => "The coordinator and the agents got these notes.",
                TaskStatus.Passed => "It found nothing that must be fixed." + NotAdvice(task),
                TaskStatus.Flagged => "Send this to the agents and the checks run again, or approve the subtasks as they are." + NotAdvice(task),
                TaskStatus.Done when !task.IsBuilder => "Its tests pass on everything together. Approve the subtasks first, then the tests.",
                TaskStatus.Pending when task.Role.Checks => "Starts when all subtasks are finished.",
                TaskStatus.Done when Files.Count == 0 => "The agent changed no files. Approving merges only its contract and test.",
                TaskStatus.Done => "Passed its checks. Approving merges it into this session.",
                TaskStatus.Merged => "Already merged. It is part of the session's changes.",
                TaskStatus.Rejected => "Rejected. Its worktree was discarded.",
                TaskStatus.Failed or TaskStatus.Escalated => "This attempt failed. The log says why.",
                _ => Files.Count == 0 ? "No changes yet." : "Still working. This is what it has so far.",
            };
            if (Files.Count == 0) Lines = [];
            else await PickFileAsync(Files.FirstOrDefault(f => f.Path == keep) ?? Files[0]);
        }
        catch (Exception ex) when (load == _load)
        {
            (Files, Lines, Note) = ([], [], ex.Message);
        }
        catch (Exception) { /* an older load; its replacement reports */ }
    }

    private static string NotAdvice(TaskViewModel t) => t.Role.Id == Roles.Lawyer ? " This is not legal advice." : "";

    [RelayCommand]
    private async Task PickFileAsync(FileViewModel file)
    {
        if (main.Host is not { } host || main.Current is not { } session) return;
        foreach (var f in Files) f.IsCurrent = f == file;
        await main.GuardAsync(async () =>
        {
            var lines = Task is { } t ? await host.GetTaskFileDiffAsync(t.Id, file.Path)
                : await SessionGit.DiffAsync(session.Model.WorkDir, session.Model.BaseRef, file.Path);
            if (file.IsCurrent && Files.Contains(file))
                Lines = lines.Select(l => new DiffRow(l.Number?.ToString() ?? "", l.Kind == '@' ? "" : l.Kind.ToString(), l.Text.Replace("\t", "    "), l.Kind == '+', l.Kind == '-')).ToList();
        });
    }

    // ── Review: approve, ask for a fix, reject ─────────────────────────────────

    [RelayCommand] private Task ApproveAsync() => MergeAsync(MergeResolution.Guard);
    [RelayCommand] private Task ApproveAnywayAsync() { _despiteChecks = true; HasConcern = false; return MergeAsync(MergeResolution.Guard); }
    [RelayCommand] private void KeepOpen() => HasConcern = false;
    [RelayCommand] private Task KeepMineAsync() => MergeAsync(MergeResolution.KeepMine);
    [RelayCommand] private Task TakeAgentAsync() => MergeAsync(MergeResolution.TakeAgent);

    private async Task MergeAsync(MergeResolution how)
    {
        if (Task is not { } task) return;
        try
        {
            var done = await main.Host!.ApproveTaskAsync(task.Id, how, _despiteChecks);
            ClearConflict();
            main.Say($"Merged {done.CopiedFiles.Count} {(done.CopiedFiles.Count == 1 ? "file" : "files")} from {task.Id}."
                + (done.SkippedConflicts.Count > 0 ? $" Kept your version of {string.Join(", ", done.SkippedConflicts)}." : ""));
        }
        catch (ChecksOpenException ex) { (ConcernText, HasConcern) = (ex.Message, true); }
        catch (DevEditConflictException ex)
        {
            _conflictFiles = ex.ConflictingFiles;
            ConflictText = $"These files changed in the session after this subtask started:\n{string.Join("\n", ex.ConflictingFiles)}";
            HasConflict = true;
        }
        catch (Exception ex) { main.Say(ex.Message); }
    }

    [RelayCommand]
    private Task CompareAsync() => main.GuardAsync(async () =>
    {
        if (Task is not { } task) return;
        var text = await main.Host!.GetConflictDiffAsync(task.Id, _conflictFiles);
        Lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => new DiffRow("", "", l, l.StartsWith('+'), l.StartsWith('-'))).ToList();
    });

    [RelayCommand]
    private async Task RequestFixAsync()
    {
        if (!IsFixing) { IsFixing = true; return; }
        if (Task is not { } task || FixText.Trim().Length == 0) return;
        await main.GuardAsync(async () =>
        {
            await main.Host!.RequestFixAsync(task.Id, FixText.Trim());
            IsFixing = false;
            FixText = "";
        });
    }

    [RelayCommand]
    private Task SendFindingsAsync() => main.GuardAsync(async () =>
        main.Say($"Sent to {string.Join(", ", await main.Host!.SendFindingsAsync(Task!.Id))}. The checks run again afterwards."));

    [RelayCommand] private Task RerunAsync() => main.GuardAsync(() => main.Host!.RerunCheckAsync(Task!.Id));

    [ObservableProperty] private bool _isConfirmingReject;

    // Rejecting deletes the agent's work, so it takes a second click.
    [RelayCommand]
    private Task RejectAsync()
    {
        if (!IsConfirmingReject) { IsConfirmingReject = true; return System.Threading.Tasks.Task.CompletedTask; }
        IsConfirmingReject = false;
        return main.GuardAsync(() => main.Host!.RejectTaskAsync(Task!.Id));
    }

    partial void OnTaskChanged(TaskViewModel? value) => IsConfirmingReject = false;
}
