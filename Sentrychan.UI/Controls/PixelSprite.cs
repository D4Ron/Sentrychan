using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;

namespace Sentrychan.UI.Controls;

/// <summary>What the character is doing. The order is the order of the rows in the sprite sheet.</summary>
public enum SentryPose { Idle, Patrol, Search, Catch, Sleep, Error, Cheer, Read, Watch }

/// <summary>
/// Sentry-chan, or Sentrykun in secret mode, as an animated pixel sprite. The sheets are drawn by
/// tools/sprites/make_sprites.py, one for each look in Settings; the serious look has icons instead. It only ticks while it can be seen: a window in the tray draws nothing.
/// </summary>
public sealed partial class PixelSprite : Control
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

    /// <summary>The look changed: every one on screen is measured and drawn again.</summary>
    internal static void LookChanged() => CharacterChanged?.Invoke();

    /// <summary>A look of its own, whatever the app wears: for choosing one.</summary>
    public static readonly StyledProperty<AppLook?> LookProperty = AvaloniaProperty.Register<PixelSprite, AppLook?>(nameof(Look));
    /// <summary>Stands for somebody in the room. The serious look then shows a person, not what's going on.</summary>
    public static readonly StyledProperty<bool> IsPersonProperty = AvaloniaProperty.Register<PixelSprite, bool>(nameof(IsPerson));

    public AppLook? Look { get => GetValue(LookProperty); set => SetValue(LookProperty, value); }
    public bool IsPerson { get => GetValue(IsPersonProperty); set => SetValue(IsPersonProperty, value); }
    private AppLook Wears => Look ?? AppLooks.Current;
    private int Frames => Wears == AppLook.Serious ? Spokes : Own?.Frames ?? FrameCounts[(int)Pose];

    /// <summary>The user's own pictures. Guests keep their colours, or nobody could be told apart.</summary>
    private OwnCharacter.Strip? Own => Wears == AppLook.Own && Variant is not (> 0 and <= Guests) ? OwnCharacter.For(Pose) : null;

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

    private DispatcherTimer? _timer;
    private int _frame;
    private Window? _window;

    static PixelSprite()
    {
        AffectsRender<PixelSprite>(PoseProperty, VariantProperty, IsPersonProperty);
        AffectsMeasure<PixelSprite>(ScaleProperty, LookProperty);
        PoseProperty.Changed.AddClassHandler<PixelSprite>((s, _) => s._frame = 0);
    }

    public PixelSprite() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);

    private static readonly Dictionary<string, Bitmap> Sheets = [];

    private Bitmap Sheet => Load((Variant is > 0 and <= Guests ? $"guest{Variant}" : IsSentrykun ? "sentrykun" : "sentrychan") + AppLooks.SheetSuffix(Wears));

    private static Bitmap Load(string name)
    {
        if (Sheets.TryGetValue(name, out var have)) return have;
        using var stream = AssetLoader.Open(new Uri($"avares://Sentrychan.UI/Assets/Sprites/{name}.png"));
        return Sheets[name] = new Bitmap(stream);
    }

    protected override Size MeasureOverride(Size availableSize) => Wears == AppLook.Serious ? new(PlainSize + 8, PlainSize + 8) : new(FrameWidth * Scale, FrameHeight * Scale);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        CharacterChanged += Redraw;
        _window = e.Root as Window;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(130), DispatcherPriority.Background, OnTick);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CharacterChanged -= Redraw;
        _timer?.Stop();
        _timer = null;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void Redraw()
    {
        _frame = 0;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!Animate || !IsEffectivelyVisible || _window?.Classes.Contains("idle") == true) return;
        if (Wears == AppLook.Serious && (Pose != SentryPose.Patrol || IsPerson)) return; // only waiting moves
        _frame = (_frame + 1) % Frames;
        var pace = TimeSpan.FromMilliseconds(Own?.Pace ?? 130);
        if (_timer != null && _timer.Interval != pace) _timer.Interval = pace;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Wears == AppLook.Serious) { RenderPlain(context); return; }
        if (Own is { } own) { RenderOwn(context, own); return; }
        var frame = Animate ? _frame % FrameCounts[(int)Pose] : 0;
        context.DrawImage(Sheet,
            new Rect(frame * FrameWidth, (int)Pose * FrameHeight, FrameWidth, FrameHeight),
            new Rect(0, 0, FrameWidth * Scale, FrameHeight * Scale));
    }

    /// <summary>As large as fits, standing on the same floor as the built-in ones; whole pixels as long as there's room for them.</summary>
    private void RenderOwn(DrawingContext context, OwnCharacter.Strip own)
    {
        double w = FrameWidth * Scale, h = FrameHeight * Scale;
        var k = Math.Min(w / own.Used.Width, h / own.Used.Height);
        if (k >= 1) k = Math.Floor(k);
        var size = own.Used.Size * k;
        var frame = Animate ? _frame % own.Frames : 0;
        using var _ = context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = k >= 1 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality });
        context.DrawImage(own.Sheet, own.Used.Translate(new Vector(frame * own.FrameWidth, 0)), new Rect(Math.Round((w - size.Width) / 2), Math.Round(h - size.Height), size.Width, size.Height));
    }
}
