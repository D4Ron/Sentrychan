using Avalonia.Controls;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Events;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unit = System.Reactive.Unit;
using Sentrychan.Core.Services;
using System.IO;
using Sentrychan.UI.Services;
using Sentrychan.UI.Interfaces;
using System.Windows.Input;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sentrychan.Core;

namespace Sentrychan.UI.ViewModels;

// What the app tells the user: toasts, the undo for a moved file, and the inbox of downloads waiting for a yes.
public partial class MainWindowViewModel
{
    // Undo state for episode number updates triggered by file movement
    private UndoableEpisodeUpdateEvent? _pendingUndo;

    // Messages for the corner of the window (Controls/ToastHost).
    private readonly System.Reactive.Subjects.Subject<Controls.ToastMessage> _toastRequest = new();
    public IObservable<Controls.ToastMessage> ToastRequest => _toastRequest.AsObservable();

    /// <summary>Show a short message. Safe to call from any thread. Without a kind, the title decides its mood.</summary>
    public void ShowToast(string title, string body, Controls.ToastKind? kind = null) =>
        ShowToast(new Controls.ToastMessage(title, body, kind ?? Controls.ToastMessage.Guess(title)));

    public void ShowToast(Controls.ToastMessage message) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _toastRequest.OnNext(message));

    /// <summary>
    /// Central notification gate. Respects the user's notification level (Off / Important
    /// / All) and Windows-vs-in-app preference. "Important" events (episode/chapter added,
    /// download complete) can fire Windows toasts; routine events stay in-app and only at
    /// the "All" level. Everything used to call TrayService.ShowNotification directly,
    /// which — combined with multiple instances — is what made notifications feel spammy.
    /// </summary>
    public void NotifyUser(string title, string body, bool important)
    {
        if (!Sentrychan.Core.Services.NotificationSettings.ShouldShow(important)) return;

        if (Sentrychan.Core.Services.NotificationSettings.ToWindows(important))
            TrayService.ShowNotification(title, body);
        else
            ShowToast(title, body);
    }

    // ── Unmatched-file notification banner ────────────────────────

    /// <summary>
    /// Episodes awaiting user confirmation before downloading.
    /// Populated when AutoDownload=false on the series.
    /// </summary>
    public ObservableCollection<DownloadConfirmVm> PendingConfirms { get; } = [];

    public bool HasPendingConfirms => PendingConfirms.Count > 0;

    /// <summary>
    /// Whether the floating "New Episodes" inbox shows its full list (true) or is
    /// collapsed to just its header bar (false). Toggled from the inbox header.
    /// </summary>
    private bool _isPendingInboxExpanded = true;
    public bool IsPendingInboxExpanded
    {
        get => _isPendingInboxExpanded;
        set => this.RaiseAndSetIfChanged(ref _isPendingInboxExpanded, value);
    }

    /// <summary>User hid the inbox entirely; a small pill offers to reopen it.</summary>
    private bool _isInboxHidden;
    public bool IsInboxHidden
    {
        get => _isInboxHidden;
        set
        {
            this.RaiseAndSetIfChanged(ref _isInboxHidden, value);
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    // The floating inbox is bottom-right where the quiz/reader put their controls — hide it there.
    public bool InboxVisible => HasPendingConfirms && !IsInboxHidden && !IsShowingQuiz && !IsShowingBattle && !IsShowingMangaReader;
    public bool InboxPillVisible => HasPendingConfirms && IsInboxHidden && !IsShowingQuiz && !IsShowingBattle && !IsShowingMangaReader;

    // New episodes of private shows wait here until secret mode is on.
    private readonly List<DownloadConfirmVm> _privateConfirms = [];

    private bool IsPrivateSeries(int id) => _allSeries.FirstOrDefault(s => s.Id == id)?.IsCensored == true;

    private void SortInbox()
    {
        if (IsSecretMode)
        {
            foreach (var card in _privateConfirms) PendingConfirms.Add(card);
            _privateConfirms.Clear();
        }
        else
            foreach (var card in PendingConfirms.Where(c => IsPrivateSeries(c.SeriesId)).ToList())
            {
                PendingConfirms.Remove(card);
                _privateConfirms.Add(card);
            }
        RaiseInbox();
    }

    private void RaiseInbox()
    {
        this.RaisePropertyChanged(nameof(HasPendingConfirms));
        this.RaisePropertyChanged(nameof(InboxVisible));
        this.RaisePropertyChanged(nameof(InboxPillVisible));
    }

    /// <summary>One toast per enqueue outcome, so a refused duplicate is never silent.</summary>
    public void ToastEnqueue(Sentrychan.Core.Services.EnqueueOutcome outcome, string what)
    {
        if (outcome.Accepted)
            ShowToast(outcome.Reason == null ? "Download started" : "Download queued", what);
        else if (outcome.IsDuplicate)
            ShowToast("Already have it", $"{what} — {outcome.Reason}");
        else
            ShowToast("Download failed", $"{what} — {outcome.Reason}");
    }

    public Task Handle(NewEpisodeFoundEvent notification, CancellationToken ct)
    {
        if (!notification.IsSecondary) return Task.CompletedTask;
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            if (!notification.IsSilent) NotifyUser("New Episode Found", $"{notification.SeriesTitle} - Episode {notification.EpisodeNumber}", important: false);
        });
        return Task.CompletedTask;
    }

    public Task Handle(MonitorStatusEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            switch (notification.Status)
            {
                case MonitorStatus.CheckStarted: break;
                case MonitorStatus.CheckCompleted:
                    var now = DateTime.Now;
                    LastCheckText = $"Last check: {now:HH:mm}";
                    if (notification.NewEpisodesCount + notification.PendingCount > 1) NotifyUser("Check Completed", $"Found {notification.NewEpisodesCount} new and {notification.PendingCount} pending episodes.", important: false);
                    _ = LoadSeriesAsync();
                    break;
                case MonitorStatus.Error:
                    ShowToast("Monitor error", notification.ErrorMessage ?? "A feed check failed.");
                    break;
            }
        });
        return Task.CompletedTask;
    }

    public Task Handle(NewFileArrivedEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            // Refresh the library list so the series card shows the updated episode count
            await LoadSeriesAsync();
            await PruneInboxAsync();

            // Keep the Downloads tab in sync with the just-completed job
            DownloadsVm?.LoadJobsCommand.Execute().Subscribe();

            if (notification.SeriesId == 0)
            {
                // Standalone download — not tracked in the library
                NotifyUser("Download complete", $"{notification.SeriesTitle} → _Standalone", important: true);
            }
            else
            {
                NotifyUser("Episode added", $"{notification.SeriesTitle} · Episode {notification.EpisodeNumber}", important: true);
            }

            // If the currently open series detail is for this series, refresh it too
            if (SeriesDetailVm?.Series.Id == notification.SeriesId)
            {
                await SeriesDetailVm.InitializeAsync();
            }
        });
        return Task.CompletedTask;
    }

    public Task Handle(UndoableEpisodeUpdateEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingUndo = notification;

            // Build the undo command — stored so the toast can reference it
            var undoCommand = ReactiveCommand.CreateFromTask(async () =>
            {
                if (_pendingUndo == null) return;
                if (DateTime.UtcNow > _pendingUndo.ExpiresAt)
                {
                    _pendingUndo = null;
                    return;
                }
                // Revert the LastEpisodeNumber
                if (_seriesService != null)
                {
                    await _seriesService.UpdateLastEpisodeAsync(
                        _pendingUndo.MalId,
                        _pendingUndo.PreviousEpisodeNumber);
                    await LoadSeriesAsync();
                }
                _pendingUndo = null;
            });

            // Post activity to cloud feed (fire-and-forget, non-fatal)
            // Never for a private show, or one the library doesn't know: friends would read its name.
            if (_accountService != null && _allSeries.FirstOrDefault(s => s.MalId == notification.MalId) is { IsCensored: false, MalId: > 0 })
                _ = _accountService.PostActivityAsync(
                    "watched_episode",
                    notification.SeriesTitle,
                    notification.MalId,
                    notification.NewEpisodeNumber);

            ShowToast(new Controls.ToastMessage(notification.SeriesTitle, $"Now at episode {notification.NewEpisodeNumber}.",
                Controls.ToastKind.Good, "Undo", undoCommand));
        });
        return Task.CompletedTask;
    }

    public Task Handle(UnmatchedFileEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            UnmatchedResolverVm?.LoadCommand.Execute().Subscribe();
            // It stays where the user can't see it until they say what it is, so it's worth a word.
            NotifyUser("Which show is this?", $"\"{notification.FileName}\" is waiting in Downloads → Files to sort.", important: true);
        });
        return Task.CompletedTask;
    }

    public Task Handle(DownloadConfirmationEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Dedupe — the monitor can surface the same episode across checks;
            // don't stack identical cards in the inbox.
            if (PendingConfirms.Concat(_privateConfirms).Any(c => c.SeriesId == notification.SeriesId
                                      && c.EpisodeNumber == notification.EpisodeNumber))
                return;

            var vm = new DownloadConfirmVm(notification);

            vm.DownloadRequested += async card =>
            {
                // Remove immediately so the card disappears on click, regardless
                // of how the async enqueue goes.
                RemovePendingConfirm(card);
                if (_downloadQueue == null) return;
                try
                {
                    var outcome = await _downloadQueue.EnqueueAsync(
                        card.DownloadLink,
                        card.SeriesId,
                        card.EpisodeNumber,
                        card.SeriesTitle,
                        card.RssTitle,
                        CancellationToken.None);
                    ToastEnqueue(outcome, $"{card.SeriesTitle} · Episode {card.EpisodeNumber}");
                }
                catch (Exception ex)
                {
                    System.Console.WriteLine($"[DownloadConfirm] Download enqueue failed: {ex.Message}");
                }
            };

            vm.SkipRequested += async (card, isPermanent) =>
            {
                RemovePendingConfirm(card);
                if (_dbContextFactory == null) return;
                try
                {
                    await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
                    db.SkippedDownloads.Add(new Sentrychan.Core.Models.SkippedDownload
                    {
                        SeriesId      = card.SeriesId,
                        EpisodeNumber = card.EpisodeNumber,
                        IsPermanent   = isPermanent,
                        SkippedAt     = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    System.Console.WriteLine($"[DownloadConfirm] Skip save failed: {ex.Message}");
                }
            };

            vm.AutoDownloadRequested += async card =>
            {
                // Remove first so the card always disappears on click.
                RemovePendingConfirm(card);

                // Also drop any OTHER pending cards for this series — the user
                // just said "always download this show", so no more asking.
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    foreach (var other in PendingConfirms.Where(c => c.SeriesId == card.SeriesId).ToList())
                        PendingConfirms.Remove(other);
                    this.RaisePropertyChanged(nameof(HasPendingConfirms));
                });

                if (_dbContextFactory != null)
                {
                    try
                    {
                        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
                        var series = await db.Series.FindAsync(new object[] { card.SeriesId }, CancellationToken.None);
                        if (series != null)
                        {
                            series.AutoDownload = true;
                            await db.SaveChangesAsync(CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Console.WriteLine($"[DownloadConfirm] AutoDownload update failed: {ex.Message}");
                    }
                }

                if (_downloadQueue != null)
                {
                    try
                    {
                        await _downloadQueue.EnqueueAsync(
                            card.DownloadLink, card.SeriesId, card.EpisodeNumber,
                            card.SeriesTitle, card.RssTitle, CancellationToken.None);
                        ShowToast("Auto-download on", $"{card.SeriesTitle} — future episodes download automatically");
                    }
                    catch (Exception ex)
                    {
                        System.Console.WriteLine($"[DownloadConfirm] AutoDownload enqueue failed: {ex.Message}");
                    }
                }
            };

            if (!IsSecretMode && IsPrivateSeries(vm.SeriesId))
            {
                _privateConfirms.Add(vm);
                return;
            }
            PendingConfirms.Add(vm);
            IsInboxHidden = false;   // auto-unhide when a new episode arrives
            this.RaisePropertyChanged(nameof(HasPendingConfirms));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        });

        return Task.CompletedTask;
    }

    private void RemovePendingConfirm(DownloadConfirmVm card)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            PendingConfirms.Remove(card);
            this.RaisePropertyChanged(nameof(HasPendingConfirms));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        });
    }

    /// <summary>
    /// Takes cards out of the inbox once their episode is downloaded or on its way — by whatever route:
    /// a batch, a release picked by hand, a file dropped in.
    /// </summary>
    private async Task PruneInboxAsync()
    {
        if (_dbContextFactory == null || PendingConfirms.Count == 0) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            foreach (var cards in PendingConfirms.GroupBy(c => c.SeriesId).ToList())
            {
                var series = await db.Series.FindAsync(cards.Key);
                var ledger = series == null ? null : await Sentrychan.Core.Library.EpisodeLedger.LoadAsync(db, series);
                foreach (var card in cards.Where(c => ledger == null || ledger.Has(c.EpisodeNumber) || c.EpisodeNumber <= series!.LastEpisodeNumber).ToList())
                    RemovePendingConfirm(card);
            }
        }
        catch (Exception ex) { System.Console.WriteLine($"[Inbox] pruning failed: {ex.Message}"); }
    }
}
