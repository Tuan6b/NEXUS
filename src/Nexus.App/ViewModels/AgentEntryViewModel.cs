using CommunityToolkit.Mvvm.ComponentModel;
using Nexus.Core.Adapters;

namespace Nexus.App.ViewModels;

// UC-10: one row in the Agents section — detection state + confirm-before-install.
public partial class AgentEntryViewModel(AgentCatalogEntry entry) : ObservableObject
{
    public AgentCatalogEntry Entry { get; } = entry;
    public string DisplayName => Entry.DisplayName;
    public string Shape => Controls.Shapes.ForAgent(Entry.Id);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanInstall))] private string _state = Checking;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanInstall))] private bool _isInstalled;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanInstall))] private bool _isBusy;
    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private bool _isEnabled = true; // FR-42
    [ObservableProperty] private string _confirmText = "";

    private const string Checking = "Checking";
    public bool CanInstall => !IsInstalled && !IsBusy && State != Checking;
}
