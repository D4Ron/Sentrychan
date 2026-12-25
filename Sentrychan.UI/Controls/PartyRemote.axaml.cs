using Avalonia.Controls;
using Avalonia.Interactivity;
using Sentrychan.UI.ViewModels;
using System;
using System.ComponentModel;

namespace Sentrychan.UI.Controls;

/// <summary>A room's remote: under the screen, and over the picture in full screen.</summary>
public partial class PartyRemote : UserControl
{
    private PartyViewModel? _vm;
    private bool _dragging;

    public PartyRemote()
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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.PropertyChanged -= OnVm;
        _vm = DataContext as PartyViewModel;
        if (_vm == null) return;
        _vm.PropertyChanged += OnVm;
        SeekBar.Value = _vm.Seek;
    }

    private void OnVm(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PartyViewModel.Seek) && !_dragging) SeekBar.Value = _vm!.Seek;
    }
}
