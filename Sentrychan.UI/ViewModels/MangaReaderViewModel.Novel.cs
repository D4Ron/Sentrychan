using System;
using System.Collections.Generic;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using ReactiveUI;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Models;

namespace Sentrychan.UI.ViewModels;

/// <summary>A page to read on. Its own colours, not the theme's: what suits a menu isn't what suits an hour of text.</summary>
public sealed record NovelPage(string Name, IBrush Background, IBrush Text, IBrush Quiet)
{
    private static NovelPage Of(string name, string background, string text, string quiet) =>
        new(name, Brush.Parse(background), Brush.Parse(text), Brush.Parse(quiet));

    public static readonly NovelPage Night = Of("Night", "#17141F", "#D8D2E2", "#8F87A3");
    public static readonly NovelPage Black = Of("Black", "#000000", "#B9B4C2", "#7C7689");
    public static readonly NovelPage Paper = Of("Paper", "#F5EDDC", "#2B251D", "#7D7160");
    public static readonly NovelPage White = Of("White", "#FFFFFF", "#1D1B22", "#74707F");
    public static readonly IReadOnlyList<NovelPage> All = [Night, Black, Paper, White];
}

/// <summary>
/// The reader's text side: how the page looks, where in the chapter the reader is (kept, so a book
/// opens where it was put down), and the chapter after this one, fetched before it's needed.
/// </summary>
public partial class MangaReaderViewModel
{
    public const string NovelPageKey = "NovelReaderPage";
    public const string NovelSerifKey = "NovelReaderSerif";
    public const string NovelWidthKey = "NovelReaderWidth";

    private const double Narrow = 600, Medium = 740, Wide = 940;
    private static readonly FontFamily Serif = new("Georgia, Noto Serif, Liberation Serif, DejaVu Serif, Times New Roman");

    // ── How the page looks ───────────────────────────────────────────

    private NovelPage _page = NovelPage.Night;
    public NovelPage Page
    {
        get => _page;
        private set
        {
            this.RaiseAndSetIfChanged(ref _page, value);
            foreach (var p in new[] { nameof(IsNight), nameof(IsBlack), nameof(IsPaper), nameof(IsWhite) }) this.RaisePropertyChanged(p);
        }
    }
    public bool IsNight => Page == NovelPage.Night;
    public bool IsBlack => Page == NovelPage.Black;
    public bool IsPaper => Page == NovelPage.Paper;
    public bool IsWhite => Page == NovelPage.White;

