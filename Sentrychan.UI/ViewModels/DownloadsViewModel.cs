using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Cleanup;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.UI.Services;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Unit = System.Reactive.Unit;

namespace Sentrychan.UI.ViewModels;

/// <summary>What a row looks like and which buttons it has.</summary>
public enum DownloadPhase { Running, Stuck, Waiting, Paused, Done, Failed }

/// <summary>One download: what the database knows, with the engine's live numbers laid over it.</summary>
public class DownloadJobRowVm : ViewModelBase
{
    public DownloadJob Job { get; private set; }
    private BackendStatus? _live;
    private int _place;

    public DownloadJobRowVm(DownloadJob job) => Job = job;

    public int Id => Job.Id;
    public string? Handle => Job.TorrentHash;
    public string SeriesTitle => Job.Series?.Title ?? (string.IsNullOrEmpty(Job.RssTitle) ? "Unknown download" : Job.RssTitle);
    public string? PosterPath => Job.Series?.PosterPath;
    public string EpisodeLabel => Job.EpisodeNumber > 0 ? $"EP {Job.EpisodeNumber}" : Job.SeriesId is > 0 ? "BATCH" : "FILE";
    public string? ReleaseName => Job.Series != null && !string.IsNullOrEmpty(Job.RssTitle) ? Job.RssTitle : null;
    public string DownloadLink => Job.DownloadLink;
    public string? FilePath => Job.FinalFilePath;

    public DownloadPhase Phase => Job.Status switch
    {
        JobStatus.Completed => DownloadPhase.Done,
        JobStatus.Failed => DownloadPhase.Failed,
        JobStatus.Pending => Job.IsPaused ? DownloadPhase.Paused : DownloadPhase.Waiting,
        _ => _live?.StalledSince != null ? DownloadPhase.Stuck : DownloadPhase.Running,
    };

    public bool IsUnfinished => Phase is not (DownloadPhase.Done or DownloadPhase.Failed);
    public bool ShowBar => IsUnfinished && ProgressPercent > 0;
    public double ProgressPercent => _live?.ProgressPercent ?? Job.Progress;
    public string ProgressText => IsUnfinished && (ProgressPercent > 0 || Phase == DownloadPhase.Running) ? $"{Math.Floor(ProgressPercent):0}%" : "";

    public bool CanPause => Phase is DownloadPhase.Running or DownloadPhase.Stuck or DownloadPhase.Waiting;
    public bool CanResume => Phase == DownloadPhase.Paused;
    public bool CanGoFirst => Phase == DownloadPhase.Waiting && _place > 1;
    public bool CanRetry => Phase == DownloadPhase.Failed;
    public bool CanFindAnother => Phase is DownloadPhase.Stuck or DownloadPhase.Failed && Job.SeriesId is > 0;
    public bool CanPlay => Phase == DownloadPhase.Done && FilePath is { } f && System.IO.File.Exists(f);
    public bool CanOpenFolder => Phase == DownloadPhase.Done && !string.IsNullOrEmpty(FilePath);
    public string RemoveLabel => IsUnfinished ? "Cancel" : "Remove";

    public bool IsStuck => Phase == DownloadPhase.Stuck;
    public bool IsFailed => Phase == DownloadPhase.Failed;
    public bool IsDone => Phase == DownloadPhase.Done;

    /// <summary>What's happening, in words: why it isn't moving matters more than that it isn't.</summary>
    public string StateText
    {
        get
        {
            switch (Phase)
            {
                case DownloadPhase.Done:
                    var done = $"Finished {When(Job.CompletedAt ?? Job.CreatedAt)}";
                    return string.IsNullOrEmpty(Job.FailureReason) ? done : $"{done} · {Job.FailureReason}";
                case DownloadPhase.Failed:
                    return string.IsNullOrEmpty(Job.FailureReason) ? "Didn't work." : Job.FailureReason;
                case DownloadPhase.Paused:
                    return "Paused";
                case DownloadPhase.Waiting when !string.IsNullOrEmpty(Job.FailureReason):
                    return Job.FailureReason;
                case DownloadPhase.Waiting:
                    return _place <= 1 ? "Next in line" : $"Waiting, {Ordinal(_place)} in line";
                case DownloadPhase.Stuck:
                    var since = $"since {When(_live!.StalledSince!.Value)}";
                    return _live.Seeds is > 0
                        ? $"Stuck {since}. {_live.Seeds} sharing it, but nothing arrives. Still trying."
                        : $"Stuck {since}: nobody is sharing it right now. Still trying.";
                default:
                    if (_live == null) return "Starting…";
                    if (_live.State == BackendState.Checking) return ProgressPercent > 0 ? "Checking what's already here…" : "Getting the file list…";
                    var parts = new List<string>();
                    parts.Add(_live.SpeedBps > 0 ? FormatSpeed(_live.SpeedBps) : "Looking for people sharing it…");
                    if (_live.SpeedBps > 0 && _live.EtaSeconds > 0) parts.Add($"{FormatEta(_live.EtaSeconds)} left");
                    if (_live.Seeds is > 0) parts.Add($"{_live.Seeds} sharing");
                    if (_live.TotalSizeBytes is > 0) parts.Add(FormatSize(_live.TotalSizeBytes.Value));
                    return string.Join(" · ", parts);
            }
        }
    }

