using ReactiveUI;
using Sentrychan.Core.Config;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using System;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

public class AccountViewModel : ViewModelBase
{
    private readonly IAccountService?       _account;
    private readonly ISeriesService?        _series;

    // ── Auth state ─────────────────────────────────────────────────
    private bool _isSignedIn;
    public bool IsSignedIn
    {
        get => _isSignedIn;
        set
        {
            this.RaiseAndSetIfChanged(ref _isSignedIn, value);
            this.RaisePropertyChanged(nameof(IsSignedOut));
            this.RaisePropertyChanged(nameof(AvatarInitials));
            this.RaisePropertyChanged(nameof(DisplayEmail));
            this.RaisePropertyChanged(nameof(DisplayName));
            this.RaisePropertyChanged(nameof(UserId));
        }
    }
    public bool IsSignedOut => !_isSignedIn;

    private AccountUser? _user;
    public AccountUser? User
    {
        get => _user;
        set
        {
            this.RaiseAndSetIfChanged(ref _user, value);
            IsSignedIn = value != null;
        }
    }

    public string AvatarInitials => _user?.Initials ?? "?";
    public string DisplayEmail   => _user?.Email    ?? string.Empty;
    public string DisplayName    => _user?.DisplayName ?? _user?.Email ?? string.Empty;
    /// <summary>Full user ID shown so friends can add by ID.</summary>
    public string UserId         => _user?.Id ?? string.Empty;

    // ── Supabase configuration state ───────────────────────────────
    public bool   IsSupabaseConfigured => SupabaseConfig.IsConfigured;
    public string NotConfiguredMessage => IsSupabaseConfigured
        ? string.Empty
        : "Supabase is not configured. Edit SupabaseConfig.cs to enable cloud sync.";

    // ── Sync state ─────────────────────────────────────────────────
    private bool _isSyncing;
    public bool IsSyncing
    {
        get => _isSyncing;
        set => this.RaiseAndSetIfChanged(ref _isSyncing, value);
    }

    private string _syncStatus = string.Empty;
    public string SyncStatus
    {
        get => _syncStatus;
        set => this.RaiseAndSetIfChanged(ref _syncStatus, value);
    }

    // ── Cloud library entries ──────────────────────────────────────
    public ObservableCollection<CloudSeriesEntry> CloudLibrary { get; } = new();

    private bool _hasCloudLibrary;
    public bool HasCloudLibrary
    {
        get => _hasCloudLibrary;
        set => this.RaiseAndSetIfChanged(ref _hasCloudLibrary, value);
    }

    // ── Friends tab ────────────────────────────────────────────────
    public ObservableCollection<FriendshipEntry> Friends         { get; } = new();
    public ObservableCollection<FriendshipEntry> PendingRequests { get; } = new();
    public ObservableCollection<ActivityEntry>   ActivityFeed    { get; } = new();

    private bool _hasFriends;
    public bool HasFriends
    {
        get => _hasFriends;
        set => this.RaiseAndSetIfChanged(ref _hasFriends, value);
    }

    private bool _hasPending;
    public bool HasPending
    {
        get => _hasPending;
        set => this.RaiseAndSetIfChanged(ref _hasPending, value);
    }

    private bool _hasActivity;
    public bool HasActivity
    {
        get => _hasActivity;
        set => this.RaiseAndSetIfChanged(ref _hasActivity, value);
    }

    private bool _isLoadingFriends;
    public bool IsLoadingFriends
    {
        get => _isLoadingFriends;
        set => this.RaiseAndSetIfChanged(ref _isLoadingFriends, value);
    }

    private string _friendsStatus = string.Empty;
    public string FriendsStatus
    {
        get => _friendsStatus;
        set => this.RaiseAndSetIfChanged(ref _friendsStatus, value);
    }

    private string _addFriendId = string.Empty;
    public string AddFriendId
    {
        get => _addFriendId;
        set => this.RaiseAndSetIfChanged(ref _addFriendId, value);
    }

    // ── Commands ───────────────────────────────────────────────────
    public ReactiveCommand<Unit, Unit> SignInWithGoogleCommand  { get; }
    public ReactiveCommand<Unit, Unit> SignOutCommand           { get; }
    public ReactiveCommand<Unit, Unit> SyncToCloudCommand       { get; }
    public ReactiveCommand<Unit, Unit> PullFromCloudCommand     { get; }
    public ReactiveCommand<Unit, Unit> LoadFriendsCommand       { get; }
    public ReactiveCommand<Unit, Unit> SendFriendRequestCommand { get; }
    public ReactiveCommand<FriendshipEntry, Unit> AcceptFriendCommand  { get; }
    public ReactiveCommand<FriendshipEntry, Unit> DeclineFriendCommand { get; }
    public ReactiveCommand<FriendshipEntry, Unit> RemoveFriendCommand { get; }

