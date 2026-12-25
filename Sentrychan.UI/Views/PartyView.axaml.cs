using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sentrychan.UI.ViewModels;
using System;
using System.ComponentModel;

namespace Sentrychan.UI.Views;

public partial class PartyView : UserControl
{
    private PartyViewModel? _vm;
    private bool _dragging;
    private WindowState _before;
    private Controls.DialogHost? _dialogs;

    public PartyView()
    {
        InitializeComponent();
        // Tunnelled: the slider's own thumb handles the press and would swallow it.
        SeekBar.AddHandler(PointerPressedEvent, (_, _) => _dragging = true, RoutingStrategies.Tunnel);
        SeekBar.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (!_dragging) return;
            _dragging = false;
            _ = _vm?.SeekToAsync(SeekBar.Value);
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_dialogs != null) return;
        // On the window: after a click on the video nothing on this page has the focus.
        TopLevel.GetTopLevel(this)!.KeyDown += OnKey;
        _dialogs = Controls.DialogHost.For(this);
        _dialogs.PropertyChanged += (_, c) => { if (c.Property == IsVisibleProperty && _vm != null) _vm.IsCovered = _dialogs.IsVisible; };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnVm;
            _vm.Player.Changed -= ShowPlayer;
        }
        _vm = DataContext as PartyViewModel;
        if (_vm == null) return;
        _vm.PropertyChanged += OnVm;
        _vm.Player.Changed += ShowPlayer;
        _vm.Lines.CollectionChanged += (_, _) => Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);
        ShowPlayer();
    }

    private void ShowPlayer()
    {
        if (_vm?.Player.Player is { } player && Screen.MediaPlayer != player) Screen.MediaPlayer = player;
    }

    private void OnVm(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PartyViewModel.Seek) && !_dragging) SeekBar.Value = _vm!.Seek;
        if (e.PropertyName != nameof(PartyViewModel.IsCinema) || TopLevel.GetTopLevel(this) is not Window window) return;
        if (_vm!.IsCinema)
        {
            _before = window.WindowState;
            window.WindowState = WindowState.FullScreen;
            Focus(); // the keys (Esc) belong to this page now
        }
        else window.WindowState = _before;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_vm is not { InRoom: true, IsCovered: false } || !IsEffectivelyVisible || e.Source is TextBox) return;
        switch (e.Key)
        {
            case Key.Space: _vm.PlayPauseCommand.Execute().Subscribe(); break;
            case Key.Left: _vm.BackCommand.Execute().Subscribe(); break;
            case Key.Right: _vm.ForwardCommand.Execute().Subscribe(); break;
            case Key.F: _vm.IsCinema = !_vm.IsCinema; break;
            case Key.Escape when _vm.IsCinema: _vm.IsCinema = false; break;
            default: return;
        }
        e.Handled = true;
    }
}
