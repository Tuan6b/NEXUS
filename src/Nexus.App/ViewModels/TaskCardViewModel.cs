using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.Core.Domain;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public sealed record ContractRow(string Method, string Signature);

public partial class TaskCardViewModel : ObservableObject
{
    [ObservableProperty] private string _taskId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateLabel), nameof(IsRunning), nameof(IsWaiting),
        nameof(IsFailed), nameof(IsReviewable))]
    private TaskStatus _status = TaskStatus.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private int _progressPercent;

    [ObservableProperty] private string _statusNote = "";

    // UC-07: set once Approve has merged the worktree; the task's status stays Done.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateLabel), nameof(IsReviewable))]
    private bool _merged;

    public string AgentId { get; init; } = "";
    public string RunId { get; init; } = "";
    public string[] OwnsFiles { get; init; } = [];
    public string[] DependsOn { get; init; } = [];
    public int RetryCount { get; init; }
    public ObservableCollection<ContractRow> Contracts { get; } = new();

    public string FilesText => string.Join(", ", OwnsFiles);
    public string DepsText => DependsOn.Length == 0 ? "no dependencies" : "after " + string.Join(", ", DependsOn);
    public string RetryText => $"{AgentId} · retries {RetryCount}";
    public string ProgressText => $"{ProgressPercent}%";

    public bool IsRunning => Status == TaskStatus.Running;
    public bool IsWaiting => Status == TaskStatus.Pending;
    public bool IsFailed => Status is TaskStatus.Failed or TaskStatus.Escalated or TaskStatus.Orphaned;
    public bool IsReviewable => Status == TaskStatus.Done && !Merged;

    public string StateLabel => Merged ? "MERGED" : Status switch
    {
        TaskStatus.Pending => "WAITING",
        TaskStatus.Running => "RUNNING",
        TaskStatus.Done => "REVIEW",
        TaskStatus.Failed => "FAILED",
        TaskStatus.Escalated => "ESCALATED",
        TaskStatus.Orphaned => "ORPHANED",
        _ => Status.ToString().ToUpperInvariant()
    };

    public static TaskCardViewModel FromDomain(TaskItem item) =>
        new()
        {
            TaskId = item.Id,
            Status = item.Status,
            ProgressPercent = item.ProgressPercent,
            AgentId = item.AgentId,
            RunId = item.RunId,
            OwnsFiles = item.OwnsFiles,
            DependsOn = item.DependsOn,
            RetryCount = item.RetryCount
        };
}
