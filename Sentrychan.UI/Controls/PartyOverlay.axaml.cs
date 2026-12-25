using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Sentrychan.UI.ViewModels;
using System;

namespace Sentrychan.UI.Controls;

/// <summary>
/// What floats on a party's picture: shouts, and in full screen the talk and the remote. The video is
/// a native surface, so this lives in a window of its own on top of it (VideoView's Content).
/// </summary>
public partial class PartyOverlay : UserControl
{
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2.8) };
    private PartyViewModel? _vm;
    private Point _lastPointer;

    public PartyOverlay()
    {
        InitializeComponent();
        _hide.Tick += (_, _) => { if (!SayBox.IsFocused && !Bar.IsPointerOver) ShowRemote(false); };
        PointerMoved += (_, e) =>
        {
            // VLC redrawing underneath makes Windows report moves of a mouse that lies still.
            var at = e.GetPosition(this);
            if (at == _lastPointer) return;
            _lastPointer = at;
            ShowRemote(true);
        };
        DoubleTapped += (_, e) => { if (!Bar.IsPointerOver && _vm != null) _vm.IsCinema = !_vm.IsCinema; };
        PointerPressed += (_, _) => { if (!Bar.IsPointerOver) Focus(); };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.Shouted -= OnShout;
        _vm = DataContext as PartyViewModel;
        if (_vm != null) _vm.Shouted += OnShout;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _hide.Stop();
    }

    public void ShowRemote(bool on)
    {
        Bar.Opacity = on ? 1 : 0;
        Bar.IsHitTestVisible = on;
        Talk.Margin = new Thickness(22, 0, 0, on ? 132 : 28);
        Cursor = on || _vm?.IsCinema != true ? Cursor.Default : new Cursor(StandardCursorType.None);
        _hide.Stop();
        if (on) _hide.Start();
    }

    /// <summary>Enter in full screen: talk without reaching for the mouse.</summary>
    public void StartTyping()
    {
        ShowRemote(true);
        SayBox.Focus();
    }

    private void OnShout(string who, string text)
    {
        if (!IsEffectivelyVisible || Shouts.Bounds.Width < 200) return;
        var shout = new Border
        {
            Classes = { "shout" },
            RenderTransformOrigin = RelativePoint.Center,
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = text, FontFamily = this.FindResource("DisplayFont") as FontFamily ?? FontFamily.Default, FontSize = 34, Foreground = this.FindResource("BubbleTextBrush") as IBrush ?? Brushes.Black },
                    new TextBlock { Text = who, FontSize = 12, FontWeight = FontWeight.ExtraBold, Foreground = this.FindResource("BubbleTextBrush") as IBrush ?? Brushes.Black, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right },
                },
            },
        };
        // Along the edges: the middle is where the scene is, the bottom where the subtitles are.
        var right = Random.Shared.Next(2) == 0;
        var room = Shouts.Bounds;
        shout.SetValue(right ? Canvas.RightProperty : Canvas.LeftProperty, 24 + Random.Shared.NextDouble() * room.Width * 0.14);
        Canvas.SetTop(shout, room.Height * (0.08 + Random.Shared.NextDouble() * 0.45));
        if (Shouts.Children.Count >= 12) Shouts.Children.RemoveAt(0);
        Shouts.Children.Add(shout);
        DispatcherTimer.RunOnce(() => Shouts.Children.Remove(shout), TimeSpan.FromSeconds(2.6));
    }
}