    public void Update(DownloadJob job, int place)
    {
        Job = job;
        _place = place;
        this.RaisePropertyChanged(string.Empty);
    }

    public void Update(BackendStatus? live)
    {
        if (_live == null && live == null) return;
        _live = live;
        this.RaisePropertyChanged(string.Empty);
    }

    public static string FormatSpeed(long bps) => bps switch
    {
        <= 0 => string.Empty,
        >= 1_048_576 => $"{bps / 1_048_576.0:F1} MB/s",
        >= 1_024 => $"{bps / 1_024.0:F0} KB/s",
        _ => $"{bps} B/s",
    };

    private static string FormatSize(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F1} GB" : $"{b / (double)(1L << 20):F0} MB";

    private static string FormatEta(int seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalDays >= 2 ? $"{t.TotalDays:0} days" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
            : t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.Seconds} s";
    }

    private static string When(DateTime utc)
    {
        var t = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        return t.Date == DateTime.Today ? t.ToString("HH:mm") : t.Date == DateTime.Today.AddDays(-1) ? $"yesterday {t:HH:mm}" : t.ToString("d MMM");
    }

    private static string Ordinal(int n) => n + (n % 100 is >= 11 and <= 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });
}

/// <summary>One of the page's filters, with how many it holds.</summary>
public class DownloadFilterVm(string name, Func<DownloadPhase, bool> holds) : ViewModelBase
{
    public string Name { get; } = name;
    public Func<DownloadPhase, bool> Holds { get; } = holds;
    private int _count;
    public int Count { get => _count; set => this.RaiseAndSetIfChanged(ref _count, value); }
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => this.RaiseAndSetIfChanged(ref _isSelected, value); }
}

/// <summary>
/// The Downloads page. It shows the queue and asks it for things; what runs, waits or is held is only
/// ever decided by <see cref="DownloadQueueManager"/>.
/// </summary>
public class DownloadsViewModel : ViewModelBase
{
    private readonly IDbContextFactory<AppDbContext>? _dbFactory;
    private readonly DownloadQueueManager? _queue;
    private readonly IDownloadBackendRouter? _router;
    private readonly Avalonia.Threading.DispatcherTimer? _timer;
    private bool _polling;
    private int _loading;

    private readonly List<DownloadJobRowVm> _all = [];

    /// <summary>The rows of the chosen filter, unfinished ones first and in the order they'll run.</summary>
    public ObservableCollection<DownloadJobRowVm> Rows { get; } = [];

    public IReadOnlyList<DownloadFilterVm> Filters { get; } =
    [
        new("All", _ => true) { IsSelected = true },
        new("Running", p => p is DownloadPhase.Running or DownloadPhase.Stuck),
        new("Waiting", p => p is DownloadPhase.Waiting or DownloadPhase.Paused),
        new("Finished", p => p == DownloadPhase.Done),
        new("Failed", p => p == DownloadPhase.Failed),
    ];

    private DownloadFilterVm Filter => Filters.First(f => f.IsSelected);

    private string _summary = "Nothing is downloading.";
    public string Summary { get => _summary; private set => this.RaiseAndSetIfChanged(ref _summary, value); }

    /// <summary>For the sidebar: how many are running or waiting; null when none.</summary>
    private string? _badge;
    public string? Badge { get => _badge; private set => this.RaiseAndSetIfChanged(ref _badge, value); }

    private bool _canPauseAll, _canResumeAll;
    public bool CanPauseAll { get => _canPauseAll; private set => this.RaiseAndSetIfChanged(ref _canPauseAll, value); }
    public bool CanResumeAll { get => _canResumeAll; private set => this.RaiseAndSetIfChanged(ref _canResumeAll, value); }

