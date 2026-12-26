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

    // Modernist, on the ink sidebar: states differ by lightness, not hue — ground / neutral-600 / accent.
    private static readonly IBrush Light = new SolidColorBrush(Color.Parse("#F3F2F2"));
    private static readonly IBrush Neutral = new SolidColorBrush(Color.Parse("#7D7979"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#EC3013"));

    public IBrush DotColor => LiveStatus switch
    {
        AgentLiveStatus.Alive => Light,
        AgentLiveStatus.Idle => Neutral,
        AgentLiveStatus.Disconnected => Accent,
        _ => Neutral
    };

    public static AgentStatusViewModel FromDomain(AgentInfo info) =>
        new()
        {
            AgentId = info.Id,
            LiveStatus = info.Live,
            LastSeen = info.LastSeen.ToLocalTime().ToString("HH:mm:ss")
        };
}
