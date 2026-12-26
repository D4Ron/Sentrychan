using System;

namespace Sentrychan.UI.Services;

/// <summary>Settings → Appearance → Look: who keeps you company, or nobody.</summary>
public enum AppLook
{
    /// <summary>The small one, as she's always been.</summary>
    Classic,
    /// <summary>Undercut, studs and a torn bar.</summary>
    Edgy,
    /// <summary>The same person some years on: adult proportions, a long coat.</summary>
    GrownUp,
    /// <summary>No character: plain icons, quiet outlines, an ordinary typeface.</summary>
    Serious,
    /// <summary>The user's own pictures (<see cref="OwnCharacter"/>).</summary>
    Own,
}

public static class AppLooks
{
    public const string Key = "AppLook";

    /// <summary>The look in use. <see cref="ThemeService.ApplyLook"/> changes it.</summary>
    public static AppLook Current { get; internal set; }

    public static AppLook Parse(string? value) => Enum.TryParse<AppLook>(value, out var look) && Enum.IsDefined(look) ? look : AppLook.Classic;

    /// <summary>What the sheets of this look are called: "sentrychan-edge.png".</summary>
    public static string SheetSuffix(AppLook look) => look switch { AppLook.Edgy => "-edge", AppLook.GrownUp => "-grown", _ => "" };
}

/// <summary>One of the looks to pick from, drawn as itself.</summary>
public sealed record LookChoice(AppLook Look, string Name, string About)
{
    public static readonly LookChoice[] All =
    [
        new(AppLook.Classic, "Sentry-chan", "Small and cheerful"),
        new(AppLook.Edgy, "Edgy", "Undercut, studs, attitude"),
        new(AppLook.GrownUp, "Grown-up", "Older, taller, calmer"),
        new(AppLook.Serious, "Serious", "No character, plain icons"),
        new(AppLook.Own, "Your own", "Made from your pictures"),
    ];
}
