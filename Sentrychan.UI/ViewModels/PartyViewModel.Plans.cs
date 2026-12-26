using Microsoft.Extensions.Logging;
using ReactiveUI;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Party;
using Sentrychan.UI.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One episode of a planned party, as a chip.</summary>
public sealed record PlanChipVm(string Text, string Tip, bool IsGood, bool IsBad);

/// <summary>A planned party on the page.</summary>
public sealed class PartyPlanVm(PartyPlan plan, IReadOnlyList<PlannedEpisode> episodes) : ViewModelBase
{
    public PartyPlan Plan { get; } = plan;
    public string Title => Plan.Title;
    public string When => $"{PartyViewModel.Day(Plan.StartsAt)} · {PartyInvite.Episodes(Plan.FirstEpisode, Plan.LastEpisode)}{(Plan.IsMine ? "" : $" · hosted by {Plan.HostName}")}";
    public bool IsMine => Plan.IsMine;
    public string RemoveText => IsMine ? "Call it off" : "I can't come";
    public bool Fetch { get; set; } = plan.Fetch;

    /// <summary>The host opens the room a little ahead; guests may wait in it.</summary>
    public bool IsOpen => DateTime.UtcNow >= Plan.StartsAt - PartyPlanner.DoorsOpen;
    public bool IsEarly => !IsOpen;
    public string GoText => IsMine ? "Open the room" : "Join";

    public IReadOnlyList<PlanChipVm> Chips { get; } = episodes.Select(e => new PlanChipVm(
        $"{e.Number}: " + e.State switch
        {
            PlannedState.Here => "ready",
            PlannedState.Coming when e.Percent >= 1 => $"{e.Percent:F0}%",
            PlannedState.Coming => "in the queue",
            PlannedState.NotOut when e.AirsAt is { } at => $"airs {at.ToLocalTime().ToString("ddd HH:mm", CultureInfo.CurrentCulture)}",
            PlannedState.NotOut => "not out yet",
            PlannedState.NotFound => "looking for it",
            _ => "missing",
        },
        e.State switch
        {
            PlannedState.Here => "It's on this computer.",
            PlannedState.NotOut => "It downloads by itself once it's out.",
            PlannedState.NotFound => "Out, but no release was found so far. It's looked for again.",
            PlannedState.Missing => "Nothing gets this one by itself. Switch \"Get the episodes\" on, or look for it yourself.",
            _ => "On its way.",
        },
        e.State == PlannedState.Here, e.State is PlannedState.Missing or PlannedState.NotFound)).ToList();
}

/// <summary>Someone's invitation, waiting for an answer.</summary>
public sealed class PartyInviteVm(PartyInvite invite) : ViewModelBase
{
    public PartyInvite Invite { get; } = invite;
    public string Title => $"{(Invite.Host.Length > 0 ? Invite.Host : "A friend")} plans to watch {Invite.Title}";
    public string When => $"{PartyViewModel.Day(Invite.StartsAt)} · {PartyInvite.Episodes(Invite.First, Invite.Last)}";
    public bool Fetch { get; set; } = true;
}

/// <summary>Parties arranged ahead of time: making one, answering one, and going when it's time.</summary>
public sealed partial class PartyViewModel
{
    public ReactiveCommand<Unit, Unit> PlanCommand { get; }
    public ReactiveCommand<PartyPlanVm, Unit> GoCommand { get; }
    public ReactiveCommand<PartyPlanVm, Unit> CopyPlanCommand { get; }
    public ReactiveCommand<PartyPlanVm, Unit> ChangePlanCommand { get; }
    public ReactiveCommand<PartyPlanVm, Unit> DropPlanCommand { get; }
    public ReactiveCommand<PartyPlanVm, Unit> FetchPlanCommand { get; }
    public ReactiveCommand<PartyInviteVm, Unit> AcceptCommand { get; }
    public ReactiveCommand<PartyInviteVm, Unit> DeclineCommand { get; }

    /// <summary>Set by the window. Without it (tests, a build with no account service) only the present counts.</summary>
    public PartyPlanner? Planner
    {
        get => _planner;
        init
        {
            _planner = value;
            if (value == null) return;
            value.Changed += () => Ui(() => _ = ShowPlansAsync());
            value.Notice += (plan, notice) => Ui(() => OnPlanNotice(plan, notice));
        }
    }
    private readonly PartyPlanner? _planner;
    /// <summary>Tells the user outside the app's window too.</summary>
    public Action<string, string>? Notify { get; set; }

