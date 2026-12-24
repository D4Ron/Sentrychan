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
    private Task? _ready;
    private bool _disposed, _wantsPlay;
    private double _lastAt = -1;
    private DateTime _lastMoved;
    private float _rate = 1;

    public MediaPlayer? Player { get; private set; }
    public string? Source { get; private set; }
    public string? Problem { get; private set; }
    public double Position => Player is { } p ? Math.Max(0, p.Time / 1000.0) : 0;
    public double Length => Player is { } p ? Math.Max(0, p.Length / 1000.0) : 0;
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

    /// <summary>Opens a file or address and waits at the first frame.</summary>
    public async Task OpenAsync(string source)
    {
        await ReadyAsync();
        if (Player == null || _vlc == null) { Changed?.Invoke(); return; }
        Close();
        Problem = null;
        Source = source;
        _media = new Media(_vlc, new Uri(source));
        _media.AddOption(":start-paused");
        Player.Play(_media);
        (_wantsPlay, _lastAt) = (false, -1);
        Changed?.Invoke();
    }

    /// <summary>Follows the room. Returns whether the player has run dry.</summary>
    public bool Follow(PartyCorrection c)
    {
        if (Player == null || Source == null || Problem != null || HasEnded) return false;
        if (c.SeekTo is { } to && (Length <= 0 || to < Length)) Player.Time = (long)(to * 1000);
        if (c.Rate != _rate) Player.SetRate(_rate = c.Rate);
        if (c.Play && !Player.IsPlaying) Player.Play();
        else if (!c.Play && Player.IsPlaying) Player.SetPause(true);

        var at = Position;
        if (at != _lastAt || c.Play != _wantsPlay || c.SeekTo != null) (_lastAt, _lastMoved, _wantsPlay) = (at, DateTime.UtcNow, c.Play);
        return c.Play && DateTime.UtcNow - _lastMoved > TimeSpan.FromSeconds(1.8);
    }

    public int Volume { set { if (Player != null) Player.Volume = value; } }

    public void Close()
    {
        if (Player is { } p && Source != null) try { p.Stop(); } catch (VLCException) { }
        Source = null;
        _media?.Dispose();
        _media = null;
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