    private bool _isSerif = true;
    public bool IsSerif
    {
        get => _isSerif;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isSerif, value);
            this.RaisePropertyChanged(nameof(IsSans));
            this.RaisePropertyChanged(nameof(NovelFont));
        }
    }
    public bool IsSans => !_isSerif;
    public FontFamily NovelFont => _isSerif ? Serif
        : Application.Current?.TryGetResource("BodyFont", ThemeVariant.Default, out var f) == true && f is FontFamily body ? body : FontFamily.Default;

    private double _novelWidth = Medium;
    public double NovelWidth
    {
        get => _novelWidth;
        private set
        {
            this.RaiseAndSetIfChanged(ref _novelWidth, value);
            foreach (var p in new[] { nameof(IsNarrow), nameof(IsMedium), nameof(IsWide) }) this.RaisePropertyChanged(p);
        }
    }
    public bool IsNarrow => _novelWidth == Narrow;
    public bool IsMedium => _novelWidth == Medium;
    public bool IsWide => _novelWidth == Wide;

    public ReactiveCommand<string, Unit> SetPageCommand { get; private set; } = null!;
    public ReactiveCommand<string, Unit> SetFontFamilyCommand { get; private set; } = null!;
    public ReactiveCommand<string, Unit> SetWidthCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> RetryCommand { get; private set; } = null!;

    private void InitNovel()
    {
        // A light app opens on paper until the reader picks something else.
        _page = Application.Current?.ActualThemeVariant == ThemeVariant.Light ? NovelPage.Paper : NovelPage.Night;

        SetPageCommand = ReactiveCommand.Create<string>(name =>
        {
            foreach (var page in NovelPage.All) if (page.Name == name) Page = page;
            Remember(NovelPageKey, Page.Name);
        });
        SetFontFamilyCommand = ReactiveCommand.Create<string>(name =>
        {
            IsSerif = name == "Serif";
            Remember(NovelSerifKey, IsSerif);
        });
        SetWidthCommand = ReactiveCommand.Create<string>(name =>
        {
            NovelWidth = name switch { "Narrow" => Narrow, "Wide" => Wide, _ => Medium };
            Remember(NovelWidthKey, NovelWidth);
        });
        RetryCommand = ReactiveCommand.CreateFromTask(() => LoadChapterAsync(_chapterIndex, resume: true));
    }

    private void Remember<T>(string key, T value)
    {
        if (_config != null) _ = _config.SetValueAsync(key, value);
    }

    private async Task LoadNovelLookAsync()
    {
        if (_config == null) return;
        var name = await _config.GetValueAsync(NovelPageKey, string.Empty);
        foreach (var page in NovelPage.All) if (page.Name == name) Page = page;
        IsSerif = await _config.GetValueAsync(NovelSerifKey, true);
        var width = await _config.GetValueAsync(NovelWidthKey, Medium);
        NovelWidth = width is Narrow or Wide ? width : Medium;
    }

    // ── Where the reader is ──────────────────────────────────────────

    private int _words;
    private double _place;

    /// <summary>0 at the top of the text, 1 once its last line has been on screen.</summary>
    public double Place => _place;
    public double PlacePercent => _place * 100;

    /// <summary>"34% · 6 min left".</summary>
    public string PlaceText
    {
        get
        {
            if (string.IsNullOrEmpty(ChapterText)) return string.Empty;
            if (_place >= 1) return "Finished";
            var left = NovelText.MinutesLeft(_words, _place);
            return $"{Math.Floor(_place * 100):0}% · {(left <= 1 ? "a minute" : $"{left} min")} left";
        }
    }

    /// <summary>A chapter's text is in place; the view scrolls to <see cref="Place"/>.</summary>
    public event Action? TextReady;

    private CancellationTokenSource? _saveCts;
    private bool _finishedSaved;

    /// <summary>The view reports every scroll. Saved once it settles, so a flick through a chapter isn't fifty writes.</summary>
    public void OnPlace(double place)
    {
        if (string.IsNullOrEmpty(ChapterText)) return;
        SetPlace(Math.Clamp(place, 0, 1));
        if (_place >= 0.4) _ = FetchAheadAsync();

        _saveCts?.Cancel();
        if (_place >= 1 && !_finishedSaved)
        {
            _finishedSaved = true;
            _ = PersistAsync(markRead: true);
            return;
        }
        var cts = _saveCts = new CancellationTokenSource();
        _ = SaveSoonAsync(cts.Token);
    }

    private async Task SaveSoonAsync(CancellationToken ct)
    {
        try { await Task.Delay(800, ct); }
        catch (OperationCanceledException) { return; }
        await PersistAsync(markRead: false);
    }

    private void SetPlace(double place)
    {
        _place = place;
        this.RaisePropertyChanged(nameof(Place));
        this.RaisePropertyChanged(nameof(PlacePercent));
        this.RaisePropertyChanged(nameof(PlaceText));
    }

    /// <summary>What's saved for this chapter: a page for pictures, thousandths of the text for prose.</summary>
    private int Position => IsNovel ? NovelText.ToMark(_place) : _pageIndex;

    /// <summary>Writes the place down now, before the chapter on screen changes or the reader closes.</summary>
    private Task KeepPlaceAsync()
    {
        if (!IsNovel || string.IsNullOrEmpty(ChapterText)) return Task.CompletedTask;
        _saveCts?.Cancel();
        return PersistAsync(markRead: _place >= 1);
    }

    // ── Chapters ─────────────────────────────────────────────────────

    private string? _loadError;
    /// <summary>Why there's nothing to read, when asking again may help.</summary>
    public string? LoadError { get => _loadError; private set => this.RaiseAndSetIfChanged(ref _loadError, value); }
    public bool HasText => !string.IsNullOrEmpty(ChapterText);

    private MangaChapter? NextChapter => Step(+1) is var i and >= 0 ? _chapters[i] : null;
    public bool HasNextChapter => NextChapter != null;
    public bool HasPrevChapter => Step(-1) >= 0;
    public string NextChapterName => NextChapter is { } next ? HeadingFor(next, IsNovel) : string.Empty;

    private (string Id, Task<string?> Text)? _ahead;

    /// <summary>
    /// Asks for the next chapter while this one is still being read, so going on doesn't wait.
    /// A failure is asked again when that chapter is opened.
    /// </summary>
    private async Task FetchAheadAsync()
    {
        if (!IsNovel || NextChapter is not { } next || _ahead?.Id == next.SourceId) return;
        var text = Task.Run(async () => await Core.Services.MangaDownloadService.SavedTextAsync(next) ?? await _source.GetChapterTextAsync(next.SourceId));
        _ahead = (next.SourceId, text);
        try { await text; }
        catch { /* shows when the chapter is opened */ }
    }

    private async Task<string?> TextOfAsync(MangaChapter chapter, CancellationToken ct)
    {
        if (_ahead is { } ahead && ahead.Id == chapter.SourceId)
        {
            try { if (await ahead.Text.WaitAsync(ct) is { Length: > 0 } ready) return ready; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* asked again below */ }
            _ahead = null;
        }
        // A saved chapter reads without the source, and still does when the source has gone.
        return await Core.Services.MangaDownloadService.SavedTextAsync(chapter, ct) ?? await _source.GetChapterTextAsync(chapter.SourceId, ct);
    }

    private async Task LoadTextAsync(MangaChapter chapter, bool resume, CancellationToken ct)
    {
        var text = await TextOfAsync(chapter, ct);
        if (ct.IsCancellationRequested) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            LoadError = "The source sent nothing. It may be busy, or the chapter was taken down.";
            return;
        }

        text = NovelText.Tidy(text, chapter.Title);
        _words = NovelText.Words(text);
        // A finished chapter is opened to read it again, from the top.
        _finishedSaved = chapter.IsRead;
        var mark = resume && !chapter.IsRead ? chapter.LastReadPage : 0;
        ChapterText = text;
        SetPlace(NovelText.FromMark(mark));
        this.RaisePropertyChanged(nameof(HasText));
        IsLoading = false;
        TextReady?.Invoke();
        await PersistAsync(markRead: false);
    }
}
