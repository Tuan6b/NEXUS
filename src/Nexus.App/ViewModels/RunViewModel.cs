using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Nexus.App.ViewModels;

public partial class RunViewModel : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _startedAt = "";
    [ObservableProperty] private string _state = "planned";

    public string RunId { get; init; } = "";
    public string ShortId => RunId.Length > 6 ? RunId[..6] : RunId;
    public ObservableCollection<TaskCardViewModel> Tasks { get; } = new();
}

// One cell of the run's step strip: Plan → Build → Review → Merged.
public partial class StageViewModel : ObservableObject
{
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDone;

    public string Index { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsLast { get; init; }
}
