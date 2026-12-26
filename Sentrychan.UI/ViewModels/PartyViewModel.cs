using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using Sentrychan.Core.Config;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Party;
using Sentrychan.UI.Controls;
using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One person in the room, sitting under the screen.</summary>
public sealed class PartySeatVm(string id, int variant) : ViewModelBase
{
    public string Id { get; } = id;
    public int Variant { get; } = variant;

    private string _name = "", _note = "";
    private SentryPose _pose;
    private bool _isHost, _canKick, _canCrown;
    private string? _bubble;
    private DateTime _bubbleUntil;

    public string Name { get => _name; set => this.RaiseAndSetIfChanged(ref _name, value); }
    public string Note { get => _note; set => this.RaiseAndSetIfChanged(ref _note, value); }
    public SentryPose Pose { get => _pose; set => this.RaiseAndSetIfChanged(ref _pose, value); }
    public bool IsHost { get => _isHost; set => this.RaiseAndSetIfChanged(ref _isHost, value); }
    public bool CanKick { get => _canKick; set => this.RaiseAndSetIfChanged(ref _canKick, value); }
    public bool CanCrown { get => _canCrown; set => this.RaiseAndSetIfChanged(ref _canCrown, value); }
    public string? Bubble { get => _bubble; private set => this.RaiseAndSetIfChanged(ref _bubble, value); }
    public bool IsExcited => Bubble != null;

    public void Shout(string text)
    {
        Bubble = text;
        _bubbleUntil = DateTime.UtcNow.AddSeconds(3);
        this.RaisePropertyChanged(nameof(IsExcited));
    }

    public void Calm()
    {
        if (Bubble == null || DateTime.UtcNow < _bubbleUntil) return;
        Bubble = null;
        this.RaisePropertyChanged(nameof(IsExcited));
    }
}

public sealed record PartyLineVm(string Who, string Text, bool IsMine, bool IsNote)
{
    /// <summary>Until when it hangs over the video in full screen.</summary>
    public DateTime FloatsUntil { get; } = DateTime.UtcNow.AddSeconds(9);
    public bool IsChat => !IsNote;
}

/// <summary>A manga sound effect to shout over the video, and what it means.</summary>
public sealed record PartyReaction(string Text, string Meaning);

/// <summary>
/// Watch party and friends on one page: start or join a room, see who's around, and the room itself.
/// The rules live in <see cref="PartySession"/>; this keeps the player on its clock and shows the rest.
/// </summary>
public sealed partial class PartyViewModel : ViewModelBase
{
    private const string NameKey = "PartyName", OnlineKey = "PartyOnline", ShareKey = "PartyShareFile", NextKey = "PartyAutoNext";
    private static readonly TimeSpan LookAgainEvery = TimeSpan.FromSeconds(8);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IVideoFileLocator _locator;
    private readonly IAccountService? _account;
    private readonly PartyBeacon _beacon;
    private readonly ILogger _log;
    private readonly DispatcherTimer _clock;
    private PartyRelay? _relay;
    private bool _announced, _looking, _loaded, _isPrivate, _isCovered;
    private DateTime _lookedAt;
    private PartyMedia? _mediaShown;
    private string? _myFile;

    public PartyViewModel(IDbContextFactory<AppDbContext> dbFactory, IVideoFileLocator locator, PartyBeacon beacon,
        AccountViewModel account, IAccountService? accountService, ILogger<PartyViewModel> log)
    {
        (_dbFactory, _locator, _beacon, Account, _account, _log) = (dbFactory, locator, beacon, account, accountService, log);
        _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Normal, (_, _) => Tick()) { IsEnabled = false };

