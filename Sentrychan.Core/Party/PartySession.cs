namespace Sentrychan.Core.Party;

public enum PartyPhase { Lobby, Countdown, Watching, Closed }

public sealed class PartyMember
{
    public required string Id { get; init; }
    public string Name { get; internal set; } = "";
    public bool IsMe { get; init; }
    public bool IsHost { get; internal set; }
    public bool IsReady { get; internal set; }
    /// <summary>Has something to play: their own copy, or the host's.</summary>
    public bool HasVideo { get; internal set; }
    /// <summary>Their player has run dry; the room can wait for them.</summary>
    public bool IsStalled { get; internal set; }
    internal DateTimeOffset LastHeard;
    internal DateTimeOffset StalledSince;
}

/// <summary>What the player should do right now to be where the room is. Rate 1 is normal speed.</summary>
public readonly record struct PartyCorrection(bool Play, double? SeekTo, float Rate);

/// <summary>
/// One room. The host's clock says where the video is; every player, the host's too, follows it.
/// Nobody's player is the clock, so a stutter on one computer can't drag the others around.
/// </summary>
public sealed class PartySession : IAsyncDisposable
{
    public static readonly TimeSpan Beat = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan GoneAfter = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan HostGoneAfter = TimeSpan.FromSeconds(45);
    /// <summary>Someone whose connection is hopeless doesn't stop everybody else for good.</summary>
    private static readonly TimeSpan WaitAtMost = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SeekPause = TimeSpan.FromSeconds(5);
    public const double CountdownSeconds = 3.5;
    private const int MaxText = 400;

    private readonly IPartyTransport _line;
    private readonly PartyCipher _cipher;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, PartyMember> _members = [];
    private readonly PartyMember _me;
    private ITimer? _timer;
    private string? _hostId;
    private DateTimeOffset _hostHeard;

    // The clock: at _anchorTime the video was at _anchor.
    private double _anchor;
    private DateTimeOffset _anchorTime;
    private DateTimeOffset _startsAt;
    private DateTimeOffset _lastSeek = DateTimeOffset.MinValue;

    /// <summary>Something about the room or its people changed. Raised on any thread.</summary>
    public event Action? Changed;
    public event Action<PartyMember, string>? Said;
    public event Action<PartyMember, string>? Reacted;
    /// <summary>A line about the room itself: who came, who left.</summary>
    public event Action<string>? Noted;
    /// <summary>The room is over for us, and why.</summary>
    public event Action<string>? Ended;

