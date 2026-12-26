using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Party;

/// <summary>
/// A planned party as it's sent to friends: a line anyone can read, with a piece at the end that their
/// app reads. It names the show, the episodes and the host's release, never where to get them: everybody's
/// own app looks that up in its own sources.
/// </summary>
public sealed partial record PartyInvite
{
    private const string Mark = "SENTRYPLAN.";
    /// <summary>More than anyone watches in a sitting; an invitation can't make an app fetch a whole archive.</summary>
    public const int MostEpisodes = 13;

    [JsonPropertyName("p")] public string PlanId { get; init; } = "";
    [JsonPropertyName("c")] public string Code { get; init; } = "";
    [JsonPropertyName("h")] public string Host { get; init; } = "";
    [JsonPropertyName("t")] public string Title { get; init; } = "";
    [JsonPropertyName("m")] public int MalId { get; init; }
    [JsonPropertyName("a")] public int First { get; init; }
    [JsonPropertyName("z")] public int Last { get; init; }
    [JsonPropertyName("s")] public DateTime StartsAt { get; init; }
    [JsonPropertyName("r")] public string? Release { get; init; }
    /// <summary>It isn't happening after all.</summary>
    [JsonPropertyName("x")] public bool Off { get; init; }

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    public static PartyInvite From(PartyPlan plan) => new()
    {
        PlanId = plan.PlanId, Code = plan.Code, Host = plan.HostName, Title = plan.Title, MalId = plan.MalId,
        First = plan.FirstEpisode, Last = plan.LastEpisode, StartsAt = DateTime.SpecifyKind(plan.StartsAt, DateTimeKind.Utc),
        Release = plan.Release, Off = plan.State == PartyPlanState.Cancelled,
    };

    public string ToBlob()
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize)) JsonSerializer.Serialize(deflate, this, Json);
        return Mark + Base64Url.EncodeToString(packed.ToArray());
    }

    /// <summary>What goes into the chat. The time carries its zone, for friends who read it before their app does.</summary>
    public string ToMessage(TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var at = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(StartsAt, DateTimeKind.Utc), zone);
        var offset = zone.GetUtcOffset(at);
        var utc = offset == TimeSpan.Zero ? "UTC" : $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:h\\:mm}".Replace(":00", "");
        return $"Watch party: {Title}, {Episodes(First, Last)}\n{at.ToString("dddd d MMMM, HH:mm", CultureInfo.CurrentCulture)} ({utc})\n"
             + "Copy this whole message and paste it into Sentrychan, Watch party. It gets the episodes ready before we start.\n\n" + ToBlob();
    }

    public static string Episodes(int first, int last) => last > first ? $"episodes {first} to {last}" : $"episode {first}";

    /// <summary>Finds an invitation anywhere in a pasted text. Null when there's none, or it makes no sense.</summary>
    public static PartyInvite? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || Blob().Match(text) is not { Success: true } found) return null;
        try
        {
            using var unpacked = new DeflateStream(new MemoryStream(Base64Url.DecodeFromChars(found.Groups[1].Value)), CompressionMode.Decompress);
            // It comes from somebody else: no more than an invitation can need is ever unpacked.
            var buffer = new byte[16 * 1024];
            var length = unpacked.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length == buffer.Length) return null;
            var invite = JsonSerializer.Deserialize<PartyInvite>(buffer.AsSpan(0, length), Json);
            return invite?.Checked();
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException) { return null; }
    }

    private PartyInvite? Checked()
    {
        if (PlanId.Length is < 8 or > 40 || Clean(Title, 200) is not { Length: > 0 } title) return null;
        if (PartyCode.Parse(Code) is not { IsDirect: false } code) return null;
        if (First is < 1 or > 5000 || Last < First || Last - First >= MostEpisodes || StartsAt.Year is < 2024 or > 2200) return null;
        return this with
        {
            Title = title, Host = Clean(Host, 24), Code = code.ToString(), MalId = Math.Max(0, MalId),
            Release = Clean(Release, 260) is { Length: > 0 } r ? r : null, StartsAt = StartsAt.ToUniversalTime(),
        };
    }

    private static string Clean(string? text, int max)
    {
        var s = new string([.. (text ?? "").Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return s.Length > max ? s[..max].TrimEnd() : s;
    }

    // Chats like to break long words over lines; the rest of it follows after nothing but a line break.
    [GeneratedRegex(@"SENTRYPLAN\.([A-Za-z0-9_-]{20,4000})")]
    private static partial Regex Blob();
}
