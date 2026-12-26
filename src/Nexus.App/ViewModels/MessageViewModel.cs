using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.App.Controls;
using Nexus.Core.Domain;
using Nexus.Core.Workspace;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

// One entry of a transcript. The role decides which of the templates in WorkView shows it.
public partial class MessageViewModel(ChatMessage model) : ObservableObject
{
    public ChatMessage Model { get; private set; } = model;
    public string Id => Model.Id;
    public string Text => Model.Text;
    public bool IsUser => Model.Role == "user";
    public bool IsBot => Model.Role == "assistant";
    public bool IsTools => Model.Role == "tool";
    public bool IsNote => Model.Role == "note";
    public bool IsError => Model.Role == "error";
    public string Fix => IsError && !IsFixed && Who == ChatMessage.NeedsGit ? Via : "";
    public bool CanRetry => Fix.Length == 0 && !IsFixed;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Fix), nameof(CanRetry))] private bool _isFixed;
    public bool IsRun => Model.Role == "run";

    // Author of a reply is "<agent name>\t<model>".
    public string Who => Model.Author.Split('\t')[0];
    public string Via => Model.Author.Split('\t') is [_, { Length: > 0 } m, ..] ? m : "";
    public string Shape { get; init; } = "circle";

    [ObservableProperty] private bool _isLast;
    [ObservableProperty] private bool _isOpen; // tool list expanded

    public string ToolSummary => string.Join(", ", Text.Split('\n').Select(l => l.Split('\t')[0])
        .GroupBy(t => t.ToLowerInvariant()).Select(g => g.Count() == 1 ? g.First() : $"{g.First()} ×{g.Count()}"));
    public string ToolLines => Text.Replace("\t", "  ");

    public ObservableCollection<TaskViewModel> Tasks { get; } = [];
    [ObservableProperty] private string _runState = "";

    public void Update(ChatMessage m)
    {
        Model = m;
        OnPropertyChanged(nameof(Text));
        if (IsTools) { OnPropertyChanged(nameof(ToolSummary)); OnPropertyChanged(nameof(ToolLines)); }
    }
}

public partial class TaskViewModel(TaskItem item) : ObservableObject
{
    public TaskItem Item { get; private set; } = item;
    public string Id => Item.Id;
    public TaskStatus Status => Item.Status;
    public int Percent => Item.ProgressPercent;
    public string AgentName => AppHost.AgentName(Item.AgentId);
    public string AgentShape => Shapes.ForAgent(Item.AgentId);
    public Role Role { get; } = Roles.Get(item.Role);
    public bool IsBuilder => Role.Id == Roles.Builder;
    public string Name => IsBuilder ? Id : Role.Name;
    private string Who => Item.Model is { Length: > 0 } m ? $"{AgentName}, {m}" : AgentName;
    public string Route => Role.Checks ? $"{Who}, after all subtasks" : Item.DependsOn.Length == 0 ? Who : $"{Who}, after {string.Join(", ", Item.DependsOn)}";

    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _lastSignal = "";
    private readonly StringBuilder _log = new();
    public string Log => _log.Length == 0 ? "Nothing yet. Progress reports from this session of NEXUS show up here." : _log.ToString();

    public bool IsRunning => Status == TaskStatus.Running;
    public bool IsActive => Status is TaskStatus.Pending or TaskStatus.Running or TaskStatus.Orphaned;
    public bool CanReview => Status == TaskStatus.Done;

    public string State => Status switch
    {
        TaskStatus.Pending => Item.RetryCount > 0 ? $"Retry {Item.RetryCount}" : "Waiting",
        TaskStatus.Running => $"Working {Percent}%",
        TaskStatus.Orphaned => "Lost contact",
        TaskStatus.Escalated => "Gave up",
        TaskStatus.Done => "Review",
        TaskStatus.Passed when !Role.Checks => "Done",
        TaskStatus.Flagged => "Problems",
        _ => Status.ToString(),
    };

    public string Shape => Status switch
    {
        TaskStatus.Running => "run", TaskStatus.Done => "diamond", TaskStatus.Merged or TaskStatus.Passed => "clover4", TaskStatus.Flagged => "triangle",
        TaskStatus.Failed or TaskStatus.Escalated or TaskStatus.Rejected or TaskStatus.Orphaned => "burst", _ => "circle",
    };

    public bool IsWait => Status is TaskStatus.Done or TaskStatus.Flagged;
    public bool IsFail => Status is TaskStatus.Failed or TaskStatus.Escalated or TaskStatus.Orphaned;
    public bool IsIdle => Status is TaskStatus.Pending or TaskStatus.Rejected;
    public bool IsMerged => Status is TaskStatus.Merged or TaskStatus.Passed;

    public void Update(TaskItem item)
    {
        Item = item;
        OnPropertyChanged(string.Empty);
    }

    public void AddLog(string line)
    {
        _log.AppendLine($"{DateTime.Now:HH:mm:ss}  {line}");
        OnPropertyChanged(nameof(Log));
    }
}
