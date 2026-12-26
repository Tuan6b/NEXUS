using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Nexus.App.ViewModels;

namespace Nexus.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        PaletteBackdrop.PointerPressed += (_, _) => Vm?.ClosePaletteCommand.Execute(null);
        PaletteBox.AddHandler(KeyDownEvent, OnPaletteKey, RoutingStrategies.Tunnel);
        PaletteList.Tapped += (_, _) => Vm?.RunPaletteCommand.Execute(null);
        SizeChanged += (_, _) => FitPanes();
        Closed += (_, _) => Work.EndTerminals();
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Vm is not { } vm) return;
        vm.PickFolder = async () =>
            (await StorageProvider.OpenFolderPickerAsync(new() { Title = "Open a project folder" })).FirstOrDefault()?.TryGetLocalPath();
        vm.PickFiles = async () =>
            (await StorageProvider.OpenFilePickerAsync(new() { Title = "Attach files", AllowMultiple = true })).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        vm.CopyText = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        vm.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(vm.IsSideVisible)) FitPanes();
            if (a.PropertyName == nameof(vm.IsPaletteOpen) && vm.IsPaletteOpen) Dispatcher.UIThread.Post(() => PaletteBox.Focus(), DispatcherPriority.Loaded);
        };
    }

    // Narrow window: the side pane shrinks, then takes the rail's place while it is open.
    private void FitPanes()
    {
        SidePane.Width = Bounds.Width < 1240 ? 350 : 440;
        Rail.IsVisible = Bounds.Width >= 1100 || Vm?.IsSideVisible != true;
    }

    private void OnPaletteKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: Vm?.MovePalette(1); break;
            case Key.Up: Vm?.MovePalette(-1); break;
            case Key.Enter: Vm?.RunPaletteCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
        if (Vm?.PaletteSelection is { } s) PaletteList.ScrollIntoView(s);
    }
}
