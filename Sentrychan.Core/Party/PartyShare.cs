using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Sentrychan.Core.Party;

/// <summary>
/// The host's file, for guests who don't have the episode: where it can be fetched and how to open it.
/// Travels inside the room's sealed messages.
/// </summary>
public sealed record PartyOffer
{
    /// <summary>"address:port", the nearest first. The guest takes the first that answers: at home that's the
    /// house network, with a VPN in common it's that, otherwise the internet.</summary>
    public string[] At { get; init; } = [];
    public long Size { get; init; }
    public string Salt { get; init; } = "";

    /// <summary>The same file: only the ways to it may have changed.</summary>
    public bool IsSameFile(PartyOffer? other) => other != null && other.Salt == Salt && other.Size == Size;
}

/// <summary>
/// One shared file, cut in pieces that are each sealed with a key made from the room's secret. On its way
/// through the internet nobody can see what's being watched, or slip something else to the player.
/// </summary>
internal sealed class PartyShare
{
    public const int Piece = 512 * 1024;
    private const int Tag = 16;

    private readonly byte[] _key;
    public string Path { get; }
    public long Size { get; }
    public string Salt { get; }

    public PartyShare(PartyCode code, string path)
    {
        var salt = RandomNumberGenerator.GetBytes(16); // a new key for every file: a piece's number is its nonce
        (Path, Size, Salt, _key) = (path, new FileInfo(path).Length, Convert.ToHexString(salt).ToLowerInvariant(), code.FileKey(salt));
    }

    public async Task<byte[]?> SealAsync(long index, CancellationToken ct)
    {
        if (index < 0 || index >= Pieces(Size)) return null;
        var plain = new byte[Length(Size, index)];
        await using (var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous))
        {
            file.Position = index * Piece;
            await file.ReadExactlyAsync(plain, ct);
        }
        var sealed_ = new byte[plain.Length + Tag];
        using var aes = new AesGcm(_key, Tag);
        aes.Encrypt(Nonce(index), plain, sealed_.AsSpan(0, plain.Length), sealed_.AsSpan(plain.Length), Extra(Size));
        return sealed_;
    }

    public static byte[]? Open(byte[] key, long size, long index, byte[] sealed_)
    {
        if (sealed_.Length != Length(size, index) + Tag) return null;
        var plain = new byte[sealed_.Length - Tag];
        using var aes = new AesGcm(key, Tag);
        try { aes.Decrypt(Nonce(index), sealed_.AsSpan(0, plain.Length), sealed_.AsSpan(plain.Length), plain, Extra(size)); }
        catch (CryptographicException) { return null; }
        return plain;
    }

    public static long Pieces(long size) => (size + Piece - 1) / Piece;
    private static int Length(long size, long index) => (int)Math.Min(Piece, size - index * Piece);
    private static byte[] Nonce(long index) { var n = new byte[12]; BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), index); return n; }
    private static byte[] Extra(long size) { var e = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(e, size); return e; }
}

/// <summary>A guest's view of the host's file: reads like a file on disk, a few pieces ahead of the player.</summary>
public sealed class PartyShareStream : Stream
{
    private const int Ahead = 6, Behind = 2, MostWays = 12;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(40);

    private readonly HttpClient _http;
    private readonly PartyOffer _offer;
    private readonly byte[] _key;
    private readonly string _path;
    private readonly List<IPEndPoint> _ways;
    private readonly CancellationTokenSource _closed = new();
    private readonly Dictionary<long, Task<byte[]>> _pieces = [];
    private IPEndPoint _way;
    private long _position;

    private PartyShareStream(HttpClient http, PartyOffer offer, byte[] key, string path, List<IPEndPoint> ways, IPEndPoint way) =>
        (_http, _offer, _key, _path, _ways, _way) = (http, offer, key, path, ways, way);

    /// <summary>The address that's being used.</summary>
    public IPEndPoint Way => _way;

