using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sentrychan.UI.Controls;

/// <summary>A row that knows how tall it is, so a long page is measured without building it.</summary>
public interface IRow { double Height { get; } }

/// <summary>
/// Thousands of rows on a page that scrolls as a whole: only the ones near the screen exist, and
/// scrolling hands them on to the next. Heights are known, unlike with a virtualising list, which
/// guesses them and lets the scroll bar jump when headings and pictures take turns.
/// </summary>
public sealed class RowsPanel : Panel
{
    public static readonly StyledProperty<IReadOnlyList<IRow>?> RowsProperty =
        AvaloniaProperty.Register<RowsPanel, IReadOnlyList<IRow>?>(nameof(Rows));
    public IReadOnlyList<IRow>? Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }

    /// <summary>How wide the rows are: what's in them is divided up by whoever makes them.</summary>
    public static readonly StyledProperty<double> RowWidthProperty =
        AvaloniaProperty.Register<RowsPanel, double>(nameof(RowWidth));
    public double RowWidth { get => GetValue(RowWidthProperty); set => SetValue(RowWidthProperty, value); }

    private readonly Dictionary<int, Control> _shown = [];
    private readonly Dictionary<Type, Stack<Control>> _spare = [];
    private double[] _tops = [0];
    private Rect _view;
    private (int First, int Last) _range = (0, -1);

    public RowsPanel() => EffectiveViewportChanged += (_, e) =>
    {
        _view = e.EffectiveViewport;
        if (Range() != _range) InvalidateMeasure();
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != RowsProperty) return;
        foreach (var index in _shown.Keys.ToList()) PutAway(index);
        var rows = Rows ?? [];
        _tops = new double[rows.Count + 1];
        for (var i = 0; i < rows.Count; i++) _tops[i + 1] = _tops[i] + rows[i].Height;
        InvalidateMeasure();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (e.WidthChanged && e.NewSize.Width > 0) SetCurrentValue(RowWidthProperty, e.NewSize.Width);
    }

    /// <summary>Scrolls a row onto the screen, if it isn't there.</summary>
    public void ShowRow(int index)
    {
        if (index < 0 || index >= _tops.Length - 1) return;
        var (top, bottom) = (_tops[index], _tops[index + 1]);
        if (top >= _view.Top && bottom <= _view.Bottom) return;
        var room = Math.Max(0, (_view.Height - (bottom - top)) / 2); // in the middle, not at the edge
        this.BringIntoView(new Rect(0, Math.Max(0, top - room), Bounds.Width, bottom - top + 2 * room));
    }

    // Most of a screen more on either side, so what comes next is usually there already.
    private (int, int) Range()
    {
        var count = _tops.Length - 1;
        if (count == 0 || _view.Height <= 0 || _view.Width <= 0) return (0, -1);
        var more = _view.Height * 0.75;
        return (Math.Clamp(At(_view.Top - more), 0, count - 1), Math.Clamp(At(_view.Bottom + more), 0, count - 1));

        int At(double y)
        {
            var i = Array.BinarySearch(_tops, y);
            return i >= 0 ? i : ~i - 1;
        }
    }

    private void PutAway(int index)
    {
        if (!_shown.Remove(index, out var row)) return;
        row.IsVisible = false;
        var type = row.DataContext!.GetType();
        if (!_spare.TryGetValue(type, out var spare)) _spare[type] = spare = new Stack<Control>();
        spare.Push(row);
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 0 : available.Width;
        var rows = Rows ?? [];
        _range = Range();
        foreach (var index in _shown.Keys.Where(i => i < _range.First || i > _range.Last).ToList()) PutAway(index);
        for (var i = _range.First; i <= _range.Last; i++)
        {
            if (!_shown.TryGetValue(i, out var row))
            {
                var data = rows[i];
                if (_spare.TryGetValue(data.GetType(), out var spare) && spare.TryPop(out row))
                {
                    row.DataContext = data;
                    row.IsVisible = true;
                }
                else
                {
                    row = this.FindDataTemplate(data)?.Build(data) ?? new Control();
                    row.DataContext = data;
                    Children.Add(row);
                }
                _shown[i] = row;
            }
            row.Measure(new Size(width, rows[i].Height));
        }
        return new Size(width, _tops[^1]);
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (var (index, row) in _shown)
            row.Arrange(new Rect(0, _tops[index], final.Width, _tops[index + 1] - _tops[index]));
        return final;
    }
}

/// <summary>Things of one size side by side. Handed other things to show, it keeps the controls it has.</summary>
public sealed class CellsPanel : Panel
{
    public static readonly StyledProperty<IReadOnlyList<object>?> CellsProperty =
        AvaloniaProperty.Register<CellsPanel, IReadOnlyList<object>?>(nameof(Cells));
    public IReadOnlyList<object>? Cells { get => GetValue(CellsProperty); set => SetValue(CellsProperty, value); }

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<CellsPanel, IDataTemplate?>(nameof(ItemTemplate));
    public IDataTemplate? ItemTemplate { get => GetValue(ItemTemplateProperty); set => SetValue(ItemTemplateProperty, value); }

    public static readonly StyledProperty<double> CellWidthProperty = AvaloniaProperty.Register<CellsPanel, double>(nameof(CellWidth), 100);
    public double CellWidth { get => GetValue(CellWidthProperty); set => SetValue(CellWidthProperty, value); }

    public static readonly StyledProperty<double> CellHeightProperty = AvaloniaProperty.Register<CellsPanel, double>(nameof(CellHeight), 100);
    public double CellHeight { get => GetValue(CellHeightProperty); set => SetValue(CellHeightProperty, value); }

    public static readonly StyledProperty<double> GapProperty = AvaloniaProperty.Register<CellsPanel, double>(nameof(Gap), 6);
    public double Gap { get => GetValue(GapProperty); set => SetValue(GapProperty, value); }

    static CellsPanel() => AffectsMeasure<CellsPanel>(CellWidthProperty, CellHeightProperty, GapProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != CellsProperty && change.Property != ItemTemplateProperty) return;
        if (ItemTemplate is not { } template) return;
        var cells = Cells ?? [];
        for (var i = 0; i < Math.Max(cells.Count, Children.Count); i++)
        {
            if (i >= cells.Count) { Children[i].IsVisible = false; continue; }
            if (i < Children.Count) { Children[i].DataContext = cells[i]; Children[i].IsVisible = true; continue; }
            var cell = template.Build(cells[i])!;
            cell.DataContext = cells[i];
            Children.Add(cell);
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size available)
    {
        var size = new Size(CellWidth, CellHeight);
        foreach (var child in Children) child.Measure(size);
        var count = Cells?.Count ?? 0;
        return new Size(Math.Max(0, count * (CellWidth + Gap) - Gap), CellHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i * (CellWidth + Gap), 0, CellWidth, CellHeight));
        return final;
    }
}
