using System.Text.RegularExpressions;

namespace Sentrychan.Core.Vault;

/// <summary>
/// Leaves AI-made titles out of secret mode, for those who don't want them (Settings → Privacy).
/// Uploaders mark them in the title, "[AI]" or "[AI Generated]"; that tag is all this goes by.
/// Nothing is deleted: turning it off brings everything back.
/// </summary>
public static partial class AiContent
{
    public const string HideKey = "HideAiTagged";

    /// <summary>The user's choice; it only counts while secret mode is on.</summary>
    public static bool Hide { get; set; }

    /// <summary>Whether something with this title stays off the screen.</summary>
    public static bool Hides(string? title) => Hide && Privacy.SecretModeActive() && IsTagged(title);

    // Bare "AI" has to be in capitals and alone in its brackets or between commas: "Ai" is a first
    // name, and a circle's artist is written in brackets too.
    [GeneratedRegex(@"[\[(（【](?:[^\[\]()（）【】]*[,/|]\s*)?\s*(?:AI|(?i:AI[\s_-]*(?:generated|assisted|art|made)|AI生成|AIイラスト))\s*(?:[,/|][^\[\]()（）【】]*)?[\])）】]|(?i:\bAI[\s_-]generated\b)")]
    private static partial Regex Tag();

    public static bool IsTagged(string? title) => !string.IsNullOrEmpty(title) && Tag().IsMatch(title);
}