    public ObservableCollection<PartyPlanVm> Plans { get; } = [];
    public ObservableCollection<PartyInviteVm> Invites { get; } = [];
    public bool HasPlans => Plans.Count > 0;
    public bool HasInvites => Invites.Count > 0;
    public bool CanPlan => Planner != null && CanGoOnline;

    private PartyPlan? _plan;     // the one this room is for
    private PartyPlan? _changing; // the one in the form
    private readonly HashSet<string> _declined = [];

    // ── The form ───────────────────────────────────────────────────

    private bool _isPlanning;
    /// <summary>The form asks when, instead of opening the room now.</summary>
    public bool IsPlanning
    {
        get => _isPlanning;
        set
        {
            if (_isPlanning == value) return;
            this.RaiseAndSetIfChanged(ref _isPlanning, value);
            if (value && _changing == null)
            {
                // The coming evening, at an hour people have time.
                PlanDate = DateTime.Now.Hour >= 19 ? DateTime.Today.AddDays(1) : DateTime.Today;
                PlanTime = new TimeSpan(20, 0, 0);
                LastEpisode = Episode;
            }
            if (!value) _changing = null;
            foreach (var n in new[] { nameof(IsNow), nameof(StartTitle), nameof(PlanText), nameof(ReachVisible) }) this.RaisePropertyChanged(n);
        }
    }
    public bool IsNow { get => !IsPlanning; set => IsPlanning = !value; }
    public string StartTitle => _changing != null ? "Change the plan" : IsPlanning ? "Plan a party" : "Start a party";
    public string PlanText => _changing != null ? "Save the change" : "Plan it";
    public bool ReachVisible => !IsPlanning;

    private DateTime? _planDate;
    public DateTime? PlanDate { get => _planDate; set => this.RaiseAndSetIfChanged(ref _planDate, value); }
    private TimeSpan? _planTime;
    public TimeSpan? PlanTime { get => _planTime; set => this.RaiseAndSetIfChanged(ref _planTime, value); }
    private decimal? _lastEpisode;
    public decimal? LastEpisode { get => _lastEpisode; set => this.RaiseAndSetIfChanged(ref _lastEpisode, value); }
    private bool _planFetch = true;
    public bool PlanFetch { get => _planFetch; set => this.RaiseAndSetIfChanged(ref _planFetch, value); }

    private async Task PlanAsync()
    {
        if (Planner == null || SelectedShow is not { } show || PlanDate is not { } date || PlanTime is not { } time) return;
        var local = DateTime.SpecifyKind(date.Date + time, DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(local)) local = local.AddHours(1); // the hour the clocks skip
        var at = TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
        if (at < DateTime.UtcNow.AddMinutes(1)) { Notice = "That's already past. Pick a later time, or open the room now."; return; }
        IsBusy = true;
        Notice = null;
        try
        {
            await RememberAsync();
            var first = (int)(Episode ?? 1);
            var last = Math.Max(first, (int)(LastEpisode ?? first));
            var changing = _changing;
            var plan = await Planner.SaveAsync(new PartyPlan
            {
                PlanId = changing?.PlanId ?? "", Code = changing?.Code ?? "", HostName = MyName.Trim(), Title = show.Title, MalId = Math.Max(0, show.MalId),
                FirstEpisode = first, LastEpisode = last, StartsAt = at, Fetch = PlanFetch, IsPrivate = show.IsCensored,
                Release = await ReleaseNameAsync(),
            });
            IsPlanning = false;
            var invite = PartyInvite.From(plan);
            // A private show is nobody's business but the ones who get the message.
            var told = _account is { IsSignedIn: true } && !show.IsCensored && await _account.AnnouncePlanAsync(invite);
            if (CopyText != null) await CopyText(invite.ToMessage());
            Notice = (changing == null ? "Planned. " : "Changed. ") + "The invitation is copied: paste it into your group chat."
                   + (told ? " Friends on Sentrychan see it here as well." : "");
        }
        catch (Exception ex) { _log.LogWarning(ex, "Planning a party failed"); Notice = "The plan couldn't be saved."; }
        finally { IsBusy = false; }
    }

    /// <summary>What my copy was released as: a filed episode has been renamed since.</summary>
    private async Task<string?> ReleaseNameAsync()
    {
        if (_myFile == null) return null;
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await TidyRecords.OriginalNameAsync(db, _myFile);
    }

