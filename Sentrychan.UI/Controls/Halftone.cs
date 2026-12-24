using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;

namespace Sentrychan.UI.Controls;

/// <summary>
/// The dots a printed page is shaded with: large in one corner, fading out towards the other. Purely
/// decoration, drawn once.
/// </summary>
public sealed class Halftone : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<Halftone, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<double> PitchProperty = AvaloniaProperty.Register<Halftone, double>(nameof(Pitch), 11);

    /// <summary>The corner the dots grow towards.</summary>
    public static readonly StyledProperty<bool> FromLeftProperty = AvaloniaProperty.Register<Halftone, bool>(nameof(FromLeft));
    public static readonly StyledProperty<bool> FromBottomProperty = AvaloniaProperty.Register<Halftone, bool>(nameof(FromBottom));

    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double Pitch { get => GetValue(PitchProperty); set => SetValue(PitchProperty, value); }
    public bool FromLeft { get => GetValue(FromLeftProperty); set => SetValue(FromLeftProperty, value); }
    public bool FromBottom { get => GetValue(FromBottomProperty); set => SetValue(FromBottomProperty, value); }

    static Halftone()
    {
        AffectsRender<Halftone>(FillProperty, PitchProperty, FromLeftProperty, FromBottomProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<Halftone>(false);
        ClipToBoundsProperty.OverrideDefaultValue<Halftone>(true);
    }

    public override void Render(DrawingContext context)
    {
        if (Fill == null || Pitch < 4) return;
        double w = Bounds.Width, h = Bounds.Height;
        for (int row = 0; row * Pitch * 0.87 < h; row++)
        for (double x = row % 2 * Pitch / 2; x < w; x += Pitch)
        {
            var y = row * Pitch * 0.87;
            var dx = (FromLeft ? x : w - x) / w;
            var dy = (FromBottom ? h - y : y) / h;
            var strength = 1 - Math.Sqrt(dx * dx + dy * dy);
            if (strength <= 0.04) continue;
            var r = Pitch * 0.46 * Math.Min(1, strength * 1.15);
            context.DrawEllipse(Fill, null, new Point(x, y), r, r);
        }
    }
}
