using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.Core.Vault;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>Where one of the user's own downloads goes: an entry, one the anime database knows, a new one, or just a folder.</summary>
public sealed record TorrentHome(string Label, Series? Series = null, ResolvedAnime? Known = null, bool IsNew = false)
{
    public override string ToString() => Label;
}

public sealed class OwnTorrentRowVm : ViewModelBase
{
    private TorrentHome _home;
    private string _newTitle;
    private decimal? _episode;

    public OwnTorrentRowVm(OwnTorrent torrent, IReadOnlyList<TorrentHome> homes, TorrentHome home)
    {
        (Torrent, Homes, _home, _newTitle, _episode) = (torrent, homes, home, torrent.Title, torrent.Episode);
        IsFilm = torrent.LooksLikeAFilm;
    }

    public OwnTorrent Torrent { get; }
    public IReadOnlyList<TorrentHome> Homes { get; }
    public string Name => string.IsNullOrWhiteSpace(Torrent.Name) ? "A magnet without a name" : Torrent.Name;
    public string Facts => string.Join(", ", new[]
    {
        Torrent.Size > 0 ? $"{Torrent.Size / 1024d / 1024 / 1024:0.0} GB" : null,
        Torrent.Videos switch { 0 => null, 1 => "one video", var n => $"{n} videos" },
    }.OfType<string>().DefaultIfEmpty("contents known once it starts"));

    public TorrentHome Home
    {
        get => _home;
        set
        {
            if (value == null) return; // the list lets go of its choice while it's being rebuilt
            this.RaiseAndSetIfChanged(ref _home, value);
            foreach (var n in new[] { nameof(IsNew), nameof(AsksEpisode) }) this.RaisePropertyChanged(n);
        }
    }

    public bool IsNew => Home.IsNew;
    public bool AsksEpisode => Torrent.Videos <= 1 && (Home.Series != null || Home.Known != null);
    public string NewTitle { get => _newTitle; set => this.RaiseAndSetIfChanged(ref _newTitle, value); }
    public decimal? Episode { get => _episode; set => this.RaiseAndSetIfChanged(ref _episode, value); }
    public bool IsFilm { get; set; }
}