    private void ChangePlan(PartyPlanVm vm)
    {
        var plan = vm.Plan;
        if (Shows.FirstOrDefault(s => plan.MalId > 0 ? s.MalId == plan.MalId : s.Title == plan.Title) is not { } show) { Notice = "The show isn't in your library any more."; return; }
        _changing = plan;
        SelectedShow = show;
        Episode = plan.FirstEpisode;
        LastEpisode = plan.LastEpisode;
        var at = plan.StartsAt.ToLocalTime();
        (PlanDate, PlanTime, PlanFetch) = (at.Date, at.TimeOfDay, plan.Fetch);
        IsPlanning = true;
        this.RaisePropertyChanged(nameof(StartTitle));
        this.RaisePropertyChanged(nameof(PlanText));
    }

    private async Task DropPlanAsync(PartyPlanVm vm)
    {
        if (Planner == null) return;
        await Planner.CancelAsync(vm.Plan);
        if (!vm.IsMine) return;
        var off = PartyInvite.From(vm.Plan);
        if (_account is { IsSignedIn: true } && !vm.Plan.IsPrivate) await _account.AnnouncePlanAsync(off);
        if (CopyText != null) await CopyText($"The watch party for {vm.Plan.Title} is off.\n{off.ToBlob()}");
        Notice = "Called off. A message for your friends is copied; what was downloaded stays.";
    }

    // ── Invitations ────────────────────────────────────────────────

    /// <summary>An invitation was pasted or came from a friend. One that's known already brings its changes.</summary>
    private async Task ReceiveAsync(PartyInvite invite, bool pasted)
    {
        if (Planner == null) return;
        var isPrivate = IsPrivateMode?.Invoke() == true;
        foreach (var hidden in new[] { false, true })
            if ((await Planner.ListAsync(hidden)).FirstOrDefault(p => p.PlanId == invite.PlanId) is { } known)
            {
                if (known.IsMine) { if (pasted) Notice = "That's your own plan."; return; }
                var moved = known.StartsAt != invite.StartsAt;
                await Planner.AcceptAsync(invite, known.Fetch, known.IsPrivate);
                if (hidden != isPrivate) return;
                if (invite.Off) Toast?.Invoke(new ToastMessage("The watch party is off", known.Title));
                else if (moved) Toast?.Invoke(new ToastMessage("The watch party moved", $"{known.Title}: {Day(invite.StartsAt)}"));
                if (pasted) Notice = invite.Off ? "That party was called off." : "Your plan is up to date.";
                return;
            }
        if (invite.Off || invite.StartsAt < DateTime.UtcNow.AddHours(-8))
        {
            if (pasted) Notice = invite.Off ? "That party was called off." : "That party is over.";
            return;
        }
        if (Invites.FirstOrDefault(i => i.Invite.PlanId == invite.PlanId) is { } old) Invites.Remove(old);
        else if (!pasted && _declined.Contains(invite.PlanId)) return;
        Invites.Add(new PartyInviteVm(invite));
        this.RaisePropertyChanged(nameof(HasInvites));
    }

    private async Task AcceptInviteAsync(PartyInviteVm vm)
    {
        if (Planner == null) return;
        await Planner.AcceptAsync(vm.Invite, vm.Fetch, IsPrivateMode?.Invoke() == true);
        Invites.Remove(vm);
        this.RaisePropertyChanged(nameof(HasInvites));
        Notice = vm.Fetch && !Planner.CanFetch ? "You're in. Missing episodes can't be downloaded by themselves until you add a source with a search (Settings, Sources)."
            : vm.Fetch ? "You're in. The episodes get ready by themselves; you'll hear when something's missing." : "You're in. You'll be reminded when it starts.";
    }

    private void Decline(PartyInviteVm vm)
    {
        _declined.Add(vm.Invite.PlanId);
        Invites.Remove(vm);
        this.RaisePropertyChanged(nameof(HasInvites));
    }

    private async Task LoadPlansAsync()
    {
        if (Planner == null) return;
        await ShowPlansAsync();
        if (_account is { IsSignedIn: true } && IsPrivateMode?.Invoke() != true)
            foreach (var invite in await _account.GetFriendPlansAsync()) await ReceiveAsync(invite, pasted: false);
    }

    private async Task ShowPlansAsync()
    {
        if (Planner == null) return;
        try
        {
            var plans = await Planner.ListAsync(IsPrivateMode?.Invoke() == true);
            Plans.Clear();
            foreach (var p in plans) Plans.Add(new PartyPlanVm(p, Planner.EpisodesOf(p)));
            this.RaisePropertyChanged(nameof(HasPlans));
        }
        catch (Exception ex) { _log.LogDebug(ex, "The plans couldn't be read"); }
    }