    public bool HasRows => Rows.Count > 0;
    public bool IsEmpty => Rows.Count == 0;
    /// <summary>Anything that's over, under any filter: what a quick clean looks through.</summary>
    public bool HasRecords => _all.Any(r => !r.IsUnfinished);
    public string EmptyTitle => _all.Count == 0 ? "All quiet in here." : $"Nothing {Filter.Name.ToLowerInvariant()}.";
    public string EmptyText => _all.Count == 0
        ? "Episodes show up here as soon as they start downloading. You can also hand me a torrent or magnet link of your own."
        : "Pick another filter to see the rest.";
    public string DeleteAllLabel => Filter.Name == "All" ? "Delete all records" : $"Delete all {Filter.Name.ToLowerInvariant()}";

    /// <summary>Set by the main window: looks for a different release of a stuck or failed download.</summary>
    public Func<DownloadJob, Task>? FindAnother { get; set; }
    /// <summary>Set by the main window: the dialog for the user's own torrents and magnets.</summary>
    public Func<Task>? AddOwn { get; set; }
    /// <summary>Set by the main window: a short message in the corner.</summary>
    public Action<string, string>? Tell { get; set; }

    public ReactiveCommand<Unit, Unit> LoadJobsCommand { get; }
    public ReactiveCommand<DownloadFilterVm, Unit> FilterCommand { get; }
    public ReactiveCommand<Unit, Unit> PauseAllCommand { get; }
    public ReactiveCommand<Unit, Unit> ResumeAllCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteAllCommand { get; }
    public ReactiveCommand<Unit, Unit> QuickCleanCommand { get; }
    public ReactiveCommand<Unit, Unit> AddOwnCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> PauseCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> ResumeCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> GoFirstCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> RetryCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> FindAnotherCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> RemoveCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> PlayCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> OpenFolderCommand { get; }
    public ReactiveCommand<DownloadJobRowVm, Unit> CopyLinkCommand { get; }

