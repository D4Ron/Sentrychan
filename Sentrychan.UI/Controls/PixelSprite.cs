using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;

namespace Sentrychan.UI.Controls;

/// <summary>What the character is doing. The order is the order of the rows in the sprite sheet.</summary>
public enum SentryPose { Idle, Patrol, Search, Catch, Sleep, Error, Cheer, Read, Watch }

/// <summary>
/// Sentry-chan, or Sentrykun in secret mode, as an animated pixel sprite. The sheets are drawn by
/// tools/sprites/make_sprites.py. It only ticks while it can be seen: a window in the tray draws nothing.
/// </summary>
public sealed class PixelSprite : Control
{
    public const int FrameWidth = 64, FrameHeight = 56;

    /// <summary>Frames per pose, in row order (make_sprites.py draws them; a test compares).</summary>
    public static readonly IReadOnlyList<int> FrameCounts = [6, 8, 8, 8, 8, 8, 8, 8, 8];

    /// <summary>Settings → Appearance: off shows one still frame of each pose.</summary>
    public static bool Animate { get; set; } = true;

    /// <summary>Secret mode: the other character. Everything on screen changes at once.</summary>
    public static bool IsSentrykun
    {
        get => _isSentrykun;
        set { if (_isSentrykun == value) return; _isSentrykun = value; CharacterChanged?.Invoke(); }
    }
    private static bool _isSentrykun;
    private static event Action? CharacterChanged;

    public static readonly StyledProperty<SentryPose> PoseProperty =
        AvaloniaProperty.Register<PixelSprite, SentryPose>(nameof(Pose));

    /// <summary>Screen pixels per sprite pixel. Whole numbers only, or the pixels come out uneven.</summary>
    public static readonly StyledProperty<int> ScaleProperty =
        AvaloniaProperty.Register<PixelSprite, int>(nameof(Scale), 2);

    /// <summary>0 is the character herself; 1 to <see cref="Guests"/> are watch-party guests in other colours.</summary>
    public static readonly StyledProperty<int> VariantProperty =
        AvaloniaProperty.Register<PixelSprite, int>(nameof(Variant));

    public const int Guests = 5;

    public int Variant { get => GetValue(VariantProperty); set => SetValue(VariantProperty, value); }
    public SentryPose Pose { get => GetValue(PoseProperty); set => SetValue(PoseProperty, value); }
    public int Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    private static Bitmap? _chan, _kun;
    private DispatcherTimer? _timer;
    private int _frame;
    private Window? _window;

    static PixelSprite()
    {
        AffectsRender<PixelSprite>(PoseProperty, VariantProperty);
        AffectsMeasure<PixelSprite>(ScaleProperty);
        PoseProperty.Changed.AddClassHandler<PixelSprite>((s, _) => s._frame = 0);
    }

    public PixelSprite() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);

    private static readonly Bitmap?[] _guests = new Bitmap?[Guests];

    private Bitmap Sheet => Variant is > 0 and <= Guests ? _guests[Variant - 1] ??= Load($"guest{Variant}")
        : IsSentrykun ? _kun ??= Load("sentrykun") : _chan ??= Load("sentrychan");

    private static Bitmap Load(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Sentrychan.UI/Assets/Sprites/{name}.png"));
        return new Bitmap(stream);
    }

    protected override Size MeasureOverride(Size availableSize) => new(FrameWidth * Scale, FrameHeight * Scale);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        CharacterChanged += InvalidateVisual;
        _window = e.Root as Window;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(130), DispatcherPriority.Background, OnTick);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CharacterChanged -= InvalidateVisual;
        _timer?.Stop();
        _timer = null;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!Animate || !IsEffectivelyVisible || _window?.Classes.Contains("idle") == true) return;
        _frame = (_frame + 1) % FrameCounts[(int)Pose];
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var frame = Animate ? _frame % FrameCounts[(int)Pose] : 0;
        context.DrawImage(Sheet,
            new Rect(frame * FrameWidth, (int)Pose * FrameHeight, FrameWidth, FrameHeight),
            new Rect(0, 0, FrameWidth * Scale, FrameHeight * Scale));
    }
}
