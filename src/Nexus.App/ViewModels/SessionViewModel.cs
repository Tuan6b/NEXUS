using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.App.Controls;
using Nexus.Core.Chat;
using Nexus.Core.Domain;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public sealed class ProjectViewModel(Project model)
{
    public Project Model { get; } = model;
    public string Name => Model.Name;
    public string Path => Model.Path;
    public ObservableCollection<SessionViewModel> Sessions { get; } = [];
    public override string ToString() => Name;
}

public partial class SessionViewModel(Session model) : ObservableObject
{
    public Session Model { get; private set; } = model;
    public string Id => Model.Id;
    public ObservableCollection<MessageViewModel> Messages { get; } = [];

    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAsk), nameof(AskTitle), nameof(AskWhy), nameof(IsGuardAsk))] private PermissionRequest? _ask;
    [ObservableProperty] private bool _isTurnRunning; // chat turn, or a task being planned
    [ObservableProperty] private bool _isTerminalOpen;
    [ObservableProperty] private bool _isSideOpen;

    public string Draft { get; set; } = ""; // what the user was typing here before switching away
    public bool IsTaskMode { get; set; } = true;
    public Queue<PermissionRequest> Waiting { get; } = new(); // agents can ask for several things at once

    public string Title => Model.Title;
    public string Where => Model.Branch is { } b ? $"{ProjectName}, worktree on {b}" : $"{ProjectName}, project folder";
    public string ProjectName => Path.GetFileName(Model.ProjectPath);

    public IEnumerable<TaskViewModel> Tasks => Messages.SelectMany(m => m.Tasks);
    public bool HasAsk => Ask is not null;
    public string AskTitle => Ask is { } a ? $"{AppHost.AgentName(Model.Agent)} wants to use {a.Tool}" : "";
    public bool IsGuardAsk => Ask is { Why.Length: > 0 };
    public string AskWhy => Ask is { Why.Length: > 0 } a ? $"The guard stopped it: it {a.Why}." : "";
    public bool IsBusy => IsTurnRunning || Tasks.Any(t => t.IsActive);
    public bool NeedsYou => HasAsk || Tasks.Any(t => t.CanReview);
    private bool WasStopped => Messages.LastOrDefault() is { IsNote: true, Text: AppHost.Stopped };
    // Stopping it yourself is not an error.
    private bool Failed => !IsBusy && !WasStopped && (Messages.LastOrDefault()?.IsError == true || Tasks.Any(t => t.IsFail));
    private bool Merged => Tasks.Any() && Tasks.All(t => !t.IsActive && !t.CanReview && !t.IsFail);

    public string Shape => NeedsYou ? "diamond" : IsBusy ? "run" : Failed ? "burst" : Merged ? "clover4" : "circle";
    public bool IsWait => NeedsYou;
    public bool IsFail => !NeedsYou && Failed;
    public bool IsIdle => !NeedsYou && !IsBusy && !Failed && !Merged;
    public bool IsMerged => !NeedsYou && !IsBusy && !Failed && Merged;

    public string Status
    {
        get
        {
            if (HasAsk) return "Needs approval";
            var review = Tasks.Count(t => t.CanReview);
            if (review > 0) return review == 1 ? "1 task to review" : $"{review} tasks to review";
            return IsBusy ? "Working" : WasStopped ? "Stopped" : Failed ? "Stopped with an error" : Merged ? "Merged" : Ago(Model.UpdatedAt);
        }
    }

    public string Meta => $"{Status}, {Model.Branch ?? "project folder"}";

    // 0 when the model's context window is unknown.
    public int ContextPercent
    {
        get
        {
            var max = ContextWindow(Model);
            return max <= 0 ? 0 : Math.Clamp((int)Math.Round(100.0 * Model.ContextTokens / max), 0, 100);
        }
    }

    public string ContextLabel => Model.ContextTokens == 0 ? ""
        : ContextWindow(Model) > 0 ? $"{ContextPercent}%" : $"{Model.ContextTokens / 1000.0:0.#}k";

    private static int ContextWindow(Session s)
    {
        if (AgentRef.ProviderOf(s.Agent) is { } p) return ProviderCatalog.ContextOf(p, s.Model);
        // Claude Code takes aliases (opus, sonnet) that the catalogue does not list.
        return s.Agent == "claude" ? ProviderCatalog.ContextOf("anthropic", s.Model) is var c and > 0 ? c : 200_000
            : ProviderCatalog.ContextOf(null, s.Model?.Split('/').Last());
    }

    public void Update(Session s)
    {
        Model = s;
        Refresh();
    }

    // Everything here is derived, so one blanket notification keeps the rail and header right.
    public void Refresh() => OnPropertyChanged(string.Empty);

    public void Put(ChatMessage m)
    {
        if (Messages.LastOrDefault(x => x.Id == m.Id) is { } known)
        {
            if (known.Model.Role == m.Role) known.Update(m);
            else Messages[Messages.IndexOf(known)] = New(m, known.IsLast); // a run that turned out to need nobody is an answer
            return;
        }
        if (Messages.LastOrDefault() is { } last) last.IsLast = false;
        Messages.Add(New(m, true));
    }

    private MessageViewModel New(ChatMessage m, bool last) =>
        new(m) { Shape = Shapes.ForAgent(AppHost.AgentOf(m.Author.Split('\t')[0]) ?? Model.Agent), IsLast = last };

    public static string Ago(DateTimeOffset at)
    {
        var t = DateTimeOffset.UtcNow - at;
        return t.TotalMinutes < 1 ? "Just now" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago"
            : t.TotalDays < 1 ? $"{(int)t.TotalHours} h ago" : t.TotalDays < 7 ? $"{(int)t.TotalDays} d ago" : at.LocalDateTime.ToString("d MMM");
    }
}

// A shell or command in the session's folder. The view owns the real terminal behind it.
public partial class TerminalTab(string sessionId, string name, string workDir, string process, string[] args) : ObservableObject
{
    public string SessionId { get; } = sessionId;
    public string Name { get; } = name;
    public string WorkDir { get; } = workDir;
    public string Process { get; } = process;
    public string[] Args { get; } = args;
    [ObservableProperty] private bool _isCurrent;
}
