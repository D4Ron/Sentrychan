using Avalonia.Controls;
using Avalonia.Media;
using System.Collections.Generic;

namespace Sentrychan.UI.Services;

/// <summary>
/// The app's colours. Every theme is the same drawing in different inks: flat fills, a dark outline,
/// a hard shadow with no blur, one loud colour for what can be pressed. <see cref="Build"/> also hands
/// FluentTheme its accent, which otherwise paints check marks, switches and menus Windows blue.
/// </summary>
public static class Palette
{
    private sealed record Inks(
        string Ink, string App, string Surface, string Card, string Hover,
        string Accent, string OnAccent, string AccentText, string Subtle,
        string Text, string Text2, string Text3, string Muted,
        string Border, string BorderSoft,
        string Green, string Red, string Amber, string Orange, string Dots, bool Light = false);

    // Night: ink indigo and caution tape.
    private static readonly Inks Yoru = new("#0A0812", "#171326", "#1E1930", "#282140", "#342B52",
        "#FFD23F", "#17120A", "#FFDF75", "#43347A", "#FBF6EA", "#C3BAD9", "#9A90B5", "#7A7096",
        "#443A66", "#332B4F", "#5BE39A", "#FF5C74", "#FFB23E", "#FF8A4A", "#2B2344");

    // Paper: a printed page, black ink, one spot of red.
    private static readonly Inks Shiro = new("#1B1626", "#F6EFDF", "#FFFAEE", "#FFFFFF", "#FFF1D2",
        "#E5384F", "#FFFFFF", "#B81F39", "#FFD9D6", "#1B1626", "#4F4760", "#6F667F", "#8D849C",
        "#CFC3AE", "#E4D9C4", "#0B8A54", "#C8213C", "#A86300", "#C24A12", "#E6DAC2", Light: true);

    private static readonly Inks Sakura = new("#14070F", "#2A1220", "#33182A", "#412037", "#522A46",
        "#FF8FB8", "#2A0A1A", "#FFB3CF", "#7A2F56", "#FFF3F7", "#E3BED0", "#BC90A6", "#96708A",
        "#6A3A56", "#512A42", "#6FE0A8", "#FF6479", "#FFCA58", "#FF9A5C", "#43203A");

    private static readonly Inks Neon = new("#000000", "#07090B", "#0D1214", "#131B1D", "#1B2729",
        "#2BFF9E", "#00190D", "#7DFFC4", "#0B4A3A", "#EBFFF5", "#A5D3BF", "#74A08D", "#57796B",
        "#264840", "#1A302B", "#2BFF9E", "#FF4D73", "#FFE14A", "#FF9340", "#10211C");

    // Sentrykun's side: the same tape, printed in red.
    private static readonly Inks Secret = new("#0C0306", "#1C0A10", "#260E16", "#34131E", "#46192A",
        "#FF4B5C", "#1C0207", "#FF8A94", "#7A1C2E", "#FFF1F2", "#E0B4BB", "#B98790", "#94636E",
        "#63283A", "#481C2A", "#5BE39A", "#FF7A6B", "#FFB23E", "#FF8A4A", "#34121D");

    private static Inks For(string theme, bool secret) => secret ? Secret : theme switch
    {
        "Shiro"  => Shiro,
        "Sakura" => Sakura,
        "Neon"   => Neon,
        _        => Yoru,
    };

    public static bool IsLight(string theme, bool secret) => For(theme, secret).Light;