        var idle = this.WhenAnyValue(x => x.IsBusy, b => !b);
        StartPartyCommand = ReactiveCommand.CreateFromTask(StartPartyAsync, this.WhenAnyValue(x => x.IsBusy, x => x.SelectedShow, (b, s) => !b && s != null));
        JoinCommand = ReactiveCommand.CreateFromTask(() => JoinAsync(JoinText), idle);
        JoinNearbyCommand = ReactiveCommand.CreateFromTask<NearbyParty>(p => JoinAsync(p.Code), idle);
        JoinFriendCommand = ReactiveCommand.CreateFromTask<WatchRoomEntry>(r => JoinAsync(r.EmbedUrl), idle);
        PickFileCommand = ReactiveCommand.CreateFromTask(PickFileAsync);
        LeaveCommand = ReactiveCommand.CreateFromTask(LeaveAsync);
        BeginCommand = ReactiveCommand.CreateFromTask(async () => { if (_room != null) await _room.StartAsync(); });
        ReadyCommand = ReactiveCommand.CreateFromTask(async () => { if (_room is { } r) await r.ReportAsync(ready: !r.Me.IsReady); });
        PlayPauseCommand = ReactiveCommand.CreateFromTask(async () => { if (_room is { } r) await (r.IsPlaying ? r.PauseAsync() : r.PlayAsync()); });
        BackCommand = ReactiveCommand.CreateFromTask(() => JumpAsync(-10));
        ForwardCommand = ReactiveCommand.CreateFromTask(() => JumpAsync(10));
        NextEpisodeCommand = ReactiveCommand.CreateFromTask(NextEpisodeAsync);
        SendCommand = ReactiveCommand.CreateFromTask(SendAsync);
        ReactCommand = ReactiveCommand.CreateFromTask<string>(async r => { if (_room != null) await _room.ReactAsync(r); });
        KickCommand = ReactiveCommand.CreateFromTask<PartySeatVm>(async s => { if (_room != null) await _room.KickAsync(s.Id); });
        CopyCodeCommand = ReactiveCommand.CreateFromTask(async () => { if (CopyText != null) { await CopyText(InviteMessage); Notice = "Copied. Send it to whoever should come."; } });
        LookForItCommand = ReactiveCommand.CreateFromTask(async () => { if (_room?.Media is { } m && LookFor != null) await LookFor(m); });
        CinemaCommand = ReactiveCommand.Create(() => { IsCinema = !IsCinema; });
        ShiftCommand = ReactiveCommand.Create<string>(by => Shift += double.Parse(by, System.Globalization.CultureInfo.InvariantCulture));
        MakeHostCommand = ReactiveCommand.CreateFromTask<PartySeatVm>(async s => { if (_room != null) await _room.HandOverAsync(s.Id); });
        HoldCommand = ReactiveCommand.CreateFromTask(async () => { if (_room != null) await _room.HoldStartAsync(); });
        EndForAllCommand = ReactiveCommand.CreateFromTask(async () => { if (_room is { } r) r.OutlivesHost = false; await LeaveAsync(); });

        PlanCommand = ReactiveCommand.CreateFromTask(PlanAsync, this.WhenAnyValue(x => x.IsBusy, x => x.SelectedShow, (b, s) => !b && s != null));
        GoCommand = ReactiveCommand.CreateFromTask<PartyPlanVm>(p => GoAsync(p.Plan), idle);
        CopyPlanCommand = ReactiveCommand.CreateFromTask<PartyPlanVm>(async p => { if (CopyText != null) { await CopyText(PartyInvite.From(p.Plan).ToMessage()); Notice = "Copied. Paste it into your group chat."; } });
        ChangePlanCommand = ReactiveCommand.Create<PartyPlanVm>(ChangePlan);
        DropPlanCommand = ReactiveCommand.CreateFromTask<PartyPlanVm>(DropPlanAsync);
        FetchPlanCommand = ReactiveCommand.CreateFromTask<PartyPlanVm>(async p => { if (Planner != null) await Planner.SetFetchAsync(p.Plan, p.Fetch); });
        AcceptCommand = ReactiveCommand.CreateFromTask<PartyInviteVm>(AcceptInviteAsync);
        DeclineCommand = ReactiveCommand.Create<PartyInviteVm>(Decline);

