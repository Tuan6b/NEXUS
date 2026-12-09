using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.Core.Domain;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public partial class TaskCardViewModel : ObservableObject
{
    [ObservableProperty] private string _taskId = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReview), nameof(StatusLabel))]
    private TaskStatus _status = TaskStatus.Pending;
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private string _statusNote = "";

    // UC-07: only an unreviewed Done task offers Review/Approve/Reject — once Merged or
    // Rejected the buttons disappear, so a second click can't make a second commit.
    public bool CanReview => Status == TaskStatus.Done;
    public string StatusLabel => Status.ToString();

    public static TaskCardViewModel FromDomain(TaskItem item) =>
        new()
        {
            TaskId = item.Id,
            Status = item.Status,
            ProgressPercent = item.ProgressPercent,
            StatusNote = item.RetryCount > 0 ? $"retry {item.RetryCount}" : ""
        };
}
