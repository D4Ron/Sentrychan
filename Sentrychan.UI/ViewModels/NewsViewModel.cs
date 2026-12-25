using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ReactiveUI;
using Sentrychan.Core.News;
using Sentrychan.UI.Services;

namespace Sentrychan.UI.ViewModels;

/// <summary>Where a story was also reported.</summary>
public sealed record NewsMention(string Source, string Headline, string Link);

/// <summary>One story in the timeline: an article, or a short post.</summary>
public sealed class NewsCardVm : ViewModelBase
{
    private readonly NewsViewModel _page;
    public NewsStory Story { get; }
    public NewsItem Item => Story.Lead;

    public NewsCardVm(NewsStory story, NewsViewModel page, NewsInterest? interest, bool isNew, bool isLead)
    {
        (Story, _page, Interest, IsNew, IsLead) = (story, page, interest, isNew, isLead);
        var source = page.Desk.Source(Item.SourceId);
        Source = source?.Name ?? "";
        Avatar = Item.Avatar;
        Initial = Source.Length > 0 ? Source[..1].ToUpperInvariant() : "?";
        Mentions = story.Others.Select(o => new NewsMention(page.Desk.Source(o.SourceId)?.Name ?? "", string.Join(' ', o.Headline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), o.Link)).ToList();
        _image = Item.Image;
        _isSaved = page.Desk.IsSaved(Item);
        OpenCommand = ReactiveCommand.Create(() => ShellLauncher.OpenLink(Item.Link));
        SaveCommand = ReactiveCommand.CreateFromTask(async () => { IsSaved = !IsSaved; await page.SetSavedAsync(Item, IsSaved); });
        CopyCommand = ReactiveCommand.CreateFromTask(() => page.CopyText?.Invoke(Item.Link) ?? Task.CompletedTask);
        InterestCommand = ReactiveCommand.Create(() => { if (Interest != null) page.OpenInterest?.Invoke(Interest); });
        MoreCommand = ReactiveCommand.Create(() => { IsOpen = !IsOpen; });
    }

    public string Source { get; }
    public string? Avatar { get; }
    public string Initial { get; }
    public string Title => Item.Title;
    public bool IsPost => Item.IsPost;
    public bool IsArticle => !IsPost;
    public string Text => Item.Text;
    /// <summary>For the side column: a post's line breaks would be holes there.</summary>
    public string Line => string.Join(' ', Item.Headline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public bool HasText => Text.Length > 0;
    public string Ago => When(Story.At, DateTime.UtcNow);
    public string ExactTime => Story.At.ToLocalTime().ToString("dddd d MMMM, HH:mm", CultureInfo.CurrentCulture);
    public string Topic => Item.Topic switch { NewsTopic.Features => "Reviews and reads", NewsTopic.Novels => "Novels", NewsTopic.Games => "Games", NewsTopic.Manga => "Manga", _ => "Anime" };
    public bool IsNew { get; }
    public bool IsLead { get; }
    public string OpenText => IsPost ? "Open post" : "Read article";
    public string? Likes => Item.Likes > 0 ? Item.Likes == 1 ? "1 like" : $"{Item.Likes:N0} likes" : null;

    public NewsInterest? Interest { get; }
    public string? InterestText => Interest == null ? null : $"About {Interest.Name}, in your library";

    public IReadOnlyList<NewsMention> Mentions { get; }
    public bool HasMentions => Mentions.Count > 0;

    private string? _image;
    public string? Image { get => _image; private set { this.RaiseAndSetIfChanged(ref _image, value); this.RaisePropertyChanged(nameof(HasImage)); } }
    public bool HasImage => Image != null;
    /// <summary>The lead keeps its place for a picture, so the page doesn't jump when it comes.</summary>
    public bool ShowsPicture => IsLead || HasImage;

    private bool _isSaved;
    public bool IsSaved { get => _isSaved; private set { this.RaiseAndSetIfChanged(ref _isSaved, value); this.RaisePropertyChanged(nameof(SaveText)); } }
    public string SaveText => IsSaved ? "Saved" : "Save";

    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        set { this.RaiseAndSetIfChanged(ref _isOpen, value); this.RaisePropertyChanged(nameof(TextLines)); this.RaisePropertyChanged(nameof(MoreText)); }
    }
    public int TextLines => IsOpen ? 0 : IsPost ? 8 : 3; // 0 is no limit
    /// <summary>Roughly what three lines hold; a button that reveals nothing is worse than one line too few.</summary>
    public bool HasMore => Text.Length > (IsPost ? 560 : 250) || IsPost && Text.Count(c => c == '\n') >= 8;
    public string MoreText => IsOpen ? "Less" : "More";

