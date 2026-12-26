using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using Sentrychan.Core.Party;
using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One of the evening's loud moments, as the end card lists it.</summary>
public sealed record PartyMomentVm(string At, string Reaction, string Count);

/// <summary>
/// What makes a room an evening: chat over the picture, one episode after another, a copy that
/// runs differently from the host's, subtitles of one's own, and passing the room on.
/// </summary>
public sealed partial class PartyViewModel
{
    /// <summary>Long enough for a refill, short enough that nobody wanders off.</summary>
    private const double BreakSeconds = 30;

    public ReactiveCommand<string, Unit> ShiftCommand { get; }
    public ReactiveCommand<PartySeatVm, Unit> MakeHostCommand { get; }
    public ReactiveCommand<Unit, Unit> HoldCommand { get; }
    public ReactiveCommand<Unit, Unit> EndForAllCommand { get; }

    // ── Where the picture may be ───────────────────────────────────

    private bool _isHere, _isAway;
    /// <summary>The page is the one on screen. The video, and what floats on it, are windows of their own and wouldn't go with it.</summary>
    private bool IsHere { get => _isHere; set { if (_isHere == value) return; _isHere = value; RaisePlayer(); } }
    /// <summary>The whole app is out of sight, in the tray.</summary>
    public bool IsAway { get => _isAway; set { if (_isAway == value) return; _isAway = value; RaisePlayer(); } }

    /// <summary>The remote under the screen. In full screen it floats over the picture instead, while there is one.</summary>
    public bool ShowBar => IsNotCinema || !ShowVideo;

    // ── Talk over the picture ──────────────────────────────────────

    /// <summary>The last few lines, for full screen. Each hangs there for a few seconds.</summary>
    public ObservableCollection<PartyLineVm> Floating { get; } = [];
    /// <summary>Who shouted what: it flies over the picture.</summary>
    public event Action<string, string>? Shouted;
    private readonly List<(double At, string Text)> _shouts = [];

    private void OnShout(PartySession room, PartyMember who, string text)
    {
        if (_room != room) return;
        Seats.FirstOrDefault(s => s.Id == who.Id)?.Shout(text);
        Shouted?.Invoke(who.Name, text);
        if (room.Phase == PartyPhase.Watching && !room.IsOver && _shouts.Count < 5000) _shouts.Add((room.Position, text));
    }

    /// <summary>What to send a friend. In the private mode only the code: the title is nobody's business.</summary>
    private string InviteMessage => _room?.Media is { } m && !_isPrivate ? $"Watch {m.Label} with me on Sentrychan. The code: {InviteText}" : InviteText;

    // ── From one episode to the next ───────────────────────────────

    public bool IsOver => _room?.IsOver == true;
    public bool ShowOver => IsOver && IsWatching;
    public ObservableCollection<PartyMomentVm> Moments { get; } = [];
    public bool ShowMoments => Moments.Count > 0 && (ShowOver || ShowLobby);

    private double? StartsIn => _room?.StartsIn;
    public bool StartsByItself => IsHost && StartsIn != null;
    public string LobbyHint => StartsIn switch
    {
        null when _plan != null && !IsHost => $"Planned for {_plan.StartsAt.ToLocalTime():HH:mm}.",
        null => "Not started yet. The host counts everyone down.",
        > 0 when _plan != null => $"Starts at {_plan.StartsAt.ToLocalTime():HH:mm}, in {Clock(Math.Ceiling(StartsIn.Value))}.",
        > 0 => $"Starts by itself in {Clock(Math.Ceiling(StartsIn.Value))}.",
        _ when IsHost && Seats.Count < 2 => "It's time, but nobody else is here yet. It starts once somebody comes.",
        _ => "Waiting for " + string.Join(" and ", _room!.Members.Where(m => !m.HasVideo).Select(m => m.IsMe ? "you" : m.Name).DefaultIfEmpty("the host")) + " to get the episode.",
    };

    private bool _autoNext = true;
    /// <summary>Host: go on to the next episode after a break, if it's here.</summary>
    public bool AutoNext
    {
        get => _autoNext;
        set
        {
            if (_autoNext == value) return;
            this.RaiseAndSetIfChanged(ref _autoNext, value);
            _ = KeepAsync(value);

            async Task KeepAsync(bool on)
            {
                try
                {
                    await using var db = await _dbFactory.CreateDbContextAsync();
                    await SaveAsync(db, (NextKey, on ? "true" : "false"));
                }
                catch (Exception ex) { _log.LogDebug(ex, "Party setting not saved"); }
            }
        }
    }

    private async Task FinishAsync(PartySession room, double length)
    {
        await room.FinishAsync(length);
        if (EndsWith(room.Media?.Episode ?? 0) || !AutoNext || room.Media is not { Episode: > 0 } media) return;
        // Only what's here: a break before an episode nobody has yet would end in nothing.
        if (await FindAsync(media.MalId, media.Title, media.Episode + 1) == null) return;
        if (_room == room && room.IsOver) await ChangeToAsync(media.Title, media.MalId, media.Episode + 1, BreakSeconds);
    }

    // ── Who runs it ────────────────────────────────────────────────

    private bool _wasHost, _wasOver, _wasCounting;
    public bool CanEndForAll => _room is { IsHost: true } r && !r.Code.IsDirect && Seats.Count > 1;

