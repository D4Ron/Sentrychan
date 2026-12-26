using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Models;
using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

// The episode tiles as pictures: a still from each file that's here, or just the numbers.
public partial class SeriesDetailViewModel
{
    public const string PicturesKey = "EpisodePictures";

    /// <summary>Until the user chooses: past this many, pictures push the later episodes too far down.</summary>
    private const int PicturesUpTo = 60;

    private static bool? _picturesChosen;
    private static bool _choiceRead;

    private IReadOnlyDictionary<int, string> _files = new Dictionary<int, string>();
    private CancellationTokenSource? _stillsCts;
    private bool _onScreen;

    /// <summary>Stills are only made while the page is looked at. The main window says when that is.</summary>
    public bool OnScreen
    {
        get => _onScreen;
        set
        {
            if (_onScreen == value) return;
            _onScreen = value;
            if (value) MakeStills(); else StopStills();
        }
    }

    private bool _showPictures;
    public bool ShowPictures { get => _showPictures; private set { this.RaiseAndSetIfChanged(ref _showPictures, value); this.RaisePropertyChanged(nameof(PicturesText)); } }
    public string PicturesText => ShowPictures ? "Show numbers only" : "Show pictures";
    /// <summary>Without a file here there's nothing to take a picture from.</summary>
    public bool CanShowPictures => _files.Count > 0 && !Series.IsCensored;

    private ReactiveCommand<Unit, Unit>? _togglePictures;
    public ReactiveCommand<Unit, Unit> TogglePicturesCommand => _togglePictures ??= ReactiveCommand.CreateFromTask(async () =>
    {
        _picturesChosen = !ShowPictures;
        _choiceRead = true;
        ApplyPictures(EpisodeGrid);
        MakeStills();
        await using var db = await _dbFactory.CreateDbContextAsync();
        var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == PicturesKey);
        if (row == null) db.AppConfigs.Add(row = new AppConfig { Key = PicturesKey });
        row.Value = _picturesChosen.ToString()!;
        await db.SaveChangesAsync();
    });

    private async Task PreparePicturesAsync(IReadOnlyList<EpisodeStatusVm> tiles, IReadOnlyDictionary<int, string> files, Core.Data.AppDbContext db, CancellationToken ct)
    {
        if (!_choiceRead)
        {
            _picturesChosen = bool.TryParse((await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == PicturesKey, ct))?.Value, out var b) ? b : null;
            _choiceRead = true;
        }
        _files = files;
        if (CanShowPictures)
        {
            var have = await Task.Run(() => files.ToDictionary(f => f.Key, f => EpisodeStills.Find(f.Value)), ct);
            foreach (var tile in tiles) tile.Still = have.GetValueOrDefault(tile.EpisodeNumber);
        }
        ApplyPictures(tiles);
        this.RaisePropertyChanged(nameof(CanShowPictures));
    }

    private void ApplyPictures(IReadOnlyCollection<EpisodeStatusVm> tiles)
    {
        ShowPictures = CanShowPictures && (_picturesChosen ?? tiles.Count <= PicturesUpTo);
        foreach (var tile in tiles) tile.AsPicture = ShowPictures;
    }

    /// <summary>From where the viewer is onwards, then the ones before.</summary>
    private void MakeStills()
    {
        StopStills();
        if (!OnScreen || !IsSeasonView || !ShowPictures) return;
        var grid = EpisodeGrid;
        var from = grid.FirstOrDefault(t => t.IsCurrentEpisode)?.EpisodeNumber ?? 1;
        var missing = grid.Where(t => t.Still == null && _files.ContainsKey(t.EpisodeNumber))
            .OrderBy(t => t.EpisodeNumber >= from ? 0 : 1).ThenBy(t => t.EpisodeNumber).ToList();
        if (missing.Count == 0) return;
        var byFile = missing.GroupBy(t => _files[t.EpisodeNumber]).ToDictionary(g => g.Key, g => g.ToList()); // a double episode is one file
        var cts = _stillsCts = new CancellationTokenSource();
        _ = EpisodeStills.MakeAsync(missing.Select(t => _files[t.EpisodeNumber]).Distinct().ToList(),
            (video, still) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { foreach (var tile in byFile[video]) tile.Still = still; }), cts.Token);
    }

    private void StopStills()
    {
        _stillsCts?.Cancel();
        _stillsCts = null;
    }

    /// <summary>For tests: the choice is the app's, kept across pages.</summary>
    internal static void ForgetPicturesChoice() { _picturesChosen = null; _choiceRead = false; }
}