    public ReactiveCommand<Unit, Unit> OpenCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyCommand { get; }
    public ReactiveCommand<Unit, Unit> InterestCommand { get; }
    public ReactiveCommand<Unit, Unit> MoreCommand { get; }

    internal async Task FindImageAsync(CancellationToken ct)
    {
        if (Image != null || Item.ImageSought) return;
        Image = await _page.Desk.FindImageAsync(Item, ct);
        this.RaisePropertyChanged(nameof(ShowsPicture));
    }

    internal static string When(DateTime at, DateTime now)
    {
        var ago = now - at;
        if (ago.TotalMinutes < 1) return "now";
        if (ago.TotalMinutes < 60) return $"{(int)ago.TotalMinutes} min";
        if (ago.TotalHours < 24) return $"{(int)ago.TotalHours} h";
        if (ago.TotalDays < 7) return (int)ago.TotalDays == 1 ? "1 day" : $"{(int)ago.TotalDays} days";
        return at.ToLocalTime().ToString(at.Year == now.Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture);
    }
}

public sealed class NewsTab(string name, Func<NewsStory, bool> holds) : ViewModelBase
{
    public string Name { get; } = name;
    public Func<NewsStory, bool> Holds { get; } = holds;
}

/// <summary>A source in the list of them, with its switch.</summary>
public sealed class NewsSourceVm : ViewModelBase
{
    public NewsSourceVm(NewsSourceState state, NewsViewModel page)
    {
        (Source, _isOn, Problem) = (state.Source, state.IsOn, state.IsOn ? state.Problem : null);
        Switched = on => page.SwitchAsync(Source, on);
        RemoveCommand = ReactiveCommand.CreateFromTask(() => page.RemoveAsync(Source));
    }

    public NewsSource Source { get; }
    public string Name => Source.Name;
    public string About => Source.About + (Source.Kind == NewsKind.Account ? " · on Bluesky" : "");
    public string? Problem { get; }
    public bool IsOwn => Source.IsOwn;
    private Func<bool, Task> Switched { get; }

    private bool _isOn;
    public bool IsOn { get => _isOn; set { if (_isOn == value) return; this.RaiseAndSetIfChanged(ref _isOn, value); _ = Switched(value); } }
    public ReactiveCommand<Unit, Unit> RemoveCommand { get; }
}

