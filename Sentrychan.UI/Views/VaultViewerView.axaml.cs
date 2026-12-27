using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sentrychan.UI.ViewModels;
using System;
using System.ComponentModel;
using System.Reactive.Linq;

namespace Sentrychan.UI.Views;

/// <summary>One picture of the vault, large, over the page it was picked from.</summary>
public partial class VaultViewerView : UserControl
{
    private VaultViewModel? _vm;
    private long _wheelAt;

    public VaultViewerView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.PropertyChanged -= VmChanged;
            _vm = DataContext as VaultViewModel;
            if (_vm != null) _vm.PropertyChanged += VmChanged;
        };
        // On the way in: the arrows would otherwise move between the buttons, and Space press one.
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        Stage.AddHandler(PointerWheelChangedEvent, Wheel, RoutingStrategies.Tunnel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible) Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
    }

    private void VmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VaultViewModel.Viewing)) Scroll.Offset = default;
        if (e.PropertyName != nameof(VaultViewModel.IsWide)) return;
        Scroll.VerticalScrollBarVisibility = _vm!.IsWide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        Full.MaxWidth = _vm.IsWide ? 1100 : double.PositiveInfinity;
    }

    private void Keys(object? sender, KeyEventArgs e)
    {
        if (_vm is not { IsViewing: true } vm || e.KeyModifiers != KeyModifiers.None || e.Source is ComboBox or ComboBoxItem) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Right or Key.Space or Key.PageDown: vm.NextPictureCommand.Execute().Subscribe(); break;
            case Key.Left or Key.Back or Key.PageUp: vm.PreviousPictureCommand.Execute().Subscribe(); break;
            case Key.Down when vm.IsWide: Scroll.Offset += new Vector(0, 90); break;
            case Key.Up when vm.IsWide: Scroll.Offset -= new Vector(0, 90); break;
            case Key.Home: vm.GoTo(0); break;
            case Key.End: vm.GoToEnd(); break;
            case Key.F: vm.FavouritePictureCommand.Execute().Subscribe(); break;
            case Key.S: vm.ToggleSlidesCommand.Execute().Subscribe(); break;
            case Key.Z: vm.ToggleWideCommand.Execute().Subscribe(); break;
            case Key.R: vm.ReadFromHereCommand.Execute().Subscribe(); break;
            case Key.Delete: vm.DeletePictureCommand.Execute().Subscribe(); break;
            case Key.Escape: vm.CloseViewer(); break;
            default: e.Handled = false; break;
        }
    }

    // The wheel turns to the next picture; a large one is scrolled first, and turned at its end.
    private void Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is not { } vm || e.Delta.Y == 0) return;
        e.Handled = true;
        var down = e.Delta.Y < 0;
        if (vm.IsWide)
        {
            var end = Math.Max(0, Scroll.Extent.Height - Scroll.Viewport.Height);
            if (down ? Scroll.Offset.Y < end - 1 : Scroll.Offset.Y > 1)
            {
                Scroll.Offset = new Vector(0, Math.Clamp(Scroll.Offset.Y - e.Delta.Y * 90, 0, end));
                _wheelAt = Environment.TickCount64;
                return;
            }
        }
        // A touchpad sends dozens of small steps for one push.
        if (Environment.TickCount64 - _wheelAt < (vm.IsWide ? 350 : 70)) return;
        _wheelAt = Environment.TickCount64;
        (down ? vm.NextPictureCommand : vm.PreviousPictureCommand).Execute().Subscribe();
    }
}
