using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sentrychan.Core.Party;

public enum PartyMessageType
{
    /// <summary>Just arrived: everyone answers with who they are, the host also with what's on.</summary>
    Hello,
    /// <summary>Still here, and how I am.</summary>
    Here,
    /// <summary>From the host: what's on, where it is, whether it runs.</summary>
    State,
    /// <summary>From a guest to the host: please play, pause or jump.</summary>
    Control,
    Chat,
    React,
    Bye,
    Kick,
    /// <summary>From the host: someone else is the host from now on.</summary>
    Crown,
}

/// <summary>What a room watches. Enough for a guest's app to find its own copy.</summary>
public sealed record PartyMedia
{
    public string Title { get; init; } = "";
    public int MalId { get; init; }
    public int Episode { get; init; }
    public string? FileName { get; init; }
    /// <summary>The host lets guests play its copy (direct rooms only).</summary>
    public bool Shared { get; init; }

    [JsonIgnore] public string Label => Episode > 0 ? $"{Title}, episode {Episode}" : Title;
}

public sealed record PartyMessage
{
    public const int CurrentVersion = 1;

    public int V { get; init; } = CurrentVersion;
    public PartyMessageType Type { get; init; }
    public string From { get; init; } = "";
    public string? To { get; init; }
    public string? Name { get; init; }
    public string? Text { get; init; }
    public bool Host { get; init; }
    public bool Ready { get; init; }
    public bool HasVideo { get; init; }
    public bool Stalled { get; init; }
    public PartyMedia? Media { get; init; }
    public bool Started { get; init; }
    public bool Playing { get; init; }
    public bool Waiting { get; init; }
    public bool Shared { get; init; }
    public double Position { get; init; }
    /// <summary>Seconds until playback starts, while everyone counts down.</summary>
    public double Countdown { get; init; }
    /// <summary>The episode is through.</summary>
    public bool Over { get; init; }
    /// <summary>Seconds until the room starts by itself. Null when somebody has to start it.</summary>
    public double? StartsIn { get; init; }
    /// <summary>From the host: its copy can be watched, and where.</summary>
    public PartyOffer? Offer { get; init; }
    /// <summary>How long the sender's copy runs, in seconds. Another release can have a longer opening card.</summary>
    public double Length { get; init; }
}

/// <summary>Seals messages with the room's key. A relay, or a stranger who guesses a room's name, gets noise.</summary>
internal sealed class PartyCipher(byte[] key)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Seal(PartyMessage message)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var sealed_ = new byte[12 + 16 + plain.Length];
        RandomNumberGenerator.Fill(sealed_.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(sealed_.AsSpan(0, 12), plain, sealed_.AsSpan(28), sealed_.AsSpan(12, 16));
        return Convert.ToBase64String(sealed_);
    }

    /// <summary>Null when it wasn't written with this room's key, or isn't one of ours.</summary>
    public PartyMessage? Open(string text)
    {
        try
        {
            var bytes = Convert.FromBase64String(text);
            if (bytes.Length < 28) return null;
            var plain = new byte[bytes.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain);
            return JsonSerializer.Deserialize<PartyMessage>(plain, Json);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException) { return null; }
    }
}