    /// <summary>Tries every way to the host at once. Null when none leads there.</summary>
    public static async Task<PartyShareStream?> ConnectAsync(PartyOffer offer, PartyCode code, ILogger logger, CancellationToken ct = default)
    {
        if (offer.Size <= 0 || offer.Salt.Length != 32 || !offer.Salt.All(char.IsAsciiHexDigit)) return null;
        var ways = offer.At.Take(MostWays).Select(a => IPEndPoint.TryParse(a, out var e) && e.Port > 0 ? e : null).OfType<IPEndPoint>().ToList();
        var key = code.FileKey(Convert.FromHexString(offer.Salt));
        var path = $"/share/{code.MediaToken}/{offer.Salt}/";
        // No proxy: these are addresses of a friend's computer, not websites.
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = Ahead + 1 })
            { Timeout = TimeSpan.FromSeconds(30) };
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        enough.CancelAfter(TimeSpan.FromSeconds(9));
        var tries = ways.Select((w, i) => TryAsync(w, i)).ToList();
        while (tries.Count > 0)
        {
            var done = await Task.WhenAny(tries);
            tries.Remove(done);
            if (await done is not ({ } way, { } first)) continue;
            enough.Cancel();
            logger.LogInformation("Playing the host's copy over {Kind}", PartyReach.IsPublic(way.Address) ? "the internet" : "a private network");
            var stream = new PartyShareStream(http, offer, key, path, ways, way);
            stream._pieces[0] = Task.FromResult(first);
            return stream;
        }
        http.Dispose();
        return null;

        async Task<(IPEndPoint?, byte[]?)> TryAsync(IPEndPoint way, int place)
        {
            try
            {
                // A small head start for the nearer ones: they're listed first because they're faster.
                await Task.Delay(place * 150, enough.Token);
                return PartyShare.Open(key, offer.Size, 0, await http.GetByteArrayAsync($"http://{way}{path}0", enough.Token)) is { } piece ? (way, piece) : default;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return default; }
        }
    }

    private Task<byte[]> PieceAsync(long index)
    {
        lock (_pieces)
        {
            if (_pieces.TryGetValue(index, out var have) && !have.IsFaulted && !have.IsCanceled) return have;
            return _pieces[index] = Task.Run(() => FetchAsync(index));
        }
    }

    private async Task<byte[]> FetchAsync(long index)
    {
        var until = DateTime.UtcNow + GiveUpAfter;
        for (var attempt = 0; ; attempt++)
        {
            var way = _way;
            try
            {
                if (PartyShare.Open(_key, _offer.Size, index, await _http.GetByteArrayAsync($"http://{way}{_path}{index}", _closed.Token)) is { } piece) return piece;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !_closed.IsCancellationRequested)) { }
            _closed.Token.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > until) throw new IOException("The host's copy can't be reached any more.");
            // Another way may still work: the VPN went off, the laptop changed networks.
            if (attempt > 0 && way.Equals(_way)) _way = _ways[(_ways.IndexOf(way) + 1) % _ways.Count];
            await Task.Delay(Math.Min(300 * (attempt + 1), 2000), _closed.Token);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || _position >= _offer.Size) return 0;
        var index = _position / PartyShare.Piece;
        var piece = PieceAsync(index).GetAwaiter().GetResult();
        lock (_pieces)
        {
            foreach (var old in _pieces.Keys.Where(k => k != 0 && (k < index - Behind || k > index + Ahead)).ToList()) _pieces.Remove(old);
        }
        for (var next = index + 1; next <= index + Ahead && next < PartyShare.Pieces(_offer.Size); next++) _ = PieceAsync(next).ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        var from = (int)(_position % PartyShare.Piece);
        var n = Math.Min(buffer.Length, piece.Length - from);
        piece.AsSpan(from, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _offer.Size;
    public override long Position { get => _position; set => _position = Math.Clamp(value, 0, _offer.Size); }
    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => _offer.Size + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed.IsCancellationRequested) { _closed.Cancel(); _http.Dispose(); }
        base.Dispose(disposing);
    }
}
