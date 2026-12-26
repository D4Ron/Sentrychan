using Avalonia.Threading;
using LibVLCSharp.Shared;
using Sentrychan.Core.Party;
using System;
using System.Threading.Tasks;

namespace Sentrychan.UI.Services;

/// <summary>The video of a watch party: does what the room's clock says and reports when it can't keep up.</summary>
public sealed class PartyPlayer : IDisposable
{
    private LibVLC? _vlc;
    private Media? _media;
    private System.IO.Stream? _stream;
    private MediaInput? _input;
    private Task? _ready;
    private bool _disposed, _wantsPlay;
    private double _lastAt = -1;
    private DateTime _lastMoved;
    private float _rate = 1;
    private double _length;
    private double? _jumpWhenOpen;

    public MediaPlayer? Player { get; private set; }
    public string? Source { get; private set; }
    public string? Problem { get; private set; }
    public double Position => Player is not { } p ? 0 : HasEnded ? Length : Math.Max(0, p.Time / 1000.0);
    /// <summary>In seconds, 0 while unknown. Kept once known: VLC forgets it at the end of the file.</summary>
    public double Length => Player is { Length: > 0 } p && Source != null ? _length = p.Length / 1000.0 : _length;
    public bool HasEnded => Player?.State == VLCState.Ended;

    /// <summary>The player exists now, or something about it changed.</summary>
    public event Action? Changed;

    private Task ReadyAsync() => _ready ??= CreateAsync();

    private async Task CreateAsync()
    {
        if (VideoSupport.Problem is { } problem) { Problem = problem; return; }
        try
        {
            var (vlc, player) = await Task.Run(() =>
            {
                var v = new LibVLC("--no-video-title-show", "--quiet", "--network-caching=1500");
                // Without this VLC keeps the keys pressed while the pointer is over the picture.
                return (v, new MediaPlayer(v) { EnableHardwareDecoding = true, EnableKeyInput = false, EnableMouseInput = false });
            });
            if (_disposed) { player.Dispose(); vlc.Dispose(); return; }
            (_vlc, Player) = (vlc, player);
            Changed?.Invoke(); // the page gives it its surface before anything plays
            player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => { Problem = "This video couldn't be played."; Changed?.Invoke(); });
        }
        catch (Exception ex) when (ex is VLCException or DllNotFoundException or TypeInitializationException)
        {
            Problem = VideoSupport.Explain(Sentrychan.Core.AppPaths.CurrentOs);
        }
    }

    /// <summary>What's playing comes from the host, not from this computer.</summary>
    public bool IsRemote => _stream != null || Source?.StartsWith("http", StringComparison.Ordinal) == true;

    /// <summary>Opens a file, an address or the host's copy, and waits at the first frame.</summary>
    public async Task OpenAsync(string source, System.IO.Stream? stream = null)
    {
        await ReadyAsync();
        if (Player == null || _vlc == null) { stream?.Dispose(); Changed?.Invoke(); return; }
        Close();
        Problem = null;
        Source = stream != null ? "the host's copy" : source;
        if (stream != null)
        {
            (_stream, _input) = (stream, new StreamMediaInput(stream));
            _media = new Media(_vlc, _input);
        }
        else _media = new Media(_vlc, new Uri(source));
        _media.AddOption(":start-paused");
        Player.Play(_media);
        (_wantsPlay, _lastAt) = (false, -1);
        Changed?.Invoke();
    }

    /// <summary>Follows the room. Returns whether the player has run dry.</summary>
    public bool Follow(PartyCorrection c)
    {
        if (Player == null || Source == null || Problem != null) return false;
        if (HasEnded)
        {
            // VLC is done with the file at its end; to go back it has to be opened again.
            if (_media == null || c.SeekTo is not { } back || back > Length - 2) return false;
            _jumpWhenOpen = back;
            Player.Stop();
            Player.Play(_media);
            return false;
        }
        if (_jumpWhenOpen is { } spot && Player.IsSeekable) { _jumpWhenOpen = null; Jump(spot); }
        if (c.SeekTo is { } to) Jump(to);
        if (c.Rate != _rate) Player.SetRate(_rate = c.Rate);
        if (c.Play && !Player.IsPlaying) Player.Play();
        else if (!c.Play && Player.IsPlaying) Player.SetPause(true);

        var at = Position;
        if (at != _lastAt || c.Play != _wantsPlay || c.SeekTo != null) (_lastAt, _lastMoved, _wantsPlay) = (at, DateTime.UtcNow, c.Play);
        return c.Play && DateTime.UtcNow - _lastMoved > TimeSpan.FromSeconds(1.8);
    }

    /// <summary>To a place in this copy, in seconds.</summary>
    public void Jump(double to)
    {
        if (Player != null && to >= 0 && (Length <= 0 || to < Length)) Player.Time = (long)(to * 1000);
    }

    public int Volume { set { if (Player != null) Player.Volume = value; } }
    public bool Mute { set { if (Player != null) Player.Mute = value; } }

    public void Close()
    {
        _stream?.Dispose(); // first: VLC may be waiting for a piece of it, and stopping waits for VLC
        if (Player is { } p && Source != null) try { p.Stop(); } catch (VLCException) { }
        (Source, _length, _jumpWhenOpen) = (null, 0, null);
        _media?.Dispose();
        _input?.Dispose();
        (_media, _input, _stream) = (null, null, null);
        if (Player != null && _rate != 1) Player.SetRate(_rate = 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        var (player, vlc) = (Player, _vlc);
        (Player, _vlc) = (null, null);
        // Freeing VLC joins its threads, which can take a moment.
        Task.Run(() => { player?.Dispose(); vlc?.Dispose(); });
    }
}
