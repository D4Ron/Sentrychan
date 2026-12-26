using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Sentrychan.Core.Party;

/// <summary>
/// What a friend pastes to get in: "SENTRY-7KQ2M-9XWPD" for an online room, a longer one that also
/// carries the host's address for a direct room. Everything a room needs comes from it: its name on
/// the relay and the key its messages are sealed with, so whoever runs the relay reads neither.
/// </summary>
public sealed class PartyCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // Crockford: no I, L, O, U to misread
    private const int SecretBytes = 6;
    private const int OnlineLength = 10, DirectLength = 20;

    private readonly byte[] _secret;

    /// <summary>The host's address, for a room on the same network or a VPN. Null for an online room.</summary>
    public IPEndPoint? Address { get; }
    public bool IsDirect => Address != null;

    private PartyCode(byte[] secret, IPEndPoint? address) { _secret = secret; Address = address; }

    public static PartyCode NewOnline() => new(RandomNumberGenerator.GetBytes(SecretBytes), null);
    public static PartyCode NewDirect(IPEndPoint address) => new(RandomNumberGenerator.GetBytes(SecretBytes), address);

    /// <summary>The same room, reached at another of the host's addresses.</summary>
    public PartyCode At(IPEndPoint address) => new(_secret, address);

    public string RoomId => Derive("room");
    /// <summary>Path of the host's file in a direct room. Its own value: knowing the room's name isn't enough.</summary>
    public string MediaToken => Derive("media");

    internal byte[] Key => HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, 32, info: "sentry-party-key"u8.ToArray());

    /// <summary>The key a shared file is sealed with; the salt is new for every file.</summary>
    internal byte[] FileKey(byte[] salt) => HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, 32, salt, "sentry-party-file"u8.ToArray());

    private string Derive(string purpose) =>
        Convert.ToHexString(HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, 16, info: Encoding.ASCII.GetBytes("sentry-party-" + purpose))).ToLowerInvariant();

    public override string ToString()
    {
        var bytes = Address is { } a
            ? [.. a.Address.MapToIPv4().GetAddressBytes(), (byte)(a.Port >> 8), (byte)a.Port, .. _secret]
            : _secret;
        var text = Encode(bytes);
        return "SENTRY-" + string.Join('-', text.Chunk(5).Select(c => new string(c)));
    }

    /// <summary>Forgiving: case, spaces, dashes, a sentence around it and look-alike letters don't matter.</summary>
    public static PartyCode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var upper = text.ToUpperInvariant();
        var at = upper.LastIndexOf("SENTRY-", StringComparison.Ordinal);
        if (at >= 0) upper = upper[(at + 7)..];
        var clean = new StringBuilder();
        foreach (var c in upper)
        {
            if (c is '-' || (at < 0 && char.IsWhiteSpace(c))) continue;
            var fixedUp = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
            if (!Alphabet.Contains(fixedUp)) { if (at >= 0) break; return null; }
            clean.Append(fixedUp);
        }
        if (Decode(clean.ToString()) is not { } bytes) return null;
        if (bytes.Length == SecretBytes) return new PartyCode(bytes, null);
        var port = (bytes[4] << 8) | bytes[5];
        return port == 0 ? null : new PartyCode(bytes[6..], new IPEndPoint(new IPAddress(bytes[..4]), port));
    }

    private static string Encode(byte[] bytes)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    private static byte[]? Decode(string text)
    {
        if (text.Length is not (OnlineLength or DirectLength)) return null;
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c); bits += 5;
            if (bits < 8) continue;
            bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8;
            buffer &= (1 << bits) - 1;
        }
        return bytes.Count == (text.Length == OnlineLength ? SecretBytes : 6 + SecretBytes) ? [.. bytes] : null;
    }
}