/// <summary>
/// The News page: a timeline out of several news sites and publishers' accounts, one entry per story.
/// "For you" puts what matters first (how many report it, whether it's about something in the library,
/// how fresh it is); the other tabs are simply the latest first.
/// </summary>
public sealed class NewsViewModel : ViewModelBase
{
    private const int Step = 12;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);

    private readonly Func<Task<NewsInterests>>? _interests;
    private readonly CancellationTokenSource _life = new();
    private NewsInterests? _names;
    private List<NewsStory> _stories = [];
    private List<NewsStory> _listed = [];
    private Dictionary<string, NewsInterest> _about = [];
    private DateTime _seen;
    private bool _isOpened;

    public NewsDesk Desk { get; }
    /// <summary>Opens the show or title a story is about.</summary>
    public Action<NewsInterest>? OpenInterest { get; init; }
    public Func<string, Task>? CopyText { get; init; }
    public Func<NewsViewModel, Task>? ShowSources { get; init; }

    public NewsViewModel(NewsDesk desk, Func<Task<NewsInterests>>? interests = null)
    {
        (Desk, _interests) = (desk, interests);
        Tabs =
        [
            new("For you", _ => true), new("Latest", _ => true),
            new("Anime", s => s.Lead.Topic == NewsTopic.Anime),
            new("Manga and novels", s => s.Lead.Topic is NewsTopic.Manga or NewsTopic.Novels),
            new("Games", s => s.Lead.Topic == NewsTopic.Games),
            new("Reviews and reads", s => s.Lead.Topic == NewsTopic.Features),
            new("Posts", s => s.Lead.IsPost), new("Saved", _ => true),
        ];
        _tab = Tabs[0];
        RefreshCommand = ReactiveCommand.CreateFromTask(() => RefreshAsync(byHand: true));
        ShowNewCommand = ReactiveCommand.Create(() => { Build(); BackToTop?.Invoke(); });
        SourcesCommand = ReactiveCommand.CreateFromTask(() => ShowSources?.Invoke(this) ?? Task.CompletedTask);
        AddCommand = ReactiveCommand.CreateFromTask(AddAsync);
        ClearCommand = ReactiveCommand.Create(() => { Find = ""; });
    }

    public ObservableCollection<NewsCardVm> Cards { get; } = [];
    /// <summary>The stories about something of the user's, for the side of the page.</summary>
    public ObservableCollection<NewsCardVm> Yours { get; } = [];
    /// <summary>What most sources report.</summary>
    public ObservableCollection<NewsCardVm> Talked { get; } = [];
    public bool HasYours => Yours.Count > 0;
    public bool HasTalked => Talked.Count > 0;

    public IReadOnlyList<NewsTab> Tabs { get; }
    private NewsTab _tab;
    public NewsTab Tab
    {
        get => _tab;
        set
        {
            if (value == null || value == _tab) return; // the list clears its choice while it's taken apart
            this.RaiseAndSetIfChanged(ref _tab, value);
            Build();
            BackToTop?.Invoke();
        }
    }

    private string _find = "";
    public string Find { get => _find; set { if (_find == (value ?? "")) return; this.RaiseAndSetIfChanged(ref _find, value ?? ""); Build(); BackToTop?.Invoke(); } }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set { this.RaiseAndSetIfChanged(ref _isBusy, value); RaiseState(); } }
    public bool IsLoading => IsBusy && Cards.Count == 0 && Find.Length == 0;
    public bool IsEmpty => !IsLoading && Cards.Count == 0;
    public bool IsUpdating => IsBusy && Cards.Count > 0;

    private string? _waiting;
    /// <summary>"12 new stories", when they came in while someone was reading further down.</summary>
    public string? Waiting { get => _waiting; private set => this.RaiseAndSetIfChanged(ref _waiting, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => this.RaiseAndSetIfChanged(ref _summary, value); }

    public string EmptyTitle => Find.Length > 0 ? "Nothing about that" : Tab.Name == "Saved" ? "Nothing saved yet" : AllOff ? "Every source is off" : _stories.Count == 0 ? "No news came in" : "Nothing here right now";
    public string EmptyText => Find.Length > 0 ? "I looked through everything I have. Try fewer words."
        : Tab.Name == "Saved" ? "Save a story and it stays here, however old it gets."
        : AllOff ? "Switch on at least one and I'll go and read it." : _stories.Count == 0 ? "None of the sources is answering. Check the connection, or try again in a bit." : "The sources have nothing of this kind lately.";
    public string? EmptyAction => Find.Length > 0 ? "Clear the search" : Tab.Name == "Saved" ? null : AllOff ? "Choose sources" : _stories.Count == 0 ? "Try again" : null;
    public System.Windows.Input.ICommand EmptyCommand => Find.Length > 0 ? ClearCommand : AllOff ? SourcesCommand : RefreshCommand;
    private bool AllOff => Desk.States.All(s => !s.IsOn);

    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowNewCommand { get; }
    public ReactiveCommand<Unit, Unit> SourcesCommand { get; }
    public ReactiveCommand<Unit, Unit> AddCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearCommand { get; }

    /// <summary>Set by the view: whether the reader is at the top, where new stories may simply appear.</summary>
    public bool IsAtTop { get; set; } = true;
    public event Action? BackToTop;

    // ── Opening and refreshing ─────────────────────────────────────

    public async Task OpenAsync()
    {
        await Desk.LoadAsync();
        if (!_isOpened) { _isOpened = true; _seen = Desk.SeenAt; }
        // The library may have changed since.
        if (_interests != null) try { _names = await _interests(); } catch { /* the news without it */ }
        Regroup();
        Build();
        if (DateTime.UtcNow - Desk.FetchedAt > Fresh) await RefreshAsync();
        await Desk.SeenNowAsync();
    }

    public async Task RefreshAsync(bool byHand = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var shown = Cards.Count > 0;
            // The first time there's nothing to look at, so what has answered is shown early. Once: the
            // rest comes in within seconds, and laying the page out again for each source took longer.
            var early = 0;
            await Desk.RefreshAsync(() =>
            {
                if (!shown && Desk.Items.Count >= 20 && Interlocked.Exchange(ref early, 1) == 0) Dispatcher.UIThread.Post(() => { Regroup(); Build(); });
            }, _life.Token);
            var before = _stories.SelectMany(s => s.All).Select(i => i.Id).ToHashSet();
            Regroup();
            var fresh = _stories.Count(s => !before.Contains(s.Lead.Id));
            if ((!shown || byHand || IsAtTop) && !SameAsShown()) Build();
            else if (fresh > 0) Waiting = fresh == 1 ? "1 new story" : $"{fresh} new stories";
        }
        catch (OperationCanceledException) { }
        finally { IsBusy = false; RefreshSources(); }
    }

    /// <summary>Nothing new for this list: rebuilding it would only make it flicker.</summary>
    private bool SameAsShown() => Cards.Count > 0 && Tab.Name != "For you" && _listed.Select(s => s.Lead.Id).SequenceEqual(_stories.Where(Tab.Holds).Select(s => s.Lead.Id));

    /// <summary>Stops what's being fetched; the page isn't coming back.</summary>
    public void Close() => _life.Cancel();

    private void Regroup()
    {
        _stories = NewsStories.Group(Desk.Items);
        _about = [];
        if (_names != null) foreach (var story in _stories) if (_names.In(story) is { } of) _about[story.Lead.Id] = of;
    }

    // ── The list ───────────────────────────────────────────────────

    private void Build()
    {
        Waiting = null;
        IEnumerable<NewsStory> list = Tab.Name == "Saved" ? Desk.Saved.Select(i => new NewsStory(i, [])) : _stories.Where(Tab.Holds);
        var words = Find.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0) list = list.Where(s => words.All(w => s.All.Any(i => i.Title.Contains(w, StringComparison.CurrentCultureIgnoreCase) || i.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase))));
        _listed = Tab.Name == "For you" && words.Length == 0 ? Rank(list, DateTime.UtcNow) : list.ToList();

        Cards.Clear();
        ShowMore();
        if (Tab.Name == "For you" && words.Length == 0) FillSide();

        var fresh = _seen == default ? 0 : _stories.Count(s => s.At > _seen);
        Summary = _stories.Count == 0 ? "" : (fresh > 0 ? $"{fresh} new since you were last here · " : "") + $"{Desk.States.Count(s => s.IsOn)} sources";
        RaiseState();
    }

    public void ShowMore()
    {
        if (Cards.Count >= _listed.Count) return;
        foreach (var story in _listed.Skip(Cards.Count).Take(Step).ToList())
        {
            var card = Card(story, isLead: Cards.Count == 0 && Tab.Name == "For you" && Find.Length == 0 && !story.Lead.IsPost);
            Cards.Add(card);
            _ = FindImageAsync(card);
        }
    }

    private NewsCardVm Card(NewsStory story, bool isLead = false) => new(story, this, _about.GetValueOrDefault(story.Lead.Id), _seen != default && story.At > _seen, isLead);

    private async Task FindImageAsync(NewsCardVm card)
    {
        try { await card.FindImageAsync(_life.Token); }
        catch (OperationCanceledException) { }
    }

    private void FillSide()
    {
        Yours.Clear();
        Talked.Clear();
        foreach (var story in _stories.Where(s => _about.ContainsKey(s.Lead.Id)).Take(5)) Yours.Add(Card(story));
        foreach (var story in _stories.Where(s => s.Sources > 1 && DateTime.UtcNow - s.At < TimeSpan.FromDays(4)).OrderByDescending(s => s.Sources).ThenByDescending(s => s.At).Take(5)) Talked.Add(Card(story));
        this.RaisePropertyChanged(nameof(HasYours));
        this.RaisePropertyChanged(nameof(HasTalked));
    }

    /// <summary>What matters first. A source that posts all day doesn't get to fill the page.</summary>
    internal List<NewsStory> Rank(IEnumerable<NewsStory> stories, DateTime now)
    {
        var left = stories.Select(s => (Story: s, Worth: Worth(s, now))).OrderByDescending(s => s.Worth).ToList();
        var order = new List<NewsStory>();
        // Beyond a few pages the order by worth alone will do.
        while (left.Count > 0 && order.Count < 120)
        {
            var recent = order.TakeLast(5).Select(s => s.Lead.SourceId).ToList();
            var next = left.Take(40).Select((s, i) => (Index: i, Value: s.Worth * Math.Pow(0.72, recent.Count(r => r == s.Story.Lead.SourceId)) * (order.Count == 0 && s.Story.Lead.IsPost ? 0.3 : 1))).MaxBy(s => s.Value).Index;
            order.Add(left[next].Story);
            left.RemoveAt(next);
        }
        order.AddRange(left.Select(s => s.Story));
        return order;
    }

    private double Worth(NewsStory story, DateTime now)
    {
        var worth = 1 + 0.7 * (story.Sources - 1);
        if (_about.ContainsKey(story.Lead.Id)) worth += 1.2;
        if (story.Lead.Image != null) worth += 0.15;
        if (story.Lead.IsPost) worth *= 0.6;
        return worth / Math.Pow(Math.Max(0, (now - story.At).TotalHours) + 8, 1.1);
    }

    private void RaiseState()
    {
        foreach (var name in new[] { nameof(IsLoading), nameof(IsEmpty), nameof(IsUpdating), nameof(EmptyTitle), nameof(EmptyText), nameof(EmptyAction), nameof(EmptyCommand) }) this.RaisePropertyChanged(name);
    }

    public async Task SetSavedAsync(NewsItem item, bool on)
    {
        await Desk.SetSavedAsync(item, on);
        if (Tab.Name == "Saved" && !on) Build();
    }

    // ── Sources ────────────────────────────────────────────────────

    public ObservableCollection<NewsSourceVm> Sources { get; } = [];

    public void RefreshSources()
    {
        Sources.Clear();
        foreach (var state in Desk.States) Sources.Add(new NewsSourceVm(state, this));
    }

    private string _newSource = "";
    public string NewSource { get => _newSource; set => this.RaiseAndSetIfChanged(ref _newSource, value ?? ""); }
    private string? _addMessage;
    public string? AddMessage { get => _addMessage; private set => this.RaiseAndSetIfChanged(ref _addMessage, value); }
    private bool _isAdding;
    public bool IsAdding { get => _isAdding; private set => this.RaiseAndSetIfChanged(ref _isAdding, value); }

    private async Task AddAsync()
    {
        if (IsAdding) return;
        IsAdding = true;
        AddMessage = "Looking…";
        try
        {
            var (source, message) = await Desk.AddAsync(NewSource, _life.Token);
            AddMessage = message;
            if (source == null) return;
            NewSource = "";
            RefreshSources();
            Regroup();
            Build();
        }
        catch (OperationCanceledException) { }
        finally { IsAdding = false; }
    }

    internal async Task SwitchAsync(NewsSource source, bool on)
    {
        await Desk.SetOnAsync(source, on);
        Regroup();
        Build();
        // Never asked before, or long ago.
        if (on && Desk.Items.All(i => i.SourceId != source.Id)) await RefreshAsync(byHand: true);
    }

    internal async Task RemoveAsync(NewsSource source)
    {
        await Desk.RemoveAsync(source);
        RefreshSources();
        Regroup();
        Build();
    }
}
