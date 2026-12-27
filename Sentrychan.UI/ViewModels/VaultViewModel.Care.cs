using Avalonia.Platform.Storage;
using ReactiveUI;
using Sentrychan.Core.Vault;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One thing the check found, and the button that deals with it.</summary>
public sealed class VaultFindingVm
{
    public required string Title { get; init; }
    public required string Text { get; init; }
    public string? ActionText { get; init; }
    public ReactiveCommand<Unit, Unit>? Command { get; init; }
}

// The vault page's own tools: sorting, going on where you left off, names, copies out, upkeep.
public sealed partial class VaultViewModel
{
    public const string SortName = "Name", SortNewest = "Newest first", SortOpened = "Last opened", SortLargest = "Largest first";
    public IReadOnlyList<string> SortChoices { get; } = [SortNewest, SortOpened, SortName, SortLargest];

    private string _sortBy = SortNewest;
    public string SortBy { get => _sortBy; set => this.RaiseAndSetIfChanged(ref _sortBy, value ?? SortNewest); }

    private bool _unfinishedOnly;
    public bool UnfinishedOnly { get => _unfinishedOnly; set => this.RaiseAndSetIfChanged(ref _unfinishedOnly, value); }

    /// <summary>Asks before something can't be undone; replaced in tests.</summary>
    public Func<string, string, string, Task<bool>> Confirm { get; set; } = (question, text, yes) => ConfirmDialog.AskAsync(question, text, yes, danger: true);

    /// <summary>Runs a change to the vault and shows the page anew; says so when the drive won't take it.</summary>
    private async Task<bool> ChangeAsync(Func<Task> change)
    {
        IsBusy = true;
        try
        {
            await change();
            return true;
        }
        catch (Exception ex)
        {
            Status = ex is VaultUnavailableException ? ex.Message : $"That didn't work, and nothing was changed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
            await LoadAsync();
        }
    }

    // ── Going on ──────────────────────────────────────────────────────

    private VaultItemVm? _lastVideo;
    private VaultAlbumVm? _lastAlbum;

    private string? _continueText;
    /// <summary>What was being watched or read last, if it isn't finished.</summary>
    public string? ContinueText { get => _continueText; private set => this.RaiseAndSetIfChanged(ref _continueText, value); }

