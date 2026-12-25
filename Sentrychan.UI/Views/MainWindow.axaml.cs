using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Sentrychan.UI.ViewModels;
using Sentrychan.Core.Models;
using Sentrychan.Core;
using Sentrychan.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Reactive.Linq;
using Avalonia.Platform.Storage;
using Avalonia.Interactivity;

namespace Sentrychan.UI.Views;

public partial class MainWindow : Window
{
    private int _logoClickCount = 0;
    private DateTime _lastLogoClick = DateTime.MinValue;
    private readonly IThemeService? _themeService;
    private IDisposable? _welcomeSub;
    private IDisposable? _toastSub;

    public MainWindow()
    {
        InitializeComponent();
        Closing += MainWindow_Closing;

        // Panic key: tunnel so no focused control can swallow it first.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!PanicKey.Matches(e)) return;
            e.Handled = true;
            PanicKey.Trigger();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Sources can be dropped anywhere on the window: the sources file, a pack, a zip, or the
        // folder one was unpacked to. Anything else dropped is left alone.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var paths = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths is not { Count: > 0 } || DataContext is not MainWindowViewModel vm) return;
            if (paths.Where(p => p.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } torrents)
            {
                e.Handled = true;
                await vm.AddOwnTorrentsAsync(torrents);
                return;
            }
            if (vm is { IsShowingVault: true, VaultVm: { } vaultPage })
            {
                e.Handled = true;
                await vaultPage.AddPathsAsync(paths);
                return;
            }
            if (!SourcesFileActions.LooksLikeSources(paths))
            {
                vm.ShowToast("Nothing to import", "Drop a torrent, a sources file, a source pack (.dll), or the folder one was unpacked to.");
                return;
            }
            e.Handled = true;
            await vm.ImportSourcesAsync(paths);
        });

        // Top-bar layout: labels drop to icons (tooltips stay) when the centred nav and the
        // logo can't both fit, rather than the nav running over the logo.
        TopBarGrid.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) FitTopNav(); };
        TopNav.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) FitTopNav(); };

        _themeService = App.Services?.GetService<IThemeService>();
        if (_themeService != null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }

        // Initialize WelcomeOverlay
        var quoteService = App.Services?.GetService<QuoteService>();
        if (quoteService != null)
        {
            WelcomeOverlay.SetQuoteService(quoteService);
        }

        this.DataContextChanged += (s, e) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                // Dispose previous subscriptions — DataContextChanged can fire more
                // than once, and stacked subscriptions double-play the welcome
                // overlay and duplicate every toast.
                _welcomeSub?.Dispose();
                _toastSub?.Dispose();

                _welcomeSub = vm.PlayWelcomeCommand.Subscribe(_ => WelcomeOverlay.Play());

                // Transient feedback toasts (download started / added to library / errors).
                _toastSub = vm.ToastRequest.Subscribe(Toast.Show);
                vm.LeavingSecretMode -= CloseWhatIsPrivate;
                vm.LeavingSecretMode += CloseWhatIsPrivate;
            }
        };
    }

    private void CloseWhatIsPrivate()
    {
        Dialogs.CloseAll();
        Toast.Children.Clear();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is MainWindowViewModel vm)
        {
            await vm.InitializeAsync();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty && change.Property != WindowStateProperty) return;

        // Out of sight (tray or minimised): stop the endless animations — they keep the renderer
        // drawing every frame — and give back memory after a while.
        var idle = !IsVisible || WindowState == WindowState.Minimized;
        if (idle == Classes.Contains("idle")) return;
        Classes.Set("idle", idle);
        if (idle) BackgroundTrim.WindowHidden();
        else BackgroundTrim.WindowShown();
    }

    private bool _topNavLabels = true;
    private double _topNavFullWidth;

    private void FitTopNav()
    {
        var available = TopBarGrid.Bounds.Width;
        if (available <= 0 || !TopNav.IsEffectivelyVisible) return;

        // Measure the labelled width whenever labels are showing; while collapsed, use the
        // last measurement (widened a little if the Vault entry appeared since).
        if (_topNavLabels) _topNavFullWidth = TopNav.Bounds.Width;
        var brand = TopBrand.DesiredSize.Width + 16;

        // Three steps: centred with labels; labels nudged right just enough to clear the
        // logo (the default window size lands here); icons only, centred.
        var labels = available >= _topNavFullWidth + brand;
        var nudge = labels ? Math.Max(0, 2 * brand - (available - _topNavFullWidth)) : 0;
        if (Math.Abs(TopNav.Margin.Left - nudge) > 0.5) TopNav.Margin = new Thickness(nudge, 0, 0, 0);
        if (labels == _topNavLabels) return;

        _topNavLabels = labels;
        foreach (var item in TopNav.Children)
            if (item is Controls.NavItem nav) nav.IsExpanded = labels;
    }

    private void OnThemeChanged(bool isSecret)
    {
        // Both modes show artwork now — just swap which character.
        var logoAsset = isSecret
            ? "avares://Sentrychan.UI/Assets/sentrykun_logo.png"
            : "avares://Sentrychan.UI/Assets/logo.png";

        try
        {
            using var logoStream = Avalonia.Platform.AssetLoader.Open(new Uri(logoAsset));
            var logo = new Avalonia.Media.Imaging.Bitmap(logoStream);
            LogoImage.Source = logo;
            TopLogoImage.Source = logo; // the top-bar layout shows the same mark
        }
        catch { /* keep previous logo on load failure */ }

        LogoText.Text = isSecret ? "Sentrykun" : "Sentrychan";
        TopLogoText.Text = LogoText.Text;
        Title = LogoText.Text;

        // Taskbar icon follows the mode
        try
        {
            using var iconStream = Avalonia.Platform.AssetLoader.Open(new Uri(logoAsset));
            Icon = new WindowIcon(iconStream);
        }
        catch { /* ignore */ }
    }

    private void LogoMark_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var now = DateTime.Now;
        if ((now - _lastLogoClick).TotalMilliseconds > 600)
            _logoClickCount = 0;
        _logoClickCount++;
        _lastLogoClick = now;

        if (_logoClickCount >= 3)
        {
            _logoClickCount = 0;
            var themeService = App.Services.GetRequiredService<IThemeService>();
            if (themeService.HasUnlockedThisSession)
            {
                themeService.ToggleSecretMode();
            }
            else
            {
                ShowSecretPasswordPrompt();
            }
        }
    }

    private void ShowSecretPasswordPrompt()
    {
        var overlay = new Border
        {
            Background = Brushes.Transparent,
            ZIndex = 999,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(60, 6, 0, 0)
        };
        var pwBox = new TextBox
        {
            Watermark = "unlock code",
            PasswordChar = (char)0x25CF,
            Width = 140,
            Height = 28,
            FontSize = 11
        };
        overlay.Child = pwBox;
        RootGrid.Children.Add(overlay);
        pwBox.Focus();

        pwBox.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter)
            {
                var themeService = App.Services!.GetRequiredService<IThemeService>();
                bool success = themeService.TryUnlock(pwBox.Text ?? string.Empty);
                pwBox.Text = string.Empty;
                RootGrid.Children.Remove(overlay);
                if (success) themeService.ActivateSecretMode();
            }
            else if (e.Key == Key.Escape)
            {
                pwBox.Text = string.Empty;
                RootGrid.Children.Remove(overlay);
            }
        };
        pwBox.LostFocus += (s, e) =>
        {
            pwBox.Text = string.Empty;
            RootGrid.Children.Remove(overlay);
        };
    }

    private void OnSeriesDetailRequested(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.DataContext is Series series && DataContext is MainWindowViewModel vm)
        {
            vm.OpenSeriesDetailsCommand.Execute(series);
        }
    }

    private void OnDownloadAllPending(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            // Snapshot — each Download fires an event that removes the card from the list.
            foreach (var card in System.Linq.Enumerable.ToList(vm.PendingConfirms))
                card.DownloadCommand.Execute().Subscribe();
        }
    }

    private void OnTogglePendingInbox(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.IsPendingInboxExpanded = !vm.IsPendingInboxExpanded;
    }

    private void OnHideInbox(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.IsInboxHidden = true;
    }

    private void OnShowInbox(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.IsInboxHidden = false;
    }

    private async void OnReportProblem(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) await vm.ShowProblemReportAsync();
    }

    private void OnToggleSidebar(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.IsSidebarHidden = !vm.IsSidebarHidden;
    }

    private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            // The tray icon is the way back from a hidden window. On Linux it needs a
            // StatusNotifier host, which many desktops don't have, so minimise instead: the window
            // stays in the task bar. (macOS brings it back from the Dock — see App.)
            if (OperatingSystem.IsLinux()) WindowState = WindowState.Minimized;
            else Hide();
        }
    }
}