/// <summary>"Add a torrent or magnet": paste or pick some, see where each will be filed, start them.</summary>
public sealed class AddTorrentsViewModel : ViewModelBase
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly DownloadQueueManager? _queue;
    private readonly ITitleResolverService? _resolver;
    private readonly ISeriesService? _series;
    private readonly VaultService? _vault;
    private readonly bool _isPrivate;
    private readonly Series? _forShow;
    private List<Series> _shows = [];

    public AddTorrentsViewModel(IDbContextFactory<AppDbContext> dbFactory, DownloadQueueManager? queue, ITitleResolverService? resolver,
        ISeriesService? series, VaultService? vault, bool isPrivate, Series? forShow = null)
    {
        (_dbFactory, _queue, _resolver, _series, _vault, _isPrivate, _forShow) = (dbFactory, queue, resolver, series, vault, isPrivate, forShow);
        var idle = this.WhenAnyValue(x => x.IsBusy, b => !b);
        ReadPasteCommand = ReactiveCommand.CreateFromTask(ReadPasteAsync, idle);
        PickFilesCommand = ReactiveCommand.CreateFromTask(async () => { if (PickFiles != null) await AddFilesAsync(await PickFiles()); }, idle);
        RemoveCommand = ReactiveCommand.Create<OwnTorrentRowVm>(r => { Rows.Remove(r); RaiseRows(); });
        StartCommand = ReactiveCommand.CreateFromTask(StartAsync, this.WhenAnyValue(x => x.IsBusy, x => x.HasRows, (b, r) => !b && r));
    }

    public Func<Task<IReadOnlyList<string>>>? PickFiles { get; set; }
    /// <summary>Closes the dialog with what happened, in words.</summary>
    public Action<string>? Done { get; set; }

    public ReactiveCommand<Unit, Unit> ReadPasteCommand { get; }
    public ReactiveCommand<Unit, Unit> PickFilesCommand { get; }
    public ReactiveCommand<OwnTorrentRowVm, Unit> RemoveCommand { get; }
    public ReactiveCommand<Unit, Unit> StartCommand { get; }

    public ObservableCollection<OwnTorrentRowVm> Rows { get; } = [];
    public bool HasRows => Rows.Count > 0;
    public bool IsEmpty => !HasRows;
    public string StartText => Rows.Count > 1 ? $"Download all {Rows.Count}" : "Download";

    private string _paste = "";
    public string Paste
    {
        get => _paste;
        set
        {
            var arrivedAtOnce = (value?.Length ?? 0) - _paste.Length > 40;
            this.RaiseAndSetIfChanged(ref _paste, value ?? "");
            // A pasted link needs no button press. A typed one does: half of it can look like a whole one.
            if (arrivedAtOnce && !IsBusy && OwnTorrents.FindLinks(value).Any(l => l.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))) _ = ReadPasteAsync();
        }
    }

    private string _message = "";
    public string Message { get => _message; private set => this.RaiseAndSetIfChanged(ref _message, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => this.RaiseAndSetIfChanged(ref _isBusy, value); }

    private void RaiseRows()
    {
        foreach (var n in new[] { nameof(HasRows), nameof(IsEmpty), nameof(StartText) }) this.RaisePropertyChanged(n);
    }

    public async Task ReadPasteAsync()
    {
        var links = OwnTorrents.FindLinks(Paste);
        if (links.Count == 0) { Message = "There's no magnet or torrent link in that."; return; }
        await ReadAsync(links, async (link, ct) => link.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
            ? OwnTorrents.FromMagnet(link) ?? throw new InvalidDataException("That magnet is broken. Copy it again.")
            : await OwnTorrents.FromUrlAsync(link, Http, ct: ct));
        if (string.IsNullOrEmpty(Message)) { _paste = ""; this.RaisePropertyChanged(nameof(Paste)); }
    }

    public Task AddFilesAsync(IEnumerable<string> paths) =>
        ReadAsync(paths.Where(p => p.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)).ToList(), (path, ct) => OwnTorrents.FromFileAsync(path, ct: ct));

    private async Task ReadAsync(IReadOnlyList<string> sources, Func<string, CancellationToken, Task<OwnTorrent>> read)
    {
        IsBusy = true;
        Message = "";
        try
        {
            if (_shows.Count == 0)
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                _shows = (await db.Series.AsNoTracking().Where(s => s.IsCensored == _isPrivate).ToListAsync())
                    .OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            foreach (var source in sources)
                try
                {
                    var torrent = await read(source, CancellationToken.None);
                    if (Rows.All(r => r.Torrent.Link != torrent.Link)) Rows.Add(RowFor(torrent));
                }
                catch (InvalidDataException ex) { Message = ex.Message; }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { Message = "That link didn't answer. Check it, or download the .torrent yourself and pick the file."; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "That file couldn't be read."; }
        }
        finally { IsBusy = false; RaiseRows(); }
    }

    private OwnTorrentRowVm RowFor(OwnTorrent torrent)
    {
        var known = _resolver?.IsReady == true && !_isPrivate ? _resolver.ResolveRelease(torrent.Name) : null;
        var mine = _forShow is { } chosen ? _shows.FirstOrDefault(s => s.Id == chosen.Id)
            : _shows.FirstOrDefault(s => known is { MalId: > 0 } && s.MalId == known.MalId)
              ?? _shows.FirstOrDefault(s => LibraryShows.KeyOf(TidySeries.From(s)) is { Length: > 0 } key && key == LibraryShows.KeyOf(TidySeries.From(new Series { Title = torrent.Title }))
                                            && (torrent.Season ?? 1) == Math.Max(1, s.SeasonNumber));

        var entries = _shows.Select(s => new TorrentHome(s.Title, s)).ToList();
        var fresh = new TorrentHome("A new entry of my own", IsNew: true);
        var add = mine == null && known is { MalId: > 0 } ? new TorrentHome($"Add {known.CanonicalTitle} to the library", Known: known) : null;
        var homes = new List<TorrentHome>();
        if (add != null) homes.Add(add);
        homes.Add(fresh);
        homes.Add(new TorrentHome("No entry, just a tidy folder"));
        homes.AddRange(entries);
        return new OwnTorrentRowVm(torrent, homes, entries.FirstOrDefault(e => e.Series == mine && mine != null) ?? add ?? fresh);
    }

    private async Task StartAsync()
    {
        if (_queue == null) return;
        if (Rows.FirstOrDefault(r => r.IsNew && string.IsNullOrWhiteSpace(r.NewTitle)) is { } nameless)
        {
            Message = $"Give the new entry for \"{nameless.Name}\" a name.";
            return;
        }
        IsBusy = true;
        var (started, problems) = (0, new List<string>());
        try
        {
            foreach (var row in Rows.ToList())
            {
                var show = await EntryForAsync(row);
                var isFilm = show?.IsMovie == true;
                // A pack, or a file that doesn't say: filed by what each file says once it's here.
                var episode = row.Torrent.Videos > 1 || isFilm ? 0 : (int)(row.AsksEpisode ? row.Episode ?? 0 : row.Torrent.Episode ?? 0);
                if (_isPrivate && _vault != null) await _vault.MarkPrivateAsync([row.Torrent.Link, row.Torrent.Name]);
                var outcome = await _queue.EnqueueAsync(row.Torrent.Link, show?.Id ?? 0, episode, show?.Title ?? row.Torrent.Title,
                    string.IsNullOrWhiteSpace(row.Torrent.Name) ? show?.Title ?? row.NewTitle : row.Torrent.Name, CancellationToken.None, allowExistingFile: true);
                if (outcome.Accepted) { started++; Rows.Remove(row); }
                else problems.Add($"{row.Name}: {outcome.Reason}");
            }
        }
        finally { IsBusy = false; RaiseRows(); }

        if (problems.Count > 0) Message = string.Join("\n", problems);
        else Done?.Invoke(started == 1 ? "It's in the queue, and gets filed when it's done." : $"{started} are in the queue, and get filed when they're done.");
    }

    private async Task<Series?> EntryForAsync(OwnTorrentRowVm row)
    {
        if (row.Home.Series is { } have) return have;
        await using var db = await _dbFactory.CreateDbContextAsync();
        if (row.Home.IsNew) return await OwnTorrents.CreateEntryAsync(db, row.NewTitle, row.IsFilm, _isPrivate);
        if (row.Home.Known is not { } known || _series == null) return null;
        // Two rows can be episodes of the same new show.
        if (await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.MalId == known.MalId) is { } just) return just;
        return await _series.AddAsync(new Series
        {
            MalId = known.MalId, Title = known.CanonicalTitle, PosterPath = known.PictureUrl ?? "", TotalEpisodes = known.Episodes,
            Year = known.Year, MediaType = known.Type,
            // Nothing was said about following it; the show's page has the switch.
            MonitoringState = MonitoringState.Paused,
        });
    }
}