    public DownloadsViewModel(IDbContextFactory<AppDbContext>? dbFactory, DownloadQueueManager? queue, IDownloadBackendRouter? router = null)
    {
        _dbFactory = dbFactory;
        _queue = queue;
        _router = router;

        LoadJobsCommand = ReactiveCommand.CreateFromTask(LoadJobsAsync);
        FilterCommand = ReactiveCommand.Create<DownloadFilterVm>(chosen =>
        {
            foreach (var f in Filters) f.IsSelected = f == chosen;
            ShowRows();
        });
        PauseAllCommand = ReactiveCommand.CreateFromTask(() => _queue!.PauseAsync(_all.Where(r => r.CanPause).Select(r => r.Id).ToList()));
        ResumeAllCommand = ReactiveCommand.CreateFromTask(() => _queue!.ResumeAsync(_all.Where(r => r.CanResume).Select(r => r.Id).ToList()));
        DeleteAllCommand = ReactiveCommand.CreateFromTask(DeleteAllAsync);
        QuickCleanCommand = ReactiveCommand.CreateFromTask(QuickCleanAsync);
        AddOwnCommand = ReactiveCommand.CreateFromTask(() => AddOwn?.Invoke() ?? Task.CompletedTask);
        PauseCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => _queue!.PauseAsync([r.Id]));
        ResumeCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => _queue!.ResumeAsync([r.Id]));
        GoFirstCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => _queue!.MoveToTopAsync(r.Id));
        RetryCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => _queue!.RetryAsync([r.Id]));
        FindAnotherCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => FindAnother?.Invoke(r.Job) ?? Task.CompletedTask);
        RemoveCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => _queue!.RemoveAsync([r.Id]));
        PlayCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(r => PlayerLauncher.PlayFileAsync(r.FilePath!, r.Job.SeriesId, r.Job.EpisodeNumber));
        OpenFolderCommand = ReactiveCommand.Create<DownloadJobRowVm>(r => ShellLauncher.Reveal(r.FilePath));
        CopyLinkCommand = ReactiveCommand.CreateFromTask<DownloadJobRowVm>(CopyLinkAsync);

        if (_queue != null)
            _queue.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = LoadJobsAsync());

        // Runs while the window is hidden too: the tray icon shows the same numbers. Reading them
        // is a look at the engine's own state, nothing goes over the network.
        if (_router != null)
        {
            _timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += async (_, _) => await PollAsync();
            _timer.Start();
        }
    }

    private async Task LoadJobsAsync()
    {
        if (_dbFactory == null) return;
        var turn = ++_loading;
        await using var db = await _dbFactory.CreateDbContextAsync();
        var jobs = await db.DownloadJobs.AsNoTracking().Include(j => j.Series).ToListAsync();
        if (turn != _loading) return; // a later one is already on its way

        // Private (secret-mode) downloads are listed only while secret mode is on.
        if ((App.Services?.GetService(typeof(ISecretModeService)) as ISecretModeService)?.IsSecretModeActive != true)
        {
            var vault = App.Services?.GetService(typeof(Core.Vault.VaultService)) as Core.Vault.VaultService;
            jobs = jobs.Where(j => j.RssTitle != Core.Vault.Privacy.Placeholder && vault?.IsPrivateDownload(j.TorrentHash) != true).ToList();
        }

        var waiting = jobs.Where(j => j.Status == JobStatus.Pending && !j.IsPaused).OrderBy(j => j.QueueOrder).ThenBy(j => j.Id).Select(j => j.Id).ToList();
        var ordered = jobs
            .OrderBy(j => j.Status switch { JobStatus.Downloading => 0, JobStatus.Pending when !j.IsPaused => 1, JobStatus.Pending => 2, JobStatus.Failed => 3, _ => 4 })
            .ThenBy(j => j.Status is JobStatus.Downloading or JobStatus.Pending ? j.QueueOrder.Ticks : -(j.CompletedAt ?? j.CreatedAt).Ticks)
            .ToList();

        var known = _all.ToDictionary(r => r.Id);
        _all.Clear();
        foreach (var job in ordered)
        {
            var row = known.GetValueOrDefault(job.Id) ?? new DownloadJobRowVm(job);
            row.Update(job, waiting.IndexOf(job.Id) + 1);
            if (job.Status != JobStatus.Downloading) row.Update(live: null);
            _all.Add(row);
        }
        ShowRows();
        await PollAsync();
    }

    /// <summary>Brings the list on screen in line without rebuilding it: rows that stay keep their place and focus.</summary>
    private void ShowRows()
    {
        var want = _all.Where(r => Filter.Holds(r.Phase)).ToList();
        foreach (var gone in Rows.Except(want).ToList()) Rows.Remove(gone);
        for (var i = 0; i < want.Count; i++)
        {
            var at = Rows.IndexOf(want[i]);
            if (at < 0) Rows.Insert(i, want[i]);
            else if (at != i) Rows.Move(at, i);
        }
        foreach (var f in Filters) f.Count = _all.Count(r => f.Holds(r.Phase));
        foreach (var name in new[] { nameof(HasRows), nameof(HasRecords), nameof(IsEmpty), nameof(EmptyTitle), nameof(EmptyText), nameof(DeleteAllLabel) })
            this.RaisePropertyChanged(name);
        Summarise();
    }

    private void Summarise(long speed = 0)
    {
        var running = _all.Count(r => r.Phase is DownloadPhase.Running or DownloadPhase.Stuck);
        var stuck = _all.Count(r => r.Phase == DownloadPhase.Stuck);
        var waiting = _all.Count(r => r.Phase == DownloadPhase.Waiting);
        var paused = _all.Count(r => r.Phase == DownloadPhase.Paused);

        var parts = new List<string>();
        if (running > 0) parts.Add($"{running} downloading{(speed > 0 ? " at " + DownloadJobRowVm.FormatSpeed(speed) : "")}");
        if (stuck > 0) parts.Add($"{stuck} stuck");
        if (waiting > 0) parts.Add($"{waiting} waiting");
        if (paused > 0) parts.Add($"{paused} paused");
        Summary = parts.Count == 0 ? "Nothing is downloading." : string.Join(" · ", parts);
        Badge = running + waiting > 0 ? (running + waiting).ToString() : null;
        CanPauseAll = running + waiting > 0;
        CanResumeAll = paused > 0;
    }

    private async Task PollAsync()
    {
        if (_polling || _router == null) return;
        _polling = true;
        try
        {
            var live = new Dictionary<string, BackendStatus>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in await _router.Active.GetAllStatusAsync())
                if (!string.IsNullOrEmpty(s.Handle)) live[s.Handle] = s;

            // A torrent added again later (a repair, a retry) carries the hash of its earlier rows:
            // only the unfinished one is that transfer.
            var phases = _all.Select(r => r.Phase).ToList();
            foreach (var row in _all.Where(r => r.Job.Status == JobStatus.Downloading))
                row.Update(row.Handle != null ? live.GetValueOrDefault(row.Handle) : null);

            var active = _all.Where(r => r.Phase is DownloadPhase.Running or DownloadPhase.Stuck).ToList();
            if (!phases.SequenceEqual(_all.Select(r => r.Phase))) ShowRows();
            Summarise(active.Sum(r => r.Handle != null && live.TryGetValue(r.Handle, out var s) ? s.SpeedBps : 0));
            TrayService.SetDownloadStatus(active.Count, active.Count > 0 ? active.Average(r => r.ProgressPercent) : 0);
        }
        catch { /* the engine is restarting; the next look finds it */ }
        finally { _polling = false; }
    }

    private async Task DeleteAllAsync()
    {
        var rows = _all.Where(r => Filter.Holds(r.Phase)).ToList();
        if (rows.Count == 0 || _queue == null) return;
        var open = rows.Count(r => r.IsUnfinished);
        var over = rows.Count - open;
        const string stays = "Episodes in your library stay where they are.";
        if (open == 0)
        {
            var which = Filter.Name == "All" ? "" : Filter.Name.ToLowerInvariant() + " ";
            if (!await ConfirmDialog.AskAsync($"Delete {Count(over, which + "record")}?", $"They only leave this list. {stays}", "Delete all", danger: true)) return;
        }
        else if (over == 0)
        {
            if (!await ConfirmDialog.AskAsync($"Cancel {Count(open, "download")}?", $"The partial files are deleted. {stays}", "Cancel all", danger: true)) return;
        }
        else
        {
            // Clearing the list shouldn't quietly throw away half an episode.
            var answer = await ConfirmDialog.ChooseAsync($"Delete {Count(rows.Count, "record")}?",
                $"{Count(open, "download")} {(open == 1 ? "isn't" : "aren't")} finished. Deleting everything cancels {(open == 1 ? "it" : "them")} and deletes the partial files. {stays}",
                "Delete everything", instead: "Keep unfinished");
            if (answer == ConfirmAnswer.No) return;
            if (answer == ConfirmAnswer.Instead) rows = rows.Where(r => !r.IsUnfinished).ToList();
        }
        await _queue.RemoveAsync(rows.Select(r => r.Id).ToList());
    }

    /// <summary>Removes the records that have served their purpose, whatever filter is chosen.</summary>
    private async Task QuickCleanAsync()
    {
        if (_queue == null || _dbFactory == null) return;
        // Only what the page may show: private downloads aren't mentioned, or counted, outside secret mode.
        var jobs = _all.Select(r => r.Job).ToList();
        string? library;
        await using (var db = await _dbFactory.CreateDbContextAsync())
            library = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "LibraryPath"))?.Value;
        var stale = await Task.Run(() => DownloadRecords.FindStale(jobs, library, DateTime.UtcNow));
        if (stale.Count == 0)
        {
            Tell?.Invoke("Nothing to clean", "Every record here is recent, and its file is still there.");
            return;
        }
        if (!await ConfirmDialog.AskAsync($"Remove {Count(stale.Count, "record")}?", DescribeStale(stale.Values), "Remove")) return;
        await _queue.RemoveAsync(stale.Keys.ToList());
        Tell?.Invoke("Downloads cleaned", $"{Count(stale.Count, "record")} removed.");
    }

    internal static string DescribeStale(IEnumerable<StaleReason> reasons)
    {
        var lines = reasons.GroupBy(r => r).OrderBy(g => g.Key).Select(g => $"{g.Count()} " + g.Key switch
        {
            StaleReason.FileGone => "whose file was moved or deleted",
            StaleReason.ListedTwice => "listed twice",
            StaleReason.Superseded => "that failed, then worked on another try",
            StaleReason.OldFailure => "that failed more than a week ago",
            _ => "finished more than a month ago",
        });
        return string.Join("\n", lines) + "\n\nThey leave this list and the show's download history. Your files stay, and so does everything still downloading.";
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    private static async Task CopyLinkAsync(DownloadJobRowVm row)
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard;
        if (clipboard == null || string.IsNullOrEmpty(row.DownloadLink)) return;
        try { await clipboard.SetTextAsync(row.DownloadLink); }
        catch { /* the clipboard can be locked by another app */ }
    }
}