    private void OnPlanNotice(PartyPlan plan, PlanNotice notice)
    {
        if (plan.IsPrivate && IsPrivateMode?.Invoke() != true) return;
        if (InRoom && _plan?.PlanId == plan.PlanId) return;
        var (title, text) = notice switch
        {
            PlanNotice.Ready => ("Ready for the watch party", $"{plan.Title}: everything is here. {Day(plan.StartsAt)}."),
            PlanNotice.Missing => ("Not everything is here yet", $"{plan.Title} starts {Day(plan.StartsAt).ToLowerInvariant()}. Have a look at Watch party."),
            PlanNotice.Soon => ("The watch party starts soon", $"{plan.Title}, {plan.StartsAt.ToLocalTime():HH:mm}. {(plan.IsMine ? "Open the room so people can sit down." : "")}".Trim()),
            _ => ("It's time for the watch party", plan.Title),
        };
        var canGo = notice is PlanNotice.Soon or PlanNotice.Starting;
        Toast?.Invoke(new ToastMessage(title, text, notice == PlanNotice.Missing ? ToastKind.Bad : ToastKind.Good, canGo ? (plan.IsMine ? "Open the room" : "Join") : "Show",
            ReactiveCommand.CreateFromTask(async () => { GoThere?.Invoke(); if (canGo) await GoAsync(plan); })));
        Notify?.Invoke(title, text);
    }

    // ── When it's time ─────────────────────────────────────────────

    private async Task GoAsync(PartyPlan plan)
    {
        if (PartyCode.Parse(plan.Code) is not { } code) return;
        if (InRoom) { if (_plan?.PlanId == plan.PlanId) return; await LeaveAsync(); }
        IsBusy = true;
        Notice = null;
        try
        {
            if (string.IsNullOrWhiteSpace(MyName)) MyName = plan.IsMine ? plan.HostName : "Guest";
            if (!plan.IsMine)
            {
                _plan = plan;
                await EnterAsync(new PartySession(LineTo(code), code, MyName, false) { WaitsForHost = true });
                return;
            }
            _myFile = await FindAsync(plan.MalId, plan.Title, plan.FirstEpisode);
            var media = new PartyMedia { Title = plan.Title, MalId = plan.MalId, Episode = plan.FirstEpisode, FileName = _myFile == null ? null : Path.GetFileName(_myFile) };
            _plan = plan;
            var room = new PartySession(LineTo(code), code, MyName, true, media);
            await EnterAsync(room);
            var left = (plan.StartsAt - DateTime.UtcNow).TotalSeconds;
            await room.ChangeMediaAsync(media, Math.Max(20, left), needsCompany: true);
            if (ShareOnline) await SetSharingAsync(true);
            if (_account is { IsSignedIn: true } && !plan.IsPrivate)
                _announced = await _account.AnnouncePartyAsync(code.ToString(), plan.Title, plan.MalId, plan.FirstEpisode);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't open a planned party");
            await CloseAsync();
            Notice = "The party server didn't answer. Check your connection and try again.";
        }
        finally { IsBusy = false; }
    }

    /// <summary>In the room before its host: said on the screen instead of a black hole.</summary>
    public bool ShowEarly => InRoom && !IsHost && _room!.Media == null;
    public string EarlyText => _plan is { } p && _room is { HasHost: false }
        ? $"{p.HostName} opens the room shortly before {p.StartsAt.ToLocalTime():HH:mm}. It begins here by itself."
        : "One moment, the host is telling us what's on.";

    /// <summary>The evening has as many episodes as were planned; the room itself stays open.</summary>
    private bool EndsWith(int episode)
    {
        if (_plan is not { } plan || episode < plan.LastEpisode) return false;
        if (Planner != null) _ = Planner.CloseAsync(plan);
        return true;
    }

    /// <summary>"Today, 21:00", "Tomorrow, 21:00", "Saturday 2 January, 21:00", in the time here.</summary>
    internal static string Day(DateTime utc)
    {
        var at = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        var day = (at.Date - DateTime.Today).Days switch { 0 => "Today", 1 => "Tomorrow", _ => at.ToString("dddd d MMMM", CultureInfo.CurrentCulture) };
        return $"{day}, {at:HH:mm}";
    }
}