    public PartyCode Code { get; }
    public bool IsHost => _me.IsHost;
    public PartyMember Me => _me;
    public PartyPhase Phase { get; private set; } = PartyPhase.Lobby;
    public PartyMedia? Media { get; private set; }
    public bool IsPlaying { get; private set; }
    /// <summary>Paused by itself until everyone's player has caught up.</summary>
    public bool IsWaiting { get; private set; }
    public bool AnyoneControls { get; private set; }
    public bool CanControl => IsHost || AnyoneControls;
    public bool IsLineUp { get; private set; } = true;
    public string? HostName { get { lock (_gate) return _members.Values.FirstOrDefault(m => m.IsHost)?.Name; } }
    public List<PartyMember> Members { get { lock (_gate) return [.. _members.Values.OrderByDescending(m => m.IsHost).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)]; } }

    public PartySession(IPartyTransport line, PartyCode code, string name, bool host, PartyMedia? media = null, TimeProvider? time = null)
    {
        _line = line;
        Code = code;
        _cipher = new PartyCipher(code.Key);
        _time = time ?? TimeProvider.System;
        _me = new PartyMember { Id = Guid.NewGuid().ToString("N")[..12], Name = Clean(name, 24) is { Length: > 0 } n ? n : "Guest", IsMe = true, IsHost = host, LastHeard = Now };
        _members[_me.Id] = _me;
        if (host) { _hostId = _me.Id; Media = media; }
        _hostHeard = Now;
        _line.Received += OnReceived;
        _line.ConnectionChanged += OnLine;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    public async Task OpenAsync(CancellationToken ct = default)
    {
        await _line.ConnectAsync(ct);
        await SendAsync(PartyMessageType.Hello);
        if (IsHost) await SendStateAsync();
        _timer = _time.CreateTimer(_ => Tick(), null, Beat, Beat);
    }

    // ── What people do ─────────────────────────────────────────────

    public async Task SayAsync(string text)
    {
        text = Clean(text, MaxText);
        if (text.Length == 0) return;
        Said?.Invoke(_me, text);
        await SendAsync(PartyMessageType.Chat, m => m with { Text = text });
    }

    public async Task ReactAsync(string reaction)
    {
        reaction = Clean(reaction, 12);
        if (reaction.Length == 0) return;
        Reacted?.Invoke(_me, reaction);
        await SendAsync(PartyMessageType.React, m => m with { Text = reaction });
    }

    /// <summary>How we are: ready to start, something to play, the player running dry.</summary>
    public async Task ReportAsync(bool? ready = null, bool? hasVideo = null, bool? stalled = null)
    {
        bool changed;
        lock (_gate)
        {
            var (r, v, s) = (_me.IsReady, _me.HasVideo, _me.IsStalled);
            _me.IsReady = ready ?? r; _me.HasVideo = hasVideo ?? v;
            SetStalled(_me, stalled ?? s);
            changed = (r, v, s) != (_me.IsReady, _me.HasVideo, _me.IsStalled);
        }
        if (!changed) return;
        await SendAsync(PartyMessageType.Here);
        await WaitForStragglersAsync();
        Changed?.Invoke();
    }

    /// <summary>Host: counts everyone down and starts.</summary>
    public Task StartAsync() => HostAsync(() =>
    {
        _startsAt = Now + TimeSpan.FromSeconds(CountdownSeconds);
        (_anchor, _anchorTime, IsPlaying, IsWaiting, Phase) = (0, _startsAt, true, false, PartyPhase.Countdown);
    });

    /// <summary>Host: puts something else on. Everyone is back in the lobby until it starts.</summary>
    public Task ChangeMediaAsync(PartyMedia media) => HostAsync(() =>
    {
        (Media, Phase, IsPlaying, IsWaiting, _anchor) = (media, PartyPhase.Lobby, false, false, 0);
        foreach (var m in _members.Values) m.IsReady = false;
    });

    public Task SetAnyoneControlsAsync(bool on) => HostAsync(() => AnyoneControls = on);

    public Task PlayAsync() => ControlAsync("play", Position);
    public Task PauseAsync() => ControlAsync("pause", Position);
    public Task SeekAsync(double seconds) => ControlAsync("seek", Math.Max(0, seconds));

    private Task ControlAsync(string what, double position)
    {
        if (!CanControl || Phase != PartyPhase.Watching) return Task.CompletedTask;
        return IsHost
            ? HostAsync(() => Apply(what, position))
            : SendAsync(PartyMessageType.Control, m => m with { Text = what, Position = position });
    }

    private void Apply(string what, double position)
    {
        if (Phase != PartyPhase.Watching || double.IsNaN(position) || position < 0) return;
        (_anchor, _anchorTime) = (position, Now);
        if (what == "play") IsPlaying = true;
        else if (what == "pause") IsPlaying = false;
    }

    public async Task KickAsync(string memberId)
    {
        if (!IsHost || memberId == _me.Id) return;
        await SendAsync(PartyMessageType.Kick, m => m with { To = memberId });
        Remove(memberId, "was shown the door");
    }

    private async Task HostAsync(Action change)
    {
        if (!IsHost || Phase == PartyPhase.Closed) return;
        lock (_gate) change();
        Changed?.Invoke();
        await SendStateAsync();
    }

    // ── The clock ──────────────────────────────────────────────────

    /// <summary>Where the video should be right now, in seconds.</summary>
    public double Position
    {
        get
        {
            lock (_gate)
            {
                if (Phase == PartyPhase.Lobby) return 0;
                return IsPlaying && !IsWaiting ? _anchor + Math.Max(0, (Now - _anchorTime).TotalSeconds) : _anchor;
            }
        }
    }

    public double CountdownLeft => Phase == PartyPhase.Countdown ? Math.Max(0, (_startsAt - Now).TotalSeconds) : 0;

    /// <summary>
    /// Compares a player with the clock. Small gaps are closed by playing a touch faster or slower,
    /// which nobody hears; only a big one jumps, and not again until the player had time to follow.
    /// </summary>
    public PartyCorrection Correct(double at)
    {
        MoveOn();
        if (Phase != PartyPhase.Watching) return new(false, null, 1);
        var play = IsPlaying && !IsWaiting;
        var target = Position;
        var gap = at - target;
        if (Math.Abs(gap) > (play ? 1.5 : 0.7))
        {
            if (Now - _lastSeek < SeekPause) return new(play, null, 1);
            _lastSeek = Now;
            return new(play, target, 1);
        }
        return new(play, null, !play || Math.Abs(gap) < 0.25 ? 1f : gap > 0 ? 0.95f : 1.05f);
    }

    /// <summary>Someone jumped on purpose: follow at once instead of waiting out the last jump.</summary>
    private void FollowAtOnce() => _lastSeek = DateTimeOffset.MinValue;

    private void MoveOn()
    {
        lock (_gate)
        {
            if (Phase != PartyPhase.Countdown || Now < _startsAt) return;
            Phase = PartyPhase.Watching;
        }
        Changed?.Invoke();
    }

    // ── The line ───────────────────────────────────────────────────

    private Task SendAsync(PartyMessageType type, Func<PartyMessage, PartyMessage>? with = null)
    {
        PartyMessage message;
        lock (_gate)
            message = new PartyMessage { Type = type, From = _me.Id, Name = _me.Name, Host = _me.IsHost, Ready = _me.IsReady, HasVideo = _me.HasVideo, Stalled = _me.IsStalled };
        return _line.SendAsync(_cipher.Seal(with?.Invoke(message) ?? message));
    }

    private Task SendStateAsync() => SendAsync(PartyMessageType.State, m => m with
    {
        Media = Media, Started = Phase != PartyPhase.Lobby, Playing = IsPlaying, Waiting = IsWaiting,
        Shared = AnyoneControls, Position = Position, Countdown = CountdownLeft,
    });

    private void OnLine(bool up)
    {
        IsLineUp = up;
        if (up) { _hostHeard = Now; _ = SendAsync(PartyMessageType.Hello); }
        Changed?.Invoke();
    }

    private void OnReceived(string text)
    {
        if (Phase == PartyPhase.Closed || _cipher.Open(text) is not { } m || m.From.Length == 0 || m.From == _me.Id) return;
        if (m.V > PartyMessage.CurrentVersion) { End("Someone here uses a newer Sentrychan. Update to join them."); return; }

        switch (m.Type)
        {
            case PartyMessageType.Bye:
                if (m.From == _hostId) End($"{Clean(m.Name, 24)} ended the party.");
                else Remove(m.From, "left");
                return;
            case PartyMessageType.Kick when m.From == _hostId:
                if (m.To == _me.Id) End("The host asked you to leave.");
                else if (m.To != null) Remove(m.To, "was shown the door");
                return;
        }

        var (member, isNew) = Hear(m);
        switch (m.Type)
        {
            case PartyMessageType.Hello:
                _ = SendAsync(PartyMessageType.Here);
                if (IsHost) _ = SendStateAsync();
                break;
            case PartyMessageType.State when m.From == _hostId: Follow(m); break;
            case PartyMessageType.Control when IsHost && AnyoneControls && m.Text != null: _ = HostAsync(() => Apply(m.Text, m.Position)); break;
            case PartyMessageType.Chat when Clean(m.Text, MaxText) is { Length: > 0 } said: Said?.Invoke(member, said); break;
            case PartyMessageType.React when Clean(m.Text, 12) is { Length: > 0 } reaction: Reacted?.Invoke(member, reaction); break;
        }
        if (isNew) Noted?.Invoke($"{member.Name} is here");
        _ = WaitForStragglersAsync();
        Changed?.Invoke();
    }

    private (PartyMember Member, bool IsNew) Hear(PartyMessage m)
    {
        lock (_gate)
        {
            var isNew = !_members.TryGetValue(m.From, out var member);
            member ??= _members[m.From] = new PartyMember { Id = m.From };
            // The first host heard stays the host: a guest can't take the room over by saying so.
            if (m.Host && _hostId == null) _hostId = m.From;
            member.IsHost = m.From == _hostId;
            if (member.IsHost) _hostHeard = Now;
            member.Name = Clean(m.Name, 24) is { Length: > 0 } n ? n : "Guest";
            (member.IsReady, member.HasVideo, member.LastHeard) = (m.Ready, m.HasVideo, Now);
            SetStalled(member, m.Stalled);
            return (member, isNew);
        }
    }

    private void SetStalled(PartyMember member, bool stalled)
    {
        if (stalled && !member.IsStalled) member.StalledSince = Now;
        member.IsStalled = stalled;
    }

    /// <summary>Takes over what the host says. Its clock starts from when the message arrived.</summary>
    private void Follow(PartyMessage m)
    {
        lock (_gate)
        {
            if (m.Media != Media) { Media = m.Media; _me.IsReady = false; _me.HasVideo = false; }
            var before = Phase == PartyPhase.Watching ? (IsPlaying && !IsWaiting ? _anchor + (Now - _anchorTime).TotalSeconds : _anchor) : -1;
            (AnyoneControls, IsPlaying, IsWaiting, _anchor, _anchorTime) = (m.Shared, m.Playing, m.Waiting, Math.Max(0, m.Position), Now);
            if (!m.Started) Phase = PartyPhase.Lobby;
            else if (m.Countdown > 0) { Phase = PartyPhase.Countdown; _startsAt = _anchorTime = Now + TimeSpan.FromSeconds(Math.Min(m.Countdown, 10)); }
            else Phase = PartyPhase.Watching;
            if (before >= 0 && Math.Abs(before - _anchor) > 1.5) FollowAtOnce();
        }
    }

    /// <summary>Host: holds the video while someone's player has run dry, and lets go when it's back.</summary>
    private async Task WaitForStragglersAsync()
    {
        if (!IsHost) return;
        lock (_gate)
        {
            if (Phase != PartyPhase.Watching) return;
            var wait = _members.Values.Any(m => m is { IsStalled: true, HasVideo: true } && Now - m.StalledSince < WaitAtMost);
            if (wait == IsWaiting) return;
            _anchor = IsPlaying && !IsWaiting ? _anchor + (Now - _anchorTime).TotalSeconds : _anchor;
            (_anchorTime, IsWaiting) = (Now, wait);
        }
        await SendStateAsync();
        Changed?.Invoke();
    }

    private void Tick()
    {
        if (Phase == PartyPhase.Closed) return;
        MoveOn();
        _ = SendAsync(PartyMessageType.Here);
        if (IsHost) { _ = SendStateAsync(); _ = WaitForStragglersAsync(); }
        else if (Now - _hostHeard > HostGoneAfter) { End("The host has gone quiet."); return; }

        List<string> gone;
        lock (_gate) gone = [.. _members.Values.Where(m => !m.IsMe && Now - m.LastHeard > (m.IsHost ? HostGoneAfter : GoneAfter)).Select(m => m.Id)];
        foreach (var id in gone) Remove(id, "lost the connection");
        if (gone.Count > 0) Changed?.Invoke();
    }

    private void Remove(string id, string how)
    {
        PartyMember? member;
        lock (_gate) if (!_members.Remove(id, out member)) return;
        Noted?.Invoke($"{member.Name} {how}");
        _ = WaitForStragglersAsync();
        Changed?.Invoke();
    }

    private void End(string why)
    {
        lock (_gate) { if (Phase == PartyPhase.Closed) return; Phase = PartyPhase.Closed; }
        _timer?.Dispose();
        Ended?.Invoke(why);
        Changed?.Invoke();
        _ = _line.DisposeAsync().AsTask();
    }

    /// <summary>Text from other people: one line, no control characters, no longer than it needs to be.</summary>
    private static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return s.Length > max ? s[..max].TrimEnd() : s;
    }

    public async ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        if (Phase != PartyPhase.Closed)
        {
            try { await SendAsync(PartyMessageType.Bye); } catch { /* the others notice the silence */ }
            lock (_gate) Phase = PartyPhase.Closed;
        }
        _line.Received -= OnReceived;
        _line.ConnectionChanged -= OnLine;
        await _line.DisposeAsync();
    }
}