    /// <summary>Set by the window: says something to the user, on whichever screen they are.</summary>
    public Action<string, string>? Tell { get; set; }

    private const int ActivityShown = 12;

    // Design-time
    public AccountViewModel()
    {
        SignInWithGoogleCommand   = ReactiveCommand.Create(() => { });
        SignOutCommand            = ReactiveCommand.Create(() => { });
        SyncToCloudCommand        = ReactiveCommand.Create(() => { });
        PullFromCloudCommand      = ReactiveCommand.Create(() => { });
        LoadFriendsCommand        = ReactiveCommand.Create(() => { });
        SendFriendRequestCommand  = ReactiveCommand.Create(() => { });
        AcceptFriendCommand       = ReactiveCommand.Create<FriendshipEntry>(_ => { });
        DeclineFriendCommand      = ReactiveCommand.Create<FriendshipEntry>(_ => { });
        RemoveFriendCommand       = ReactiveCommand.Create<FriendshipEntry>(_ => { });
    }

    // Runtime
    public AccountViewModel(
        IAccountService account,
        ISeriesService series) : this()
    {
        _account       = account;
        _series        = series;

        User = account.CurrentUser;

        account.AuthStateChanged += user =>
        {
            // A restored session never loaded the friends; the list stayed empty until "Refresh".
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { User = user; if (user != null) _ = LoadFriendsAsync(); });
        };