    public static ResourceDictionary Build(string theme, bool secret, bool plain = false)
    {
        var p = For(theme, secret);
        var brushes = new Dictionary<string, string>
        {
            ["InkBrush"] = p.Ink,
            ["AppBackgroundBrush"] = p.App,
            ["SurfaceBackgroundBrush"] = p.Surface,
            ["CardBackgroundBrush"] = p.Card,
            ["CardHoverBackgroundBrush"] = p.Hover,
            ["CardHoverOverlayBrush"] = "#A60A0812",
            ["AccentBrush"] = p.Accent,
            ["OnAccentBrush"] = p.OnAccent,
            ["AccentLightBrush"] = p.AccentText,
            ["AccentSubtleBrush"] = p.Subtle,
            ["TextPrimaryBrush"] = p.Text,
            ["TextSecondaryBrush"] = p.Text2,
            ["TextTertiaryBrush"] = p.Text3,
            ["TextMutedBrush"] = p.Muted,
            ["BorderBrush"] = p.Border,
            ["BorderSubtleBrush"] = p.BorderSoft,
            ["BorderEmphasisBrush"] = p.Accent,
            ["StatusGreenBrush"] = p.Green,
            ["StatusRedBrush"] = p.Red,
            ["StatusAmberBrush"] = p.Amber,
            ["AccentOrangeBrush"] = p.Orange,
            ["HalftoneBrush"] = p.Dots,
            // The censor bar and the speech bubble look the same in every theme, like the character does.
            ["BarBrush"] = "#08060E",
            ["BarTextBrush"] = "#FAF8FF",
            ["BubbleBrush"] = "#FFFAEE",
            ["BubbleTextBrush"] = "#1B1626",
            ["BubbleText2Brush"] = "#4F4760",
            ["BubbleInkBrush"] = "#0A0812",
            ["BubbleTailBrush"] = "#FFFAEE",
            ["BubbleTailInkBrush"] = "#0A0812",
            ["BarDotsBrush"] = "#2B2440",
            ["ScrimBrush"] = p.Light ? "#8C1B1626" : "#B3050309",
        };
        foreach (var c in "ABCDEF")
            brushes["PosterPlaceholder" + c] = p.Hover;

        if (plain)
        {
            // The same colours without the printing: hairlines for ink, no dots, no black bars, nobody speaking.
            foreach (var (key, hex) in new[]
                     {
                         ("InkBrush", p.BorderSoft), ("HalftoneBrush", "#00000000"), ("BarDotsBrush", "#00000000"), ("BarBrush", p.Hover), ("BarTextBrush", p.Text),
                         ("BubbleBrush", p.Card), ("BubbleTextBrush", p.Text), ("BubbleText2Brush", p.Text2), ("BubbleInkBrush", p.BorderSoft),
                         ("BubbleTailBrush", "#00000000"), ("BubbleTailInkBrush", "#00000000"),
                     }) brushes[key] = hex;
        }

        var d = new ResourceDictionary();
        foreach (var (key, hex) in brushes) d[key] = Brush(hex);

        d["HardShadow"] = BoxShadows.Parse($"4 4 0 0 {p.Ink}");
        d["HardShadowSmall"] = BoxShadows.Parse($"2 2 0 0 {p.Ink}");
        d["AccentShadow"] = BoxShadows.Parse($"5 5 0 0 {p.Accent}");
        d["PopShadow"] = BoxShadows.Parse($"8 8 0 0 {p.Ink}");
        if (plain)
        {
            d["HardShadow"] = BoxShadows.Parse("0 1 4 0 #30000000");
            d["HardShadowSmall"] = default(BoxShadows);
            d["AccentShadow"] = BoxShadows.Parse("0 4 14 0 #50000000");
            d["PopShadow"] = BoxShadows.Parse("0 10 36 0 #70000000");
            foreach (var face in new[] { "DisplayFont", "BodyFont", "PixelFont" }) d[face] = FontFamily.Default;
            d["DisplayWeight"] = FontWeight.SemiBold;
        }

        // FluentTheme's own names.
        var accent = Color.Parse(p.Accent);
        foreach (var name in new[] { "", "Dark1", "Dark2", "Dark3", "Light1", "Light2", "Light3" })
            d["SystemAccentColor" + name] = accent;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            d["AccentButtonBackground" + state] = Brush(p.Accent);
            d["AccentButtonForeground" + state] = Brush(p.OnAccent);
            d["CheckBoxCheckGlyphForegroundChecked" + state] = Brush(p.OnAccent);
            d["CheckBoxCheckGlyphForegroundIndeterminate" + state] = Brush(p.OnAccent);
            d["ToggleSwitchKnobFillOn" + state] = Brush(p.OnAccent);
            d["ComboBoxItemBackgroundSelected" + state] = Brush(p.Subtle);
            d["ComboBoxItemForegroundSelected" + state] = Brush(p.Text);
        }
        d["AccentButtonBackgroundDisabled"] = Brush(p.Accent);
        d["AccentButtonForegroundDisabled"] = Brush(p.OnAccent);
        foreach (var name in new[] { "FlyoutPresenterBackground", "MenuFlyoutPresenterBackground", "ComboBoxDropDownBackground", "ToolTipBackground" })
            d[name] = Brush(p.Card);
        foreach (var name in new[] { "FlyoutBorderThemeBrush", "MenuFlyoutPresenterBorderBrush", "ComboBoxDropDownBorderBrush", "ToolTipBorderBrush" })
            d[name] = Brush(p.Ink);
        d["ToolTipForeground"] = Brush(p.Text);
        return d;
    }

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));
}