    private ReactiveCommand<Unit, Unit>? _continueCommand;
    public ReactiveCommand<Unit, Unit> ContinueCommand => _continueCommand ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_lastVideo != null) await PlayAsync(_lastVideo);
        else if (_lastAlbum != null) await ReadAlbumAsync(_lastAlbum);
    });

    private string _finishedText = string.Empty;
    public string FinishedText { get => _finishedText; private set => this.RaiseAndSetIfChanged(ref _finishedText, value); }

    private bool _hasFinished;
    public bool HasFinished { get => _hasFinished; private set => this.RaiseAndSetIfChanged(ref _hasFinished, value); }

    private void UpdatePlaces()
    {
        _lastVideo = _allVideos.Where(v => v.IsStarted && v.Entry.OpenedAt != null).MaxBy(v => v.Entry.OpenedAt);
        _lastAlbum = _allGroups.SelectMany(g => g.Albums).Where(a => a.IsStarted && a.OpenedAt != null).MaxBy(a => a.OpenedAt);
        if (_lastVideo?.Entry.OpenedAt >= _lastAlbum?.OpenedAt) _lastAlbum = null; else if (_lastAlbum != null) _lastVideo = null;
        ContinueText = _lastVideo != null ? $"Go on with {(_lastVideo.Show is { } show ? $"{show}, episode {_lastVideo.Episode}" : _lastVideo.Title)}"
            : _lastAlbum != null ? $"Go on with {_lastAlbum.Group}, {_lastAlbum.ShownTitle}" : null;

        var videos = _allVideos.Where(v => v.IsFinished).ToList();
        var albums = _allGroups.SelectMany(g => g.Albums).Where(a => a.IsFinished).ToList();
        HasFinished = videos.Count + albums.Count > 0;
        FinishedText = HasFinished
            ? $"{Count(videos.Count, "video")} and {Count(albums.Count, "album")} finished, {VaultService.FormatSize(videos.Sum(v => v.Entry.Size) + albums.Sum(a => a.Size))}."
            : "Nothing you've finished is taking up room.";
    }

    private static string Count(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";

    // ── Names and progress ────────────────────────────────────────────

    private ReactiveCommand<VaultItemVm, Unit>? _renameVideo, _exportVideo, _markVideo;
    private ReactiveCommand<VaultAlbumVm, Unit>? _renameAlbum, _exportAlbum, _markAlbum;
    private ReactiveCommand<VaultGroupVm, Unit>? _renameGroup, _exportGroup, _deleteFinishedOf, _toggleGroup;

    public ReactiveCommand<VaultItemVm, Unit> RenameVideoCommand => _renameVideo ??= ReactiveCommand.CreateFromTask<VaultItemVm>(async item =>
    {
        if (_vault == null || await PromptDialog.AskAsync("Rename", "Rename", ("Name", item.Title)) is not [{ Length: > 0 } name]) return;
        await ChangeAsync(() => _vault.RenameAsync(item.Entry.Id, name));
    });

    public ReactiveCommand<VaultAlbumVm, Unit> RenameAlbumCommand => _renameAlbum ??= ReactiveCommand.CreateFromTask<VaultAlbumVm>(async album =>
    {
        if (_vault == null || await PromptDialog.AskAsync("Rename or move", "Save", ("Name", album.Title), ("Listed under", album.Group))
                is not [{ Length: > 0 } name, { Length: > 0 } group]) return;
        await ChangeAsync(() => _vault.RenameCollectionAsync(album.Key, name, group));
    });

    public ReactiveCommand<VaultGroupVm, Unit> RenameGroupCommand => _renameGroup ??= ReactiveCommand.CreateFromTask<VaultGroupVm>(async group =>
    {
        if (_vault == null || await PromptDialog.AskAsync("Rename this title", "Rename", ("Title. An existing one takes these in", group.Name)) is not [{ Length: > 0 } name]) return;
        await ChangeAsync(() => _vault.RenameGroupAsync(group.Albums.Where(a => a.IsImported).Select(a => a.Key), name));
    });

    public ReactiveCommand<VaultItemVm, Unit> MarkVideoCommand => _markVideo ??= ReactiveCommand.CreateFromTask<VaultItemVm>(item =>
        ChangeAsync(() => _vault!.MarkWatchedAsync(item.Entry.Id, !item.IsFinished)));

    public ReactiveCommand<VaultAlbumVm, Unit> MarkAlbumCommand => _markAlbum ??= ReactiveCommand.CreateFromTask<VaultAlbumVm>(album =>
        ChangeAsync(() => _vault!.MarkReadAsync([album.Key], !album.IsFinished)));

    public ReactiveCommand<VaultGroupVm, Unit> ToggleGroupCommand => _toggleGroup ??= ReactiveCommand.Create<VaultGroupVm>(g =>
    {
        if (!_openGroups.Remove(g.Name)) _openGroups.Add(g.Name);
        LayRows();
    });

    // ── Copies out ────────────────────────────────────────────────────

    public ReactiveCommand<VaultItemVm, Unit> ExportVideoCommand => _exportVideo ??= ReactiveCommand.CreateFromTask<VaultItemVm>(item => ExportAsync([item], []));
    public ReactiveCommand<VaultAlbumVm, Unit> ExportAlbumCommand => _exportAlbum ??= ReactiveCommand.CreateFromTask<VaultAlbumVm>(album => ExportAsync([], [album]));
    public ReactiveCommand<VaultGroupVm, Unit> ExportGroupCommand => _exportGroup ??= ReactiveCommand.CreateFromTask<VaultGroupVm>(group => ExportAsync([], group.Albums));

    private CancellationTokenSource? _workCts;

    private bool _isWorking;
    /// <summary>Copying out or checking: shown with a bar and a Stop button.</summary>
    public bool IsWorking { get => _isWorking; private set => this.RaiseAndSetIfChanged(ref _isWorking, value); }

    private string _workText = string.Empty;
    public string WorkText { get => _workText; private set => this.RaiseAndSetIfChanged(ref _workText, value); }

    private double _workPercent;
    public double WorkPercent { get => _workPercent; private set => this.RaiseAndSetIfChanged(ref _workPercent, value); }

    private ReactiveCommand<Unit, Unit>? _stopWork;
    public ReactiveCommand<Unit, Unit> StopWorkCommand => _stopWork ??= ReactiveCommand.Create(() => { _workCts?.Cancel(); });

    private async Task WorkAsync(string text, Func<IProgress<double>, CancellationToken, Task> work)
    {
        if (IsWorking) return;
        (IsWorking, WorkText, WorkPercent, Status) = (true, text, 0, string.Empty);
        _workCts = new CancellationTokenSource();
        try { await work(new Progress<double>(p => WorkPercent = p * 100), _workCts.Token); }
        catch (OperationCanceledException) { Status = "Stopped."; }
        catch (Exception ex) { Status = ex is VaultUnavailableException ? ex.Message : $"That didn't work: {ex.Message}"; }
        finally
        {
            IsWorking = false;
            _workCts.Dispose();
            _workCts = null;
        }
    }

    private async Task ExportAsync(IReadOnlyList<VaultItemVm> videos, IReadOnlyList<VaultAlbumVm> albums)
    {
        if (_vault == null || TopLevel() is not { } top) return;
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose where to save the copy" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } folder) await ExportToAsync(videos, albums, folder);
    }

    /// <summary>Saves decrypted copies to a folder; a title with several albums gets a folder of its own there.</summary>
    public Task ExportToAsync(IReadOnlyList<VaultItemVm> videos, IReadOnlyList<VaultAlbumVm> albums, string folder) =>
        WorkAsync("Saving a copy…", async (progress, ct) =>
        {
            var total = videos.Count + albums.Count;
            var done = 0;
            var target = albums.Count > 1 ? System.IO.Path.Combine(folder, VaultService.SafeName(albums[0].Group)) : folder;
            IProgress<double> Part() { var at = done; return new Progress<double>(p => progress.Report((at + p) / total)); }
            foreach (var v in videos) { await Task.Run(() => _vault!.ExportVideoAsync(v.Entry.Id, folder, Part(), ct), ct); done++; }
            foreach (var a in albums) { await Task.Run(() => _vault!.ExportAlbumAsync(a.Key, target, Part(), ct), ct); done++; }
            Status = $"Saved {Count(done, "file")} to {target}. {(done == 1 ? "It's an ordinary file" : "They're ordinary files")} now: anyone using this PC can open {(done == 1 ? "it" : "them")}.";
        });

    // ── Upkeep ────────────────────────────────────────────────────────

    private IReadOnlyList<VaultFindingVm> _findings = [];
    public IReadOnlyList<VaultFindingVm> Findings { get => _findings; private set => this.RaiseAndSetIfChanged(ref _findings, value); }

    private string _checkText = "Compares the vault's list with the files on its drive. Nothing changes until you choose.";
    public string CheckText { get => _checkText; private set => this.RaiseAndSetIfChanged(ref _checkText, value); }

    private ReactiveCommand<Unit, Unit>? _quickCheck, _fullCheck, _deleteFinished, _haveBackup, _goToBackup;
    public ReactiveCommand<Unit, Unit> QuickCheckCommand => _quickCheck ??= ReactiveCommand.CreateFromTask(() => CheckAsync(readEverything: false));
    public ReactiveCommand<Unit, Unit> FullCheckCommand => _fullCheck ??= ReactiveCommand.CreateFromTask(() => CheckAsync(readEverything: true));

    public Task CheckAsync(bool readEverything) => WorkAsync(readEverything ? "Reading every file…" : "Checking…", async (progress, ct) =>
    {
        if (_vault == null) return;
        var check = await _vault.CheckAsync(readEverything, progress, ct);
        var found = new List<VaultFindingVm>();
        VaultFindingVm Finding(string title, string text, string action, Func<Task> fix) => new()
        {
            Title = title, Text = text, ActionText = action,
            Command = ReactiveCommand.CreateFromTask(async () => { if (await ChangeAsync(fix)) await CheckAsync(readEverything); }),
        };

        if (check.Unlisted.Count > 0)
            found.Add(Finding($"{Count(check.Unlisted.Count, "file")} the list doesn't know",
                "Intact, but not shown anywhere. Bringing them back lists them under “Recovered”.", "Bring them back",
                () => _vault.RecoverAsync(check.Unlisted)));
        if (check.Broken.Count > 0)
        {
            // An album missing pages is worth keeping; the entry for a page that can't be read isn't.
            var names = check.Broken.Select(b => b.Collection == null ? b.Title : _vault.GetCollectionInfo(b.Collection) is { } i ? $"{i.Group}, {i.Title}" : b.Title)
                .Distinct().ToList();
            found.Add(Finding($"{Count(check.Broken.Count, "file")} can't be read",
                $"In {string.Join("; ", names.Take(4))}{(names.Count > 4 ? $" and {names.Count - 4} more" : "")}. What's lost can't be repaired, only taken off the list. If the drive has been dropping out, check again first.",
                "Take them off the list",
                async () =>
                {
                    if (await Confirm($"Take {Count(check.Broken.Count, "unreadable file")} off the list?", "What's left of them is deleted.", "Take them off"))
                        await _vault.RemoveManyAsync(check.Broken.Select(b => b.Id).ToList(), []);
                }));
        }
        if (check.Duplicates > 0)
            found.Add(Finding($"{Count(check.Duplicates, "copy").Replace("copys", "copies")} of something that's here already",
                $"{VaultService.FormatSize(check.DuplicateBytes)}. One of each stays: the one you've started, or the oldest.", "Delete the copies",
                async () =>
                {
                    if (await Confirm("Delete the extra copies?", "One of each stays in the vault.", "Delete the copies"))
                        await _vault.RemoveManyAsync(check.DuplicateVideos, check.DuplicateAlbums);
                }));
        if (check.Leftovers.Count > 0)
            found.Add(Finding($"{Count(check.Leftovers.Count, "leftover file")}",
                $"{VaultService.FormatSize(check.LeftoverBytes)} from writes that never finished, or that this vault's key doesn't open.", "Delete them",
                async () =>
                {
                    if (await Confirm($"Delete {Count(check.Leftovers.Count, "leftover file")}?", "If this vault was ever opened with another key, restore that key first: files it made look the same.", "Delete them"))
                        _vault.DeleteLeftovers(check.Leftovers);
                }));

        Findings = found;
        CheckText = check.IsClean
            ? $"All {check.Checked} files are there{(readEverything ? ", and every one can be read" : ". “Read every file” also finds ones the drive has damaged")}."
            : $"Checked {Count(check.Checked, "file")}.";
    });

    public ReactiveCommand<Unit, Unit> DeleteFinishedCommand => _deleteFinished ??= ReactiveCommand.CreateFromTask(() =>
        DeleteFinishedAsync(_allVideos.Where(v => v.IsFinished).ToList(), _allGroups.SelectMany(g => g.Albums).Where(a => a.IsFinished).ToList(), "everything you've finished"));

    public ReactiveCommand<VaultGroupVm, Unit> DeleteFinishedOfCommand => _deleteFinishedOf ??= ReactiveCommand.CreateFromTask<VaultGroupVm>(group =>
        DeleteFinishedAsync([], group.Albums.Where(a => a.IsFinished).ToList(), $"what you've finished of “{group.Name}”"));

    private async Task DeleteFinishedAsync(IReadOnlyList<VaultItemVm> videos, IReadOnlyList<VaultAlbumVm> albums, string what)
    {
        if (_vault == null || videos.Count + albums.Count == 0) return;
        var size = VaultService.FormatSize(videos.Sum(v => v.Entry.Size) + albums.Sum(a => a.Size));
        if (!await Confirm($"Delete {what}?", $"{Count(videos.Count, "video")} and {Count(albums.Count, "album")}, {size}. They're removed from the vault for good.", "Delete for good")) return;
        if (await ChangeAsync(async () =>
            {
                if (videos.Count > 0) await _vault.RemoveManyAsync(videos.Select(v => v.Entry.Id).ToList(), []);
                await RemoveAlbumsAsync(albums);
            })) Status = $"Freed {size}.";
    }

    // ── The key's backup ──────────────────────────────────────────────

    private bool _needsKeyBackup;
    public bool NeedsKeyBackup { get => _needsKeyBackup; private set => this.RaiseAndSetIfChanged(ref _needsKeyBackup, value); }

    public ReactiveCommand<Unit, Unit> GoToBackupCommand => _goToBackup ??= ReactiveCommand.Create(() => { SelectedTab = 3; });
    public ReactiveCommand<Unit, Unit> HaveBackupCommand => _haveBackup ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_vault != null) await ChangeAsync(() => _vault.NoteKeyBackupAsync());
    });
}