        // Realtime push handlers — all touch observable collections, so hop
        // to the UI thread. Silent no-ops if the events never fire (Supabase
        // unreachable etc.).
        account.FriendRequestReceived += entry => OnUi(async () =>
        {
            // The pushed row has no name in it; the list does.
            await LoadFriendsAsync();
            var name = PendingRequests.FirstOrDefault(p => p.Id == entry.Id)?.FriendDisplayName ?? "Someone";
            Tell?.Invoke("Friend request", $"{name} wants to be friends. Answer on the watch party page.");
        });
        account.FriendRequestAccepted += _ => OnUi(async () =>
        {
            // Cheapest correct thing: re-fetch friends (small list).
            await LoadFriendsAsync();
        });
        account.ActivityReceived += entry => OnUi(async () =>
        {
            var friend = Friends.FirstOrDefault(f => _account?.CurrentUser is { } me && f.PeerIdFor(me.Id) == entry.UserId);
            entry.AuthorDisplayName ??= friend?.FriendDisplayName;
            ActivityFeed.Insert(0, entry);
            HasActivity = true;
            while (ActivityFeed.Count > ActivityShown) ActivityFeed.RemoveAt(ActivityFeed.Count - 1);
            await Task.CompletedTask;
        });
        SignInWithGoogleCommand   = ReactiveCommand.CreateFromTask(SignInWithGoogleAsync);
        SignOutCommand            = ReactiveCommand.CreateFromTask(SignOutAsync);
        SyncToCloudCommand        = ReactiveCommand.CreateFromTask(SyncToCloudAsync);
        PullFromCloudCommand      = ReactiveCommand.CreateFromTask(PullFromCloudAsync);
        LoadFriendsCommand        = ReactiveCommand.CreateFromTask(LoadFriendsAsync);
        SendFriendRequestCommand  = ReactiveCommand.CreateFromTask(SendFriendRequestAsync);
        AcceptFriendCommand       = ReactiveCommand.CreateFromTask<FriendshipEntry>(AcceptAsync);
        DeclineFriendCommand      = ReactiveCommand.CreateFromTask<FriendshipEntry>(DeclineAsync);
        RemoveFriendCommand       = ReactiveCommand.CreateFromTask<FriendshipEntry>(RemoveAsync);
    }

    private static void OnUi(Func<Task> work) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () => { try { await work(); } catch { } });

    // ── Auth ───────────────────────────────────────────────────────

    private async Task SignInWithGoogleAsync(CancellationToken ct)
    {
        if (_account == null) return;
        SyncStatus = "Opening browser for Google login…";
        var user = await _account.SignInWithGoogleAsync(ct);
        SyncStatus = user != null ? $"Signed in as {user.Email}" : "Sign-in cancelled or failed";
        if (user != null) await LoadFriendsAsync(ct);
    }

    private async Task SignOutAsync(CancellationToken ct)
    {
        if (_account == null) return;
        await _account.SignOutAsync(ct);
        CloudLibrary.Clear();
        Friends.Clear();
        PendingRequests.Clear();
        ActivityFeed.Clear();
        HasCloudLibrary = HasFriends = HasPending = HasActivity = false;
        SyncStatus = "Signed out";
    }

    // ── Library sync ──────────────────────────────────────────────

    private async Task SyncToCloudAsync(CancellationToken ct)
    {
        if (_account == null || _series == null) return;
        IsSyncing  = true;
        SyncStatus = "Syncing library to cloud…";
        try
        {
            var all = await _series.GetAllAsync(ct);
            await _account.SyncLibraryToCloudAsync(all, ct);
            SyncStatus = $"Synced {all.Count} series  ·  {DateTime.Now:HH:mm}";
        }
        catch (Exception ex) { SyncStatus = $"Sync failed: {ex.Message}"; }
        finally { IsSyncing = false; }
    }

    private async Task PullFromCloudAsync(CancellationToken ct)
    {
        if (_account == null) return;
        IsSyncing  = true;
        SyncStatus = "Pulling library from cloud…";
        try
        {
            var entries = await _account.PullLibraryFromCloudAsync(ct);
            CloudLibrary.Clear();
            foreach (var e in entries) CloudLibrary.Add(e);
            HasCloudLibrary = CloudLibrary.Count > 0;
            SyncStatus = HasCloudLibrary
                ? $"Pulled {entries.Count} series from cloud"
                : "No cloud library found";
        }
        catch (Exception ex) { SyncStatus = $"Pull failed: {ex.Message}"; }
        finally { IsSyncing = false; }
    }

    // ── Friends ────────────────────────────────────────────────────

    private async Task LoadFriendsAsync(CancellationToken ct = default)
    {
        if (_account == null || !IsSignedIn) return;
        IsLoadingFriends = true;
        FriendsStatus    = "Loading…";
        try
        {
            var friends  = await _account.GetFriendsAsync(ct);
            var pending  = await _account.GetPendingRequestsAsync(ct);
            var activity = await _account.GetActivityFeedAsync(ct);

            Friends.Clear();
            foreach (var f in friends.OrderBy(f => f.FriendDisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                var peer = _account.CurrentUser is { } me ? f.PeerIdFor(me.Id) : "";
                f.LastSeen = activity.FirstOrDefault(a => a.UserId == peer) is { } last ? $"Last {last.Summary}" : null;
                Friends.Add(f);
            }

            PendingRequests.Clear();
            foreach (var p in pending) PendingRequests.Add(p);

            ActivityFeed.Clear();
            foreach (var a in activity.Where(a => a.UserId != _account.CurrentUser?.Id).Take(ActivityShown)) ActivityFeed.Add(a);

            HasFriends  = Friends.Count > 0;
            HasPending  = PendingRequests.Count > 0;
            HasActivity = ActivityFeed.Count > 0;
            FriendsStatus = string.Empty;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Friends] load failed: {ex}");
            FriendsStatus = "Couldn't load your friends. Check your connection and refresh.";
        }
        finally { IsLoadingFriends = false; }
    }

    private async Task SendFriendRequestAsync(CancellationToken ct)
    {
        if (_account == null || string.IsNullOrWhiteSpace(AddFriendId)) return;
        FriendsStatus = "Sending request…";
        try
        {
            var who = AddFriendId.Trim();
            var result = who.Contains('@')
                ? await _account.SendFriendRequestAsync(who, ct)
                : Guid.TryParse(who, out _) ? await _account.SendFriendRequestByIdAsync(who, ct) : "That's neither an ID nor an email address.";
            FriendsStatus = result switch
            {
                "pending" => "Request sent. They'll show up here once they accept.",
                "already-sent" => "You've already asked them.",
                null => "That didn't work. Check the ID, or ask them to send you theirs.",
                _ => result,
            };
            if (result is "pending" or "already-sent") AddFriendId = string.Empty;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Friends] request failed: {ex}");
            FriendsStatus = "That didn't work. Check your connection.";
        }
    }

    private async Task AcceptAsync(FriendshipEntry entry, CancellationToken ct)
    {
        if (_account == null || entry.Id == null) return;
        await _account.AcceptFriendRequestAsync(entry.Id, ct);
        await LoadFriendsAsync(ct);
    }

    private async Task RemoveAsync(FriendshipEntry entry, CancellationToken ct)
    {
        if (_account == null || entry.Id == null) return;
        await _account.DeclineFriendRequestAsync(entry.Id, ct);
        Friends.Remove(entry);
        HasFriends = Friends.Count > 0;
    }

    private async Task DeclineAsync(FriendshipEntry entry, CancellationToken ct)
    {
        if (_account == null || entry.Id == null) return;
        await _account.DeclineFriendRequestAsync(entry.Id, ct);
        PendingRequests.Remove(entry);
        HasPending = PendingRequests.Count > 0;
    }
}
