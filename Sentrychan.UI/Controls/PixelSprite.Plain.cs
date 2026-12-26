using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using System;
using System.Collections.Generic;

namespace Sentrychan.UI.Controls;

/// <summary>The serious look: what the character would be acting out, as a plain icon.</summary>
public sealed partial class PixelSprite
{
    /// <summary>The icon's box, on a 24-unit grid.</summary>
    private double PlainSize => 12 + 12 * Scale;

    private const int Spokes = 12;

    private static readonly Dictionary<SentryPose, Geometry> Plain = new()
    {
        [SentryPose.Idle] = Geometry.Parse("M12,3 A9,9 0 1 1 11.99,3 M12,11 L12,16.5 M12,7.4 L12,7.6"),
        [SentryPose.Search] = Geometry.Parse("M10.5,4 A6.5,6.5 0 1 1 10.49,4 M15.3,15.3 L20.5,20.5"),
        [SentryPose.Catch] = Geometry.Parse("M12,3.5 L12,14.5 M7.5,10.5 L12,15 L16.5,10.5 M4,16.5 L4,20 L20,20 L20,16.5"),
        [SentryPose.Sleep] = Geometry.Parse("M19.5,14.5 A8.2,8.2 0 1 1 9.5,4.5 A6.6,6.6 0 0 0 19.5,14.5 Z"),
        [SentryPose.Error] = Geometry.Parse("M12,4 L21,19.5 L3,19.5 Z M12,10 L12,14.4 M12,16.9 L12,17.1"),
        [SentryPose.Cheer] = Geometry.Parse("M12,3 A9,9 0 1 1 11.99,3 M7.8,12.3 L10.8,15.3 L16.3,9.3"),
        [SentryPose.Read] = Geometry.Parse("M12,6.5 C10,5 7,4.6 3.5,5 L3.5,18 C7,17.6 10,18 12,19.5 C14,18 17,17.6 20.5,18 L20.5,5 C17,4.6 14,5 12,6.5 Z M12,6.5 L12,19.5"),
        [SentryPose.Watch] = Geometry.Parse("M3.5,5 L20.5,5 L20.5,16.5 L3.5,16.5 Z M8.5,20 L15.5,20 M10.3,8.3 L14.4,10.75 L10.3,13.2 Z"),
    };
    private static readonly Geometry Person = Geometry.Parse("M12,4 A4,4 0 1 1 11.99,4 M4.5,20.5 C4.5,16 7.5,14 12,14 C16.5,14 19.5,16 19.5,20.5");

    /// <summary>The guests' colours, the ones their pixel selves are dressed in.</summary>
    private static readonly Color[] GuestColours = [Color.FromRgb(46, 150, 140), Color.FromRgb(232, 120, 60), Color.FromRgb(104, 122, 214), Color.FromRgb(214, 82, 106), Color.FromRgb(224, 180, 66)];

    private IBrush Theme(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var b) && b is IBrush brush ? brush : fallback;

    private void RenderPlain(DrawingContext context)
    {
        var size = PlainSize;
        var k = size / 24;
        using var _ = context.PushTransform(Matrix.CreateScale(k, k) * Matrix.CreateTranslation(Math.Round((Bounds.Width - size) / 2), Math.Round((Bounds.Height - size) / 2)));

        if (IsPerson)
        {
            var colour = Variant is > 0 and <= Guests ? new ImmutableSolidColorBrush(GuestColours[Variant - 1]) : Theme("AccentBrush", Brushes.Gold);
            // Asleep means they have nothing to watch.
            using var __ = context.PushOpacity(Pose == SentryPose.Sleep ? 0.45 : 1);
            context.DrawGeometry(null, Line(colour), Person);
            return;
        }
        var ink = Theme(Pose switch { SentryPose.Error => "StatusRedBrush", SentryPose.Cheer => "StatusGreenBrush", _ => "TextSecondaryBrush" }, Brushes.Gray);
        if (Pose != SentryPose.Patrol) { context.DrawGeometry(null, Line(ink), Plain[Pose]); return; }

        // At work: the ring of spokes everybody knows.
        for (var i = 0; i < Spokes; i++)
        {
            var a = i * Math.Tau / Spokes - Math.PI / 2;
            using var __ = context.PushOpacity(1 - (_frame - i + Spokes) % Spokes * 0.075);
            context.DrawLine(Line(ink), new Point(12 + 5 * Math.Cos(a), 12 + 5 * Math.Sin(a)), new Point(12 + 9 * Math.Cos(a), 12 + 9 * Math.Sin(a)));
        }

        static Pen Line(IBrush brush) => new(brush, 1.7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    }
}