    private void NoticeChanges(PartySession r)
    {
        if (r.IsHost != _wasHost) { _wasHost = r.IsHost; _ = OnCrownAsync(r); }

        var counting = r.Phase == PartyPhase.Countdown;
        if (counting && !_wasCounting)
        {
            _shouts.Clear();
            Moments.Clear();
        }
        _wasCounting = counting;

        if (r.IsOver && !_wasOver)
        {
            if (HasVideo) WatchTracker.Report(_myEntry, r.Media?.Episode ?? 0, Player.Length, Player.Length, true);
            Moments.Clear();
            foreach (var m in PartyMoments.Loudest(_shouts)) Moments.Add(new(Clock(m.At), m.Reaction, $"× {m.Count}"));
        }
        _wasOver = r.IsOver;
    }

    /// <summary>The room was handed to us, or we handed it on.</summary>
    private async Task OnCrownAsync(PartySession r)
    {
        try
        {
            if (!r.IsHost)
            {
                if (_announced && _account != null) { _announced = false; await _account.ClosePartyAsync(); }
                return;
            }
            _myFile = Player.Source is { } s && File.Exists(s) ? s : null;
            if (_account is not { IsSignedIn: true } || _isPrivate || r.Media is not { } m) return;
            await using var db = await _dbFactory.CreateDbContextAsync();
            if (await db.Series.AnyAsync(x => x.IsCensored && (m.MalId > 0 ? x.MalId == m.MalId : x.Title == m.Title))) return;
            _announced = await _account.AnnouncePartyAsync(r.Code.ToString(), m.Title, m.MalId, m.Episode);
        }
        catch (Exception ex) { _log.LogWarning(ex, "The party changed hands, but friends weren't told"); }
    }

    // ── My copy ────────────────────────────────────────────────────

    private double _shift;
    /// <summary>Seconds my copy is behind the host's for the same picture.</summary>
    public double Shift
    {
        get => _shift;
        set
        {
            _shift = Math.Round(Math.Clamp(value, -600, 600), 1);
            foreach (var name in new[] { nameof(Shift), nameof(ShiftText) }) this.RaisePropertyChanged(name);
            if (_room is { Phase: PartyPhase.Watching, IsOver: false } r) Player.Jump(r.Position + _shift);
        }
    }

    /// <summary>The host's copy is what the room goes by, and playing theirs over the network needs no shifting.</summary>
    public bool CanShift => InRoom && !IsHost && HasVideo && !Player.IsRemote;
    public string ShiftText => Shift == 0 ? "in step" : $"{(Shift > 0 ? "+" : "−")}{Math.Abs(Shift):0.0} s";
    public string ShiftHint
    {
        get
        {
            var (mine, host) = (_room?.Me.Length ?? 0, _room?.Members.FirstOrDefault(m => m.IsHost)?.Length ?? 0);
            var gap = mine - host;
            return mine <= 0 || host <= 0 || Math.Abs(gap) < 2
                ? "Do the others laugh before you, or after?"
                : $"Your copy is {Clock(Math.Abs(gap))} {(gap > 0 ? "longer" : "shorter")} than the host's, so it's probably another release. Do the others laugh before you, or after?";
        }
    }

    private bool _isMuted;
    public bool IsMuted { get => _isMuted; set { this.RaiseAndSetIfChanged(ref _isMuted, value); Player.Mute = value; } }

    public ObservableCollection<TrackOption> AudioTracks { get; } = [];
    public ObservableCollection<TrackOption> SubtitleTracks { get; } = [];
    private (int Audio, int Subtitles) _tracksSeen;
    private string? _audioWanted, _subtitlesWanted; // by name: the next episode numbers its tracks anew

    private TrackOption? _audioTrack, _subtitleTrack;
    public TrackOption? AudioTrack
    {
        get => _audioTrack;
        set
        {
            this.RaiseAndSetIfChanged(ref _audioTrack, value);
            if (value == null || Player.Player is not { } p) return;
            _audioWanted = value.Name;
            if (p.AudioTrack != value.Id) p.SetAudioTrack(value.Id);
        }
    }

    public TrackOption? SubtitleTrack
    {
        get => _subtitleTrack;
        set
        {
            this.RaiseAndSetIfChanged(ref _subtitleTrack, value);
            if (value == null || Player.Player is not { } p) return;
            _subtitlesWanted = value.Name;
            if (p.Spu != value.Id) p.SetSpu(value.Id);
        }
    }

    /// <summary>VLC finds tracks as it reads, so this looks again until their number stays the same.</summary>
    private void LoadTracks()
    {
        if (Player.Player is not { } p) return;
        var now = (p.AudioTrackCount, p.SpuCount);
        if (now == _tracksSeen) return;
        _tracksSeen = now;

        AudioTracks.Clear();
        foreach (var t in p.AudioTrackDescription.Where(t => t.Id >= 0)) AudioTracks.Add(new(t.Id, t.Name));
        SubtitleTracks.Clear();
        foreach (var t in p.SpuDescription) SubtitleTracks.Add(new(t.Id, t.Id < 0 ? "Off" : t.Name));

        if (AudioTracks.FirstOrDefault(t => t.Name == _audioWanted) is { } a) AudioTrack = a;
        else { _audioTrack = AudioTracks.FirstOrDefault(t => t.Id == p.AudioTrack); this.RaisePropertyChanged(nameof(AudioTrack)); }
        if (SubtitleTracks.FirstOrDefault(t => t.Name == _subtitlesWanted) is { } s) SubtitleTrack = s;
        else { _subtitleTrack = SubtitleTracks.FirstOrDefault(t => t.Id == p.Spu); this.RaisePropertyChanged(nameof(SubtitleTrack)); }
    }

    public void CycleSubtitles()
    {
        if (SubtitleTracks.Count > 0) SubtitleTrack = SubtitleTracks[((SubtitleTrack == null ? -1 : SubtitleTracks.IndexOf(SubtitleTrack)) + 1) % SubtitleTracks.Count];
    }
}
