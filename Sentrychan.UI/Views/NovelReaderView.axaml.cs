using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Views;

/// <summary>
/// A novel's page. The view-model knows the place as a share of the text; this turns it into a scroll
/// position and back, and keeps the same line in view when the letters or the window change size.
/// </summary>
public partial class NovelReaderView : UserControl
{
    private MangaReaderViewModel? _vm;
    private bool _placing; // the text is new or changed size, and the scroll position isn't the reader's yet

    public NovelReaderView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.TextReady -= PutBack;
            _vm = DataContext as MangaReaderViewModel;
            if (_vm != null) _vm.TextReady += PutBack;
        };
        Scroll.ScrollChanged += (_, e) =>
        {
            if (_vm is not { IsNovel: true, HasText: true }) return;
            if (e.ExtentDelta != default || e.ViewportDelta != default) PutBack();
            else if (!_placing && e.OffsetDelta.Y != 0) _vm.OnPlace(PlaceAt(Scroll.Offset.Y));
        };
    }

    /// <summary>How far down the scroll goes until the last line of the text is on screen.</summary>
    private double TextTravel =>
        Prose.TranslatePoint(new Point(0, Prose.Bounds.Height), Column) is { } end
            ? end.Y + Column.Margin.Top - Scroll.Viewport.Height + 12 : 0;

    private double PlaceAt(double offset) => TextTravel is var travel and > 0 ? Math.Min(1, offset / travel) : 1;

    private void PutBack()
    {
        if (_placing) return;
        _placing = true;
        // After the layout that follows, or there's no height to scroll by.
        Dispatcher.UIThread.Post(() =>
        {
            _placing = false;
            if (_vm is not { HasText: true } || Scroll.Viewport.Height <= 0) return;
            UpdateLayout();
            Scroll.Offset = new Vector(0, Math.Max(0, _vm.Place * TextTravel));
            // A chapter that fits the window has been seen whole; nothing would ever scroll it to its end.
            if (TextTravel <= 0) _vm.OnPlace(1);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Keys, handed over by the reader before anything inside sees them. A screen at a time, keeping a
    /// little of the last one; only at the very end does the same key go on to the next chapter.
    /// </summary>
    public bool HandleKey(KeyEventArgs e)
    {
        // Something in the "Aa" pop-up has its own use for them.
        if (_vm == null || e.Source is Visual v && v != this.GetVisualRoot() && v.FindAncestorOfType<MangaReaderView>(includeSelf: true) == null) return false;
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return false;

        var screen = Math.Max(80, Scroll.Viewport.Height - _vm.NovelLineHeight * 2);
        switch (e.Key)
        {
            case Key.Space when e.KeyModifiers == KeyModifiers.Shift:
            case Key.PageUp:
            case Key.Left: By(-screen); break;
            case Key.Space:
            case Key.PageDown:
            case Key.Right:
                if (_vm.HasText && Scroll.Offset.Y >= Scroll.Extent.Height - Scroll.Viewport.Height - 2) _vm.NextChapterCommand.Execute().Subscribe();
                else By(screen);
                break;
            case Key.Down: By(_vm.NovelLineHeight * 3); break;
            case Key.Up: By(-_vm.NovelLineHeight * 3); break;
            case Key.Home: By(double.NegativeInfinity); break;
            case Key.End: By(double.PositiveInfinity); break;
            case Key.OemPlus or Key.Add: _vm.IncreaseFontCommand.Execute().Subscribe(); break;
            case Key.OemMinus or Key.Subtract: _vm.DecreaseFontCommand.Execute().Subscribe(); break;
            default: return false;
        }
        return true;
    }

    private void By(double distance) =>
        Scroll.Offset = new Vector(0, Math.Clamp(Scroll.Offset.Y + distance, 0, Math.Max(0, Scroll.Extent.Height - Scroll.Viewport.Height)));
}