        _beacon.Changed += () => Ui(ShowNearby);
        if (_account != null)
        {
            _account.WatchRoomWentLive += room => Ui(() => OnFriendWentLive(room));
            _account.FriendPlanned += invite => Ui(() => _ = OnFriendPlannedAsync(invite));
        }
        Account.WhenAnyValue(a => a.IsSignedIn).Subscribe(_ => { this.RaisePropertyChanged(nameof(CanGoOnline)); });
        Player.Changed += () => { if (Dispatcher.UIThread.CheckAccess()) RaisePlayer(); else Ui(RaisePlayer); };
    }

    private async Task OnFriendPlannedAsync(PartyInvite invite)
    {
        if (IsPrivateMode?.Invoke() == true) return;
        await ReceiveAsync(invite, pasted: false);
        if (Invites.FirstOrDefault(i => i.Invite.PlanId == invite.PlanId) is { } vm && !InRoom)
            Toast?.Invoke(new ToastMessage(vm.Title, vm.When, ToastKind.Good, "Show", ReactiveCommand.Create(() => GoThere?.Invoke())));
    }

    private static void Ui(Action a) => Dispatcher.UIThread.Post(a);

    /// <summary>Set by the window: what this page can't do alone.</summary>
    public Func<string, Task>? CopyText { get; set; }
    public Func<Task<string?>>? PickVideo { get; set; }
    public Func<PartyMedia, Task>? LookFor { get; set; }
    public Action<ToastMessage>? Toast { get; set; }
    public Func<bool>? IsPrivateMode { get; set; }
    public Action? GoThere { get; set; }

    public AccountViewModel Account { get; }
    public PartyPlayer Player { get; } = new();

    public ReactiveCommand<Unit, Unit> StartPartyCommand { get; }
    public ReactiveCommand<Unit, Unit> JoinCommand { get; }
    public ReactiveCommand<NearbyParty, Unit> JoinNearbyCommand { get; }
    public ReactiveCommand<WatchRoomEntry, Unit> JoinFriendCommand { get; }
    public ReactiveCommand<Unit, Unit> PickFileCommand { get; }
    public ReactiveCommand<Unit, Unit> LeaveCommand { get; }
    public ReactiveCommand<Unit, Unit> BeginCommand { get; }
    public ReactiveCommand<Unit, Unit> ReadyCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayPauseCommand { get; }
    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> ForwardCommand { get; }
    public ReactiveCommand<Unit, Unit> NextEpisodeCommand { get; }
    public ReactiveCommand<Unit, Unit> SendCommand { get; }
    public ReactiveCommand<string, Unit> ReactCommand { get; }
    public ReactiveCommand<PartySeatVm, Unit> KickCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyCodeCommand { get; }
    public ReactiveCommand<Unit, Unit> LookForItCommand { get; }
    public ReactiveCommand<Unit, Unit> CinemaCommand { get; }

    // ── The door ───────────────────────────────────────────────────

    public ObservableCollection<Series> Shows { get; } = [];
    public ObservableCollection<NearbyParty> Nearby { get; } = [];
    public ObservableCollection<WatchRoomEntry> FriendParties { get; } = [];
    public bool HasNearby => Nearby.Count > 0;
    public bool HasFriendParties => FriendParties.Count > 0;
    public bool HasShows => Shows.Count > 0;

    private Series? _selectedShow;
    public Series? SelectedShow
    {
        get => _selectedShow;
        set
        {
            if (_selectedShow == value) return;
            this.RaiseAndSetIfChanged(ref _selectedShow, value);
            _episode = Math.Max(1, value?.LastEpisodeNumber ?? 1);
            this.RaisePropertyChanged(nameof(Episode));
            _ = FindMineAsync();
        }
    }

    private decimal? _episode = 1;
    public decimal? Episode
    {
        get => _episode;
        set { this.RaiseAndSetIfChanged(ref _episode, value); _ = FindMineAsync(); }
    }

    private string _fileLine = "";
    public string FileLine { get => _fileLine; private set => this.RaiseAndSetIfChanged(ref _fileLine, value); }

    private string _myName = "";
    public string MyName { get => _myName; set => this.RaiseAndSetIfChanged(ref _myName, value); }

    private bool _isOnline = true;
    /// <summary>A room everyone finds on the party server, or one that runs on this computer.</summary>
    public bool IsOnline
    {
        get => _isOnline;
        set { this.RaiseAndSetIfChanged(ref _isOnline, value); this.RaisePropertyChanged(nameof(IsLocal)); this.RaisePropertyChanged(nameof(ReachHint)); }
    }
    public bool IsLocal { get => !IsOnline; set => IsOnline = !value; }
    public bool CanGoOnline => SupabaseConfig.IsConfigured;
    public string ReachHint => IsOnline
        ? "Friends join from anywhere with the code. Everyone plays their own copy of the episode."
        : Way?.Hint ?? "";

    private bool _shareFile = true;
    public bool ShareFile { get => _shareFile; set => this.RaiseAndSetIfChanged(ref _shareFile, value); }

    private string _joinText = "";
    public string JoinText { get => _joinText; set => this.RaiseAndSetIfChanged(ref _joinText, value); }

    private string? _notice;
    public string? Notice { get => _notice; private set => this.RaiseAndSetIfChanged(ref _notice, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => this.RaiseAndSetIfChanged(ref _isBusy, value); }

    /// <summary>Called each time the page is opened.</summary>
    public async Task VisitAsync()
    {
        IsHere = true;
        if (InRoom) return;
        ShowWays();
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            if (!_loaded)
            {
                _loaded = true;
                var saved = await db.AppConfigs.Where(c => c.Key == NameKey || c.Key == OnlineKey || c.Key == ShareKey || c.Key == ShareOnlineKey || c.Key == NextKey).ToDictionaryAsync(c => c.Key, c => c.Value);
                MyName = saved.GetValueOrDefault(NameKey) is { Length: > 0 } n ? n : _account?.CurrentUser?.DisplayName?.Split(' ')[0] ?? "";
                IsOnline = CanGoOnline && saved.GetValueOrDefault(OnlineKey) != "false";
                ShareFile = saved.GetValueOrDefault(ShareKey) != "false";
                ShareOnline = saved.GetValueOrDefault(ShareOnlineKey) == "true";
                _autoNext = saved.GetValueOrDefault(NextKey) != "false";
                this.RaisePropertyChanged(nameof(AutoNext));
            }
            var isPrivate = IsPrivateMode?.Invoke() == true;
            var shows = await db.Series.AsNoTracking().Where(s => s.IsCensored == isPrivate).ToListAsync();
            var keep = SelectedShow?.Id;
            Shows.Clear();
            foreach (var s in shows.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)) Shows.Add(s);
            this.RaisePropertyChanged(nameof(HasShows));
            SelectedShow = Shows.FirstOrDefault(s => s.Id == keep) ?? shows.Where(s => s.LastEpisodeNumber > 0).OrderByDescending(s => s.AddedAt).FirstOrDefault() ?? Shows.FirstOrDefault();
        }
        catch (Exception ex) { _log.LogWarning(ex, "Party page couldn't read the library"); }
        _beacon.Listen();
        await LoadPlansAsync();
        await LoadFriendPartiesAsync();
    }

    /// <summary>The page was left. A room keeps running; looking around the network doesn't.</summary>
    public void Leave()
    {
        IsHere = false;
        IsCinema = false;
        _beacon.StopListening();
    }

    private void ShowNearby()
    {
        Nearby.Clear();
        foreach (var p in _beacon.Found) Nearby.Add(p);
        this.RaisePropertyChanged(nameof(HasNearby));
    }

    private async Task LoadFriendPartiesAsync()
    {
        if (_account is not { IsSignedIn: true }) return;
        var rooms = await _account.GetFriendPartiesAsync();
        FriendParties.Clear();
        foreach (var r in rooms.Where(r => PartyCode.Parse(r.EmbedUrl) != null)) FriendParties.Add(r);
        this.RaisePropertyChanged(nameof(HasFriendParties));
    }

    private void OnFriendWentLive(WatchRoomEntry room)
    {
        if (PartyCode.Parse(room.EmbedUrl) == null) return;
        FriendParties.Insert(0, room);
        this.RaisePropertyChanged(nameof(HasFriendParties));
        if (!InRoom && IsPrivateMode?.Invoke() != true)
            Toast?.Invoke(new ToastMessage($"{room.HostName} started a watch party", room.SeriesTitle, ToastKind.Good, "Join",
                ReactiveCommand.CreateFromTask(async () => { GoThere?.Invoke(); await JoinAsync(room.EmbedUrl); })));
    }

    private async Task FindMineAsync()
    {
        _myFile = null;
        if (SelectedShow is not { } show || Episode is not { } ep) { FileLine = ""; return; }
        var path = await FindAsync(show.MalId, show.Title, (int)ep);
        if (show != SelectedShow || ep != Episode) return;
        _myFile = path;
        FileLine = path != null ? Path.GetFileName(path) : "You don't have this episode yet. Pick a file, or start anyway and get it meanwhile.";
    }

    private async Task<string?> FindAsync(int malId, string title, int episode)
    {
        if (episode <= 0) return null;
        try
        {
            // The guest's library may know the show under another name; the id says it's the same one.
            await using var db = await _dbFactory.CreateDbContextAsync();
            var known = malId != 0 ? await db.Series.AsNoTracking().Where(s => s.MalId == malId).Select(s => s.Title).FirstOrDefaultAsync() : null;
            return await Task.Run(() => _locator.FindVideoFileAsync(known ?? title, episode, default));
        }
        catch (Exception ex) { _log.LogDebug(ex, "Party file lookup"); return null; }
    }

    private async Task PickFileAsync()
    {
        if (PickVideo == null || await PickVideo() is not { } path) return;
        _myFile = path;
        FileLine = Path.GetFileName(path);
        if (_room == null) return;
        await OpenAsync(path);
        await ShareMineAsync(_room);
    }

    /// <summary>The file changed: what guests are offered goes with it.</summary>
    private async Task ShareMineAsync(PartySession room)
    {
        if (_relay == null || !room.IsHost) return;
        _relay.SharedFile = IsSharing ? _myFile : null;
        await OfferAsync(room);
    }

    // ── Getting in ─────────────────────────────────────────────────

    private PartyMedia MediaFor(string title, int malId, int episode) =>
        new() { Title = title, MalId = Math.Max(0, malId), // an entry of my own has a number only I know
             Episode = episode, FileName = _myFile == null ? null : Path.GetFileName(_myFile), Shared = !IsOnline && ShareFile && _myFile != null };

    /// <summary>From an episode's menu: this one, together.</summary>
    public async Task PrepareAsync(Series show, int episode)
    {
        await VisitAsync();
        if (InRoom) { await ChangeToAsync(show.Title, show.MalId, episode); return; }
        SelectedShow = Shows.FirstOrDefault(s => s.Id == show.Id) ?? SelectedShow;
        Episode = episode;
    }

    private async Task StartPartyAsync()
    {
        if (SelectedShow is not { } show) return;
        IsBusy = true;
        Notice = null;
        try
        {
            await RememberAsync();
            var episode = (int)(Episode ?? 1);
            PartyCode code;
            if (IsOnline) code = PartyCode.NewOnline();
            else code = await OpenDirectAsync();
            await EnterAsync(new PartySession(LineTo(_relay?.CodeFor(IPAddress.Loopback) ?? code), code, MyName, true, MediaFor(show.Title, show.MalId, episode)));
            if (code.IsDirect)
            {
                await OfferAsync(_room!);
                // Whoever is in the house gets the address that works there, whatever the others use.
                if (Ways.FirstOrDefault(w => w.Reach?.Kind == ReachKind.Home) is { } home) _beacon.Announce(_relay!.CodeFor(home.Reach!.Address), _room!.Me.Name, show.Title);
                return;
            }
            if (ShareOnline) _ = SetSharingAsync(true);
            // Friends see a room only when it can be reached from anywhere, and never a private show.
            if (_account is { IsSignedIn: true } && !show.IsCensored)
                _announced = await _account.AnnouncePartyAsync(code.ToString(), show.Title, show.MalId, episode);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't open a party");
            await CloseAsync();
            Notice = ex is NoWayException ? $"{ex.Message} \"Friends anywhere\" works without it, and so does a VPN you all use."
                : IsOnline ? "The party server didn't answer. Check your connection, or use \"A direct line\"." : "The room couldn't be opened. Another program may be in the way.";
        }
        finally { IsBusy = false; }
    }

    /// <summary>Tests meet without a server.</summary>
    internal Func<PartyCode, IPartyTransport>? OnlineLine { get; init; }

    private IPartyTransport LineTo(PartyCode code) => !code.IsDirect && OnlineLine != null ? OnlineLine(code) : code.IsDirect
        ? new DirectPartyTransport(code, _log)
        : new OnlinePartyTransport(code, new Uri(SupabaseConfig.Url.Replace("https://", "wss://") + "/realtime/v1"), SupabaseConfig.AnonKey, _log);

    public async Task JoinAsync(string text)
    {
        if (PartyInvite.Parse(text) is { } invite)
        {
            if (!CanPlan) { Notice = "Plans need the party server, which this build doesn't have."; return; }
            await ReceiveAsync(invite, pasted: true);
            JoinText = "";
            return;
        }
        if (PartyCode.Parse(text) is not { } code) { Notice = "That isn't a party code. It looks like SENTRY-7KQ2M-9XWPD."; return; }
        IsBusy = true;
        Notice = null;
        try
        {
            if (InRoom) await LeaveAsync();
            await RememberAsync();
            await EnterAsync(new PartySession(LineTo(code), code, MyName, false));
            JoinText = "";
        }
        catch (Exception ex)
        {
            _log.LogInformation(ex, "Couldn't join a party");
            await CloseAsync();
            Notice = code.IsDirect ? "No answer from the host. Is the room open, and are you on the same network or VPN?" : "The party server didn't answer. Check your connection.";
        }
        finally { IsBusy = false; }
    }

    private async Task RememberAsync()
    {
        if (string.IsNullOrWhiteSpace(MyName)) MyName = "Guest";
        await using var db = await _dbFactory.CreateDbContextAsync();
        await SaveAsync(db, (NameKey, MyName.Trim()), (OnlineKey, IsOnline ? "true" : "false"), (ShareKey, ShareFile ? "true" : "false"), (ShareOnlineKey, ShareOnline ? "true" : "false"));
    }

    private static async Task SaveAsync(AppDbContext db, params (string Key, string Value)[] settings)
    {
        foreach (var (key, value) in settings)
            if (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key) is { } row) row.Value = value;
            else db.AppConfigs.Add(new AppConfig { Key = key, Value = value });
        await db.SaveChangesAsync();
    }

    // ── The room ───────────────────────────────────────────────────

    private PartySession? _room;
    public bool InRoom => _room != null;
    public bool AtDoor => _room == null;
    public bool IsHost => _room?.IsHost == true;
    public bool CanControl => _room?.CanControl == true;
    public bool IsLobby => _room?.Phase == PartyPhase.Lobby;
    public bool IsCountdown => _room?.Phase == PartyPhase.Countdown;
    public bool IsWatching => _room?.Phase == PartyPhase.Watching;
    public string CountdownText => _room is { } r ? Math.Clamp((int)Math.Ceiling(r.CountdownLeft), 1, 3).ToString() : "";
    public string RoomTitle => _room?.Media?.Label ?? "Waiting for the host…";
    public string InviteText => _room?.Code.ToString() ?? "";
    public bool IsReady => _room?.Me.IsReady == true;
    public string ReadyText => IsReady ? "Not ready after all" : "I'm ready";
    public string PlayIcon => _room is { IsPlaying: true } ? "Pause" : "Play";
    public string BeginText
    {
        get
        {
            var guests = _room?.Members.Where(m => !m.IsHost).ToList() ?? [];
            var ready = guests.Count(m => m.IsReady);
            return StartsIn != null ? "Start now" : guests.Count == 0 ? "Start" : ready == guests.Count ? "Everyone's ready. Start!" : $"Start ({ready} of {guests.Count} ready)";
        }
    }

    private string? _otherCode;
    /// <summary>The same room at the VPN address, when this computer has one.</summary>
    public string? OtherCode { get => _otherCode; private set => this.RaiseAndSetIfChanged(ref _otherCode, value); }

    public bool AnyoneControls
    {
        get => _room?.AnyoneControls == true;
        set { if (_room is { IsHost: true } r && r.AnyoneControls != value) _ = r.SetAnyoneControlsAsync(value); }
    }

    /// <summary>What the room is held up by, over the video.</summary>
    public string? HoldText
    {
        get
        {
            if (_room is not { } r) return null;
            if (!r.IsLineUp) return "Connection lost. Getting back in…";
            if (r.IsWaiting) return "Waiting for " + string.Join(" and ", r.Members.Where(m => m.IsStalled).Select(m => m.IsMe ? "you" : m.Name).DefaultIfEmpty("someone")) + "…";
            return null;
        }
    }

    public ObservableCollection<PartySeatVm> Seats { get; } = [];
    public ObservableCollection<PartyLineVm> Lines { get; } = [];
    public PartyReaction[] Reactions { get; } =
    [
        new("ドキドキ", "My heart!"), new("キター!!", "It's happening!"), new("ワハハ", "Laughing"),
        new("ギャー", "Aaah!"), new("うぅ…", "Sniff"), new("!?", "What?!"),
    ];

    private string _sayText = "";
    public string SayText { get => _sayText; set => this.RaiseAndSetIfChanged(ref _sayText, value); }

    public bool HasVideo => Player.Source != null && Player.Problem == null;
    public bool NeedsVideo => InRoom && _room!.Media != null && !HasVideo && !_looking && !IsCountdown && !IsOver;
    public string NeedsVideoText => Player.Problem ?? (_offerFailed && _room?.Offer != null
        ? $"{_room.HostName}'s copy can't be reached from here, so you need your own. It starts by itself once it's downloaded." :_mediaShown is { } m ? $"You don't have {m.Label}. Get it, or pick a file. It starts here by itself once it's downloaded." : "");
    public bool ShowVideo => HasVideo && IsWatching && !IsOver && !IsCovered && IsHere && !IsAway;
    public bool ShowLobby => HasVideo && IsLobby;
    public string LobbyTitle => StartsIn != null ? $"Up next: episode {_room?.Media?.Episode}" : Seats.Count > 1 ? "Popcorn ready?" : "The lights are still on.";
    public string LobbyText => StartsIn != null ? "Time for a refill." : Seats.Count > 1 ? "Everyone who has the episode is in their seat. The host starts it." : "Send the code to your friends. Their seats fill up below.";

    /// <summary>A dialog is open. The video is a native surface that would sit on top of it.</summary>
    public bool IsCovered { get => _isCovered; set { if (_isCovered == value) return; _isCovered = value; this.RaisePropertyChanged(nameof(ShowVideo)); } }

    private double _seek;
    /// <summary>0–1000 along the bar.</summary>
    public double Seek { get => _seek; private set => this.RaiseAndSetIfChanged(ref _seek, value); }
    private string _timeText = "";
    public string TimeText { get => _timeText; private set => this.RaiseAndSetIfChanged(ref _timeText, value); }

    private int _volume = 100;
    public int Volume { get => _volume; set { this.RaiseAndSetIfChanged(ref _volume, value); Player.Volume = value; } }

    private bool _isCinema;
    /// <summary>Only the video, filling the screen.</summary>
    public bool IsCinema { get => _isCinema; set { if (_isCinema == value) return; this.RaiseAndSetIfChanged(ref _isCinema, value); this.RaisePropertyChanged(nameof(IsNotCinema)); this.RaisePropertyChanged(nameof(CinemaText)); this.RaisePropertyChanged(nameof(ShowBar)); } }
    public string CinemaText => IsCinema ? "Leave full screen" : "Full screen";
    public bool IsNotCinema => !IsCinema;

    private async Task EnterAsync(PartySession room)
    {
        room.Changed += () => Ui(() => { if (_room == room) Refresh(); });
        room.Said += (m, t) => Ui(() => Add(new PartyLineVm(m.Name, t, m.IsMe, false)));
        room.Noted += t => Ui(() => Add(new PartyLineVm("", t, false, true)));
        room.Reacted += (m, t) => Ui(() => OnShout(room, m, t));
        room.Ended += why => Ui(() => _ = OnEndedAsync(room, why));
        try { await room.OpenAsync(); }
        catch { await room.DisposeAsync(); throw; }
        (_room, _wasHost, _shift) = (room, room.IsHost, 0);
        _shouts.Clear();
        _isPrivate = IsPrivateMode?.Invoke() == true;
        _beacon.StopListening();
        Lines.Clear();
        _clock.Start();
        Refresh();
    }

    private async Task OnEndedAsync(PartySession room, string why)
    {
        if (_room != room) return;
        await CloseAsync();
        Notice = why;
    }

    public async Task LeaveAsync()
    {
        await CloseAsync();
        await VisitAsync();
    }

    private async Task CloseAsync()
    {
        _clock.Stop();
        IsCinema = false;
        _beacon.StopAnnouncing();
        var (room, relay, door) = (_room, _relay, _door);
        (_room, _relay, _door, _mediaShown, OtherCode, ShareNote) = (null, null, null, null, null, null);
        (_plan, _playedOffer, _offerFailed) = (null, null, false);
        Player.Close();
        Seats.Clear();
        Floating.Clear();
        Refresh();
        if (_announced && _account != null) { _announced = false; _ = _account.ClosePartyAsync(); }
        if (room != null) await room.DisposeAsync();
        if (door != null) await door.DisposeAsync();
        if (relay != null) await relay.DisposeAsync();
    }

    /// <summary>Sentrykun mode was left: a room opened in it goes with it.</summary>
    public void LeavePrivateRoom()
    {
        if (_room is not { } r || !_isPrivate) return;
        r.OutlivesHost = false;
        _ = CloseAsync();
    }

    /// <summary>The app is closing: the others hear that we left instead of waiting for us.</summary>
    public void ShutDown()
    {
        var (room, door, account) = (_room, _door, _announced ? _account : null);
        // Off this thread: its message loop has ended, so nothing awaited on it would ever come back.
        Task.Run(async () =>
        {
            var closing = door?.DisposeAsync().AsTask() ?? Task.CompletedTask; // the router shuts again
            if (room != null) await room.DisposeAsync();
            if (account != null) await account.ClosePartyAsync();
            await closing;
        }).Wait(TimeSpan.FromSeconds(2));
        Player.Dispose();
        _beacon.Dispose();
    }

    private void Add(PartyLineVm line)
    {
        Lines.Add(line);
        Floating.Add(line);
        if (Floating.Count > 5) Floating.RemoveAt(0);
        if (Lines.Count > 300) Lines.RemoveAt(0);
    }

    private void Refresh()
    {
        if (_room is { } r)
        {
            var people = r.Members;
            foreach (var gone in Seats.Where(s => people.All(p => p.Id != s.Id)).ToList()) Seats.Remove(gone);
            foreach (var p in people)
            {
                var seat = Seats.FirstOrDefault(s => s.Id == p.Id);
                // The same colours on everybody's screen: they come from the person's id, and the host is Sentry-chan.
                if (seat == null) Seats.Add(seat = new PartySeatVm(p.Id, p.IsHost ? 0 : 1 + Convert.ToInt32(p.Id[..4], 16) % PixelSprite.Guests));
                seat.Name = p.IsMe ? $"{p.Name} (you)" : p.Name;
                seat.IsHost = p.IsHost;
                seat.CanKick = r.IsHost && !p.IsMe;
                seat.CanCrown = seat.CanKick && !r.Code.IsDirect;
                (seat.Pose, seat.Note) = r.Phase switch
                {
                    _ when p.IsStalled => (SentryPose.Search, "catching up"),
                    PartyPhase.Watching or PartyPhase.Countdown when p.HasVideo => (SentryPose.Watch, ""),
                    PartyPhase.Watching or PartyPhase.Countdown => (SentryPose.Sleep, "no video"),
                    _ when p.IsReady => (SentryPose.Cheer, "ready"),
                    _ => (SentryPose.Idle, p.HasVideo ? "has it" : "no video yet"),
                };
            }
            if (r.Media is { } media && media != _mediaShown)
            {
                // The next episode of the same release is off by the same amount; another show isn't.
                if (media.Title != _mediaShown?.Title) _shift = 0;
                _mediaShown = media;
                _ = FindVideoAsync(media);
            }
            CheckOffer(r);
            NoticeChanges(r);
        }
        foreach (var name in new[]
                 {
                     nameof(InRoom), nameof(AtDoor), nameof(IsHost), nameof(CanControl), nameof(IsLobby), nameof(IsCountdown), nameof(IsWatching), nameof(RoomTitle),
                     nameof(InviteText), nameof(IsReady), nameof(ReadyText), nameof(PlayIcon), nameof(BeginText), nameof(AnyoneControls), nameof(HoldText),
                     nameof(IsOver), nameof(CanEndForAll), nameof(IsSharing), nameof(ShowEarly), nameof(EarlyText), nameof(ShiftText), nameof(ShiftHint), nameof(CanShift),
                 }) this.RaisePropertyChanged(name);
        RaisePlayer();
    }

    private void RaisePlayer()
    {
        foreach (var name in new[] { nameof(HasVideo), nameof(ShowVideo), nameof(ShowLobby), nameof(LobbyTitle), nameof(LobbyText), nameof(LobbyHint), nameof(StartsByItself), nameof(ShowOver), nameof(ShowMoments), nameof(ShowBar), nameof(NeedsVideo), nameof(NeedsVideoText) }) this.RaisePropertyChanged(name);
    }

    // ── The video ──────────────────────────────────────────────────

    private async Task FindVideoAsync(PartyMedia media)
    {
        if (_looking) return;
        _looking = true;
        _lookedAt = DateTime.UtcNow;
        try
        {
            var mine = IsHost ? _myFile : await FindAsync(media.MalId, media.Title, media.Episode);
            if (_room?.Media != media) return;
            // Our own copy first: it can't stutter. Then the host's, sealed; plainly only from an older Sentrychan.
            if (mine == null && await OpenOfferAsync(_room, media)) return;
            if (_room?.Media != media) return;
            var source = mine ?? (media.Shared && _room.Code is { IsDirect: true } c ? $"http://{c.Address}/media/{c.MediaToken}" : null);
            if (source != null) await OpenAsync(source);
            else if (Player.Source != null) { Player.Close(); await _room.ReportAsync(hasVideo: false); }
        }
        catch (Exception ex) { _log.LogWarning(ex, "The party's video couldn't be opened"); }
        finally { _looking = false; RaisePlayer(); }
    }

    /// <summary>The library's entry for what's playing, if there is one: watching together counts too.</summary>
    private int? _myEntry;

    private async Task OpenAsync(string source, Stream? stream = null)
    {
        _myEntry = null;
        if (_room?.Media is { } now)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            _myEntry = await db.Series.Where(s => now.MalId > 0 ? s.MalId == now.MalId : s.Title == now.Title).Select(s => (int?)s.Id).FirstOrDefaultAsync();
            WatchTracker.Begin(_myEntry, now.Episode);
        }
        await Player.OpenAsync(source, stream);
        Player.Volume = Volume;
        Player.Mute = IsMuted;
        _tracksSeen = default;
        if (_room != null) await _room.ReportAsync(hasVideo: HasVideo);
        RaisePlayer();
    }

    private void Tick()
    {
        if (_room is not { } r) return;
        foreach (var s in Seats) s.Calm();
        while (Floating.Count > 0 && Floating[0].FloatsUntil < DateTime.UtcNow) Floating.RemoveAt(0);
        if (IsCountdown) this.RaisePropertyChanged(nameof(CountdownText));
        if (StartsIn != null) this.RaisePropertyChanged(nameof(LobbyHint));

        var wasStalled = r.Me.IsStalled;
        var stalled = Player.Follow(r.Correct(Player.Position, CanShift ? Shift : 0));
        if (stalled != wasStalled) _ = r.ReportAsync(stalled: stalled);

        var (at, length) = (r.Position, Player.Length);
        if (length > 0 && Math.Abs(length - r.Me.Length) > 0.5) _ = r.ReportAsync(length: length);
        if (HasVideo) LoadTracks();
        // By the room's clock: right after a jump back, the player still stands at its end.
        if (IsHost && HasVideo && IsWatching && !IsOver && length > 0 && at >= length - (Player.HasEnded ? 2 : 0.2)) _ = FinishAsync(r, length);
        TimeText = length > 0 ? $"{Clock(at)} / {Clock(length)}" : Clock(at);
        if (length > 0) Seek = Math.Clamp(at / length * 1000, 0, 1000);
        if (HasVideo && r.IsPlaying) WatchTracker.Report(_myEntry, r.Media?.Episode ?? 0, at, length);
        // The episode may have been downloaded meanwhile.
        if (NeedsVideo && !IsHost && Player.Problem == null && r.Media is { } m && DateTime.UtcNow - _lookedAt > LookAgainEvery) _ = FindVideoAsync(m);
        if (NeedsVideo && IsHost && Player.Problem == null && r.Media is { } h && DateTime.UtcNow - _lookedAt > LookAgainEvery) _ = FindMineAgainAsync(h);
    }

    private async Task FindMineAgainAsync(PartyMedia media)
    {
        _lookedAt = DateTime.UtcNow;
        if (await FindAsync(media.MalId, media.Title, media.Episode) is not { } path || _room?.Media != media) return;
        _myFile = path;
        await ShareMineAsync(_room);
        if (_room.Code.IsDirect && IsSharing)
        {
            _mediaShown = media with { FileName = Path.GetFileName(path), Shared = true };
            await _room.ChangeMediaAsync(_mediaShown);
        }
        await OpenAsync(path);
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";
    }

    private Task JumpAsync(double by) => _room is { } r ? r.SeekAsync(r.Position + by) : Task.CompletedTask;

    /// <summary>Lets go of the seek bar at 0–1000.</summary>
    public Task SeekToAsync(double along) => _room is { } r && Player.Length > 0 ? r.SeekAsync(along / 1000 * Player.Length) : Task.CompletedTask;

    private async Task NextEpisodeAsync()
    {
        if (_room is { IsHost: true, Media: { } media }) await ChangeToAsync(media.Title, media.MalId, media.Episode + 1);
    }

    private async Task ChangeToAsync(string title, int malId, int episode, double? startsIn = null)
    {
        if (_room is not { IsHost: true } r) return;
        _myFile = await FindAsync(malId, title, episode);
        Player.Close();
        await r.ReportAsync(hasVideo: false, length: 0);
        await r.ChangeMediaAsync(MediaFor(title, malId, episode) with { Shared = r.Code.IsDirect && ShareFile && _myFile != null }, startsIn);
        await ShareMineAsync(r);
    }

    private async Task SendAsync()
    {
        if (_room == null || string.IsNullOrWhiteSpace(SayText)) return;
        var text = SayText;
        SayText = "";
        await _room.SayAsync(text);
    }
}
