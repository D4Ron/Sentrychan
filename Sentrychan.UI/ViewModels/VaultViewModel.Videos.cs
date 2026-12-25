using ReactiveUI;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Services;
using Sentrychan.Core.Vault;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;

namespace Sentrychan.UI.ViewModels;

/// <summary>The episodes of one show, or the videos that aren't part of any.</summary>
public sealed class VaultVideoGroupVm : ViewModelBase
{
    // Every picture is decrypted to be shown, so a long list starts with a few rows of it.
    private const int First = 24;

    public required VaultViewModel Owner { get; init; }
    public required string Name { get; init; }
    public required bool IsShow { get; init; }
    public required IReadOnlyList<VaultItemVm> Videos { get; init; }

    /// <summary>Off when nothing but loose videos are listed: "Other videos" would be other than what?</summary>
    public bool HasHeader { get; init; }

    public string Details
    {
        get
        {
            var watched = Videos.Count(v => v.IsFinished);
            var what = IsShow ? Videos.Count == 1 ? "episode" : "episodes" : Videos.Count == 1 ? "video" : "videos";
            return $"{Videos.Count} {what}  ·  {VaultService.FormatSize(Videos.Sum(v => v.Entry.Size))}" + (watched > 0 ? $"  ·  {watched} watched" : "");
        }
    }

    /// <summary>The one to watch now: what was begun, else the first not yet seen, else the first again.</summary>
    public VaultItemVm Next => Videos.Where(v => v.IsStarted).MaxBy(v => v.Entry.OpenedAt ?? DateTime.MinValue)
                               ?? Videos.FirstOrDefault(v => !v.IsFinished) ?? Videos[0];
    public string NextText => Next.IsStarted ? $"Go on with {Next.Episode}" : Next.IsFinished ? "Watch again" : $"Play episode {Next.Episode}";

    public bool HasFinished => Videos.Any(v => v.IsFinished);

    private bool _showsAll;
    public bool ShowsAll
    {
        get => _showsAll;
        set
        {
            this.RaiseAndSetIfChanged(ref _showsAll, value);
            this.RaisePropertyChanged(nameof(Shown));
            this.RaisePropertyChanged(nameof(MoreText));
        }
    }
    public IReadOnlyList<VaultItemVm> Shown => _showsAll || !HasMore ? Videos : Videos.Take(First).ToList();
    public bool HasMore => Videos.Count > First;
    public string MoreText => _showsAll ? "Show fewer" : $"Show all {Videos.Count}";
}

// The Videos tab: shows with their episodes in order, then everything else.
public sealed partial class VaultViewModel
{
    public ObservableCollection<VaultVideoGroupVm> VideoGroups { get; } = [];

    private void ShowVideos(IReadOnlyList<VaultItemVm> hits)
    {
        var open = VideoGroups.Where(g => g.ShowsAll).Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // One episode alone isn't a show worth a heading. Counted over everything, so searching doesn't rearrange.
        var shows = _allVideos.Where(v => v.Show != null).GroupBy(v => v.Show!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var v in hits) v.IsUnderShow = v.Show != null && shows.Contains(v.Show);

        var groups = Sorted(hits.Where(v => v.IsUnderShow).GroupBy(v => v.Show!, StringComparer.OrdinalIgnoreCase),
                g => g.Key, g => g.Max(v => v.Entry.AddedAt), g => g.Max(v => v.Entry.OpenedAt), g => g.Sum(v => v.Entry.Size))
            .Select(g => new VaultVideoGroupVm
            {
                Owner = this, Name = g.Key, IsShow = true, HasHeader = true, ShowsAll = open.Contains(g.Key),
                Videos = g.OrderBy(v => v.Season).ThenBy(v => v.Episode).ThenBy(v => v.Title, NaturalComparer.Instance).ToList(),
            }).ToList();
        var loose = Sorted(hits.Where(v => !v.IsUnderShow), v => v.Title, v => v.Entry.AddedAt, v => v.Entry.OpenedAt, v => v.Entry.Size).ToList();
        const string other = "Other videos";
        if (loose.Count > 0)
            groups.Add(new VaultVideoGroupVm { Owner = this, Name = other, IsShow = false, HasHeader = groups.Count > 0, ShowsAll = open.Contains(other), Videos = loose });

        VideoGroups.Clear();
        Videos.Clear();
        foreach (var g in groups)
        {
            VideoGroups.Add(g);
            foreach (var v in g.Videos) Videos.Add(v);
        }
    }

    private ReactiveCommand<VaultVideoGroupVm, Unit>? _playGroup, _toggleVideos, _markVideos, _exportVideos, _deleteFinishedVideos, _deleteVideos;

    public ReactiveCommand<VaultVideoGroupVm, Unit> PlayGroupCommand => _playGroup ??= ReactiveCommand.CreateFromTask<VaultVideoGroupVm>(g => PlayAsync(g.Next));
    public ReactiveCommand<VaultVideoGroupVm, Unit> ToggleVideosCommand => _toggleVideos ??= ReactiveCommand.Create<VaultVideoGroupVm>(g => { g.ShowsAll = !g.ShowsAll; });
    public ReactiveCommand<VaultVideoGroupVm, Unit> ExportVideosCommand => _exportVideos ??= ReactiveCommand.CreateFromTask<VaultVideoGroupVm>(g => ExportAsync(g.Videos, []));

    public ReactiveCommand<VaultVideoGroupVm, Unit> MarkVideosCommand => _markVideos ??= ReactiveCommand.CreateFromTask<VaultVideoGroupVm>(g => ChangeAsync(async () =>
    {
        foreach (var v in g.Videos.Where(v => !v.IsFinished)) await _vault!.MarkWatchedAsync(v.Entry.Id, true);
    }));

    public ReactiveCommand<VaultVideoGroupVm, Unit> DeleteFinishedVideosCommand => _deleteFinishedVideos ??= ReactiveCommand.CreateFromTask<VaultVideoGroupVm>(g =>
        DeleteFinishedAsync(g.Videos.Where(v => v.IsFinished).ToList(), [], $"what you've finished of “{g.Name}”"));

    public ReactiveCommand<VaultVideoGroupVm, Unit> DeleteVideosCommand => _deleteVideos ??= ReactiveCommand.CreateFromTask<VaultVideoGroupVm>(async g =>
    {
        // A search narrows the section to what matches, and only that goes.
        if (_vault == null || !await Confirm($"Delete all {g.Videos.Count} of “{g.Name}”?",
                $"{VaultService.FormatSize(g.Videos.Sum(v => v.Entry.Size))}. They're removed from the vault for good.", "Delete them for good")) return;
        await ChangeAsync(() => _vault.RemoveManyAsync(g.Videos.Select(v => v.Entry.Id).ToList(), []));
    });
}
