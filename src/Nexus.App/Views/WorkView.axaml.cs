using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Iciclecreek.Terminal;
using Nexus.App.Controls;
using Nexus.App.ViewModels;

namespace Nexus.App.Views;

public partial class WorkView : UserControl
{
    private MainWindowViewModel? _vm;
    private readonly Dictionary<TerminalTab, TerminalControl> _terminals = [];

    public WorkView()
    {
        InitializeComponent();
        Stage.SizeChanged += (_, _) => PlaceDock(animate: false);
        Slab.SizeChanged += (_, _) => PlaceMenu();
        Ask.AddHandler(KeyDownEvent, OnAskKey, RoutingStrategies.Tunnel);
        TitleBox.LostFocus += (_, _) => SaveTitle();
        TitleBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Ask.Focus(); };
        MenuBackdrop.PointerPressed += (_, _) => _vm?.EscapeCommand.Execute(null);
        Transcript.ScrollChanged += (_, _) => Slab.InvalidateVisual(); // new content behind the glass
        DragDrop.SetAllowDrop(Slab, true);
        Slab.AddHandler(DragDrop.DropEvent, (_, e) =>
            _vm?.Composer.AddFiles((e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>()));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainWindowViewModel vm || vm == _vm) return;
        _vm = vm;
        vm.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(vm.Screen)) { PlaceDock(animate: true); Dispatcher.UIThread.Post(() => Ask.Focus(), DispatcherPriority.Loaded); }
            if (a.PropertyName is nameof(vm.IsActionMenuOpen)) ShowBackdrop();
        };
        vm.Composer.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(vm.Composer.IsAgentMenuOpen)) { PlaceMenu(); ShowBackdrop(); } };
        vm.SessionShown += () => { ShowTerminals(); ScrollToEnd(); };
        vm.TranscriptChanged += s =>
        {
            // Follow the conversation only if the reader is at its end.
            if (s == vm.Current && Transcript.Offset.Y + Transcript.Viewport.Height >= Transcript.Extent.Height - 80) ScrollToEnd();
        };
        vm.Terminals.CollectionChanged += (_, _) => ShowTerminals();
        PlaceDock(animate: false);
    }

    private void ScrollToEnd() => Dispatcher.UIThread.Post(Transcript.ScrollToEnd, DispatcherPriority.Background);
    private void ShowBackdrop() => MenuBackdrop.IsVisible = _vm is { } vm && (vm.IsActionMenuOpen || vm.Composer.IsAgentMenuOpen);

    // ── The message box: beside the headline at home, at the bottom of a session ──

    private static readonly Transitions Travel =
    [
        new ThicknessTransition { Property = MarginProperty, Duration = TimeSpan.FromSeconds(.8), Easing = new NexusSpring() },
    ];

    private void PlaceDock(bool animate)
    {
        if (_vm is not { IsWork: true } || Stage.Bounds.Width <= 0) return;
        var (w, h) = (Stage.Bounds.Width, Stage.Bounds.Height);
        var width = Math.Min(760, w - 48);
        var home = _vm.IsHome;
        var left = home ? Math.Max(24, w * .07) : (w - width) / 2;
        Headline.IsVisible = home;
        Headline.FontSize = Math.Clamp(w * .046, 32, 54);
        Headline.LineHeight = Headline.FontSize * 1.2;
        Dock.Width = width;
        Dock.Transitions = animate && !Motion.Reduced ? Travel : null;
        Dock.Margin = new Thickness(left, 0, 0, home ? Math.Max(20, h - 452) : 20);
        Slab.Blur = home ? 2.5 : 16;         // clear glass over the contour lines, frosted over text
        Slab.TintOpacity = home ? .62 : 1;
        Slab.Lens = home;
        NeedsPane.Margin = new Thickness(left, 480, 0, 0);
        PlaceMenu();
    }

    private void PlaceMenu()
    {
        if (_vm is null || Slab.Bounds.Width <= 0) return;
        // Above the box in a session, below it at home where there is room.
        var x = AgentButton.TranslatePoint(default, Dock)?.X ?? 0;
        if (_vm.IsHome)
        {
            AgentMenu.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            AgentMenu.Margin = new Thickness(Dock.Margin.Left + x, 460, 0, 12);
        }
        else
        {
            AgentMenu.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
            AgentMenu.Margin = new Thickness(Dock.Margin.Left + x, 12, 0, 28 + Slab.Bounds.Height);
        }
    }

    private void OnAskKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        // Enter never stops a running agent; that is Esc or the button.
        if (_vm is { Composer: { IsBusy: false, CanSend: true } c }) c.SendCommand.Execute(null);
    }

    private void SaveTitle()
    {
        if (_vm?.Current is not { } s) return;
        if (string.IsNullOrWhiteSpace(TitleBox.Text)) TitleBox.Text = s.Title;
        else _ = _vm.RenameAsync(s, TitleBox.Text);
    }

    // ── Terminals stay alive while their tab exists, whichever session is on screen ──

    private void ShowTerminals()
    {
        if (_vm is null) return;
        foreach (var gone in _terminals.Keys.Except(_vm.Terminals).ToList())
        {
            _terminals.Remove(gone, out var t);
            End(t!);
            TerminalHost.Children.Remove(t!);
        }
        foreach (var tab in _vm.Terminals.Where(t => !_terminals.ContainsKey(t)))
        {
            var t = new TerminalControl
            {
                StartingDirectory = tab.WorkDir, Process = tab.Process, Args = tab.Args, BufferSize = 5000, FontSize = 13,
                FontFamily = (FontFamily)this.FindResource("Font.Mono")!,
            };
            t.Bind(ForegroundProperty, this.GetResourceObservable("Ink"));
            t.Bind(BackgroundProperty, this.GetResourceObservable("S1"));
            t.TemplateApplied += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                foreach (var v in t.GetVisualDescendants().OfType<TerminalView>())
                    v.Bind(TerminalView.CursorColorProperty, this.GetResourceObservable("Ink", b => (b as ISolidColorBrush)?.Color ?? Colors.Gray));
            }, DispatcherPriority.Loaded);
            _terminals[tab] = t;
            TerminalHost.Children.Add(t);
        }
        foreach (var (tab, t) in _terminals) t.IsVisible = tab.IsCurrent && tab.SessionId == _vm.Current?.Id;
    }

    private static void End(TerminalControl t) { try { t.Kill(); } catch (Exception) { /* it already ended */ } }

    public void EndTerminals() { foreach (var t in _terminals.Values) End(t); }
}
