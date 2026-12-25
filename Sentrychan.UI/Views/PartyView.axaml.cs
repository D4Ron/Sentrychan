using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;
using System;
using System.ComponentModel;

namespace Sentrychan.UI.Views;

public partial class PartyView : UserControl
{
    private PartyViewModel? _vm;
    private WindowState _before;
    private Controls.DialogHost? _dialogs;

    public PartyView()
    {
        InitializeComponent();
        // It lives in a window of its own: keys pressed there never pass through this one.
        Overlay.KeyDown += OnKey;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_dialogs != null) return;
        // On the window: after a click on the video nothing on this page has the focus.
        var top = TopLevel.GetTopLevel(this)!;
        top.KeyDown += OnKey;
        // Hidden to the tray, Windows would leave the floating window standing on the desktop.
        top.PropertyChanged += (_, c) => { if (c.Property == IsVisibleProperty && _vm != null) _vm.IsAway = !top.IsVisible; };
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
        Overlay.DataContext = _vm; // it doesn't inherit across windows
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
        if (e.PropertyName != nameof(PartyViewModel.IsCinema) || TopLevel.GetTopLevel(this) is not Window window) return;
        if (_vm!.IsCinema)
        {
            _before = window.WindowState;
            window.WindowState = WindowState.FullScreen;
            Overlay.ShowRemote(true);
            Focus(); // the keys (Esc) belong to this page now
        }
        else window.WindowState = _before;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (PanicKey.Matches(e) && ReferenceEquals(sender, Overlay)) { e.Handled = true; PanicKey.Trigger(); return; }
        if (_vm is not { InRoom: true, IsCovered: false } || !IsEffectivelyVisible) return;
        if (e.Source is TextBox)
        {
            if (e.Key != Key.Escape || !_vm.IsCinema) return;
            Overlay.Focus(); // out of the text first, out of full screen with the next one
            e.Handled = true;
            return;
        }
        if (e.Source is ComboBox or ComboBoxItem) return;
        switch (e.Key)
        {
            case Key.Space: _vm.PlayPauseCommand.Execute().Subscribe(); break;
            case Key.Left: _vm.BackCommand.Execute().Subscribe(); break;
            case Key.Right: _vm.ForwardCommand.Execute().Subscribe(); break;
            case Key.Up: _vm.Volume = Math.Min(100, _vm.Volume + 5); break;
            case Key.Down: _vm.Volume = Math.Max(0, _vm.Volume - 5); break;
            case Key.M: _vm.IsMuted = !_vm.IsMuted; break;
            case Key.S: _vm.CycleSubtitles(); break;
            case Key.Enter when _vm.IsCinema && _vm.ShowVideo: Overlay.StartTyping(); break;
            case Key.F: _vm.IsCinema = !_vm.IsCinema; break;
            case Key.Escape when _vm.IsCinema: _vm.IsCinema = false; break;
            default: return;
        }
        e.Handled = true;
    }
}
