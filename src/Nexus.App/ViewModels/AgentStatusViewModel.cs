using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.Core.Domain;

namespace Nexus.App.ViewModels;

public partial class AgentStatusViewModel : ObservableObject
{
    [ObservableProperty] private string _agentId = "";
    [ObservableProperty] private AgentLiveStatus _liveStatus = AgentLiveStatus.Disconnected;
    [ObservableProperty] private string _lastSeen = "";

    partial void OnLiveStatusChanged(AgentLiveStatus value) =>
        OnPropertyChanged(nameof(DotColor));

    // Modernist: states differ by lightness, not hue — ink / neutral-500 / accent (see App.axaml tokens).
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#201E1D"));
    private static readonly IBrush Neutral = new SolidColorBrush(Color.Parse("#9B9797"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#EC3013"));

    public IBrush DotColor => LiveStatus switch
    {
        AgentLiveStatus.Alive => Ink,
        AgentLiveStatus.Idle => Neutral,
        AgentLiveStatus.Disconnected => Accent,
        _ => Neutral
    };

    public static AgentStatusViewModel FromDomain(AgentInfo info) =>
        new()
        {
            AgentId = info.Id,
            LiveStatus = info.Live,
            LastSeen = info.LastSeen.ToString("HH:mm:ss")
        };
}
