using ReactiveUI;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Interfaces;
using System;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>A release on the Latest page, as a card of its show.</summary>
public class SeasonalAnimeVm : ViewModelBase
{
    private readonly MainWindowViewModel _mainWindowVm;
    private readonly AnimeResult _anime;

    public AnimeResult Anime => _anime;

    private bool _isInLibrary;
    public bool IsInLibrary
    {
        get => _isInLibrary;
        set => this.RaiseAndSetIfChanged(ref _isInLibrary, value);
    }

    public bool IsCensored { get; }

    private bool _isAdding;
    public bool IsAdding
    {
        get => _isAdding;
        set => this.RaiseAndSetIfChanged(ref _isAdding, value);
    }

    public ReactiveCommand<Unit, Unit> AddToLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenDetailsCommand { get; }

    /// <summary>Set when the card represents a downloadable release (Latest page).</summary>
    public ReactiveCommand<Unit, Unit>? DownloadCommand { get; }
    public bool HasDownload => DownloadCommand != null;

    public SeasonalAnimeVm(AnimeResult anime, ISeriesService seriesService, MainWindowViewModel mainWindowVm, Action<AnimeResult> onOpenDetails, bool isInLibrary = false, bool isCensored = false, Func<Task>? onDownload = null, Func<Task>? onShowDetails = null)
    {
        _anime = anime;
        _mainWindowVm = mainWindowVm;
        _isInLibrary = isInLibrary;
        IsCensored = isCensored;

        AddToLibraryCommand = ReactiveCommand.CreateFromTask(AddAsync,
            this.WhenAnyValue(x => x.IsInLibrary, x => x.IsAdding, (lib, adding) => !lib && !adding));

        // On Latest, Details opens the torrent-info dialog (onShowDetails);
        // on Seasonal it opens the MAL series detail (onOpenDetails).
        OpenDetailsCommand = onShowDetails != null
            ? ReactiveCommand.CreateFromTask(onShowDetails)
            : ReactiveCommand.Create(() => onOpenDetails(anime));

        if (onDownload != null)
            DownloadCommand = ReactiveCommand.CreateFromTask(onDownload);
    }

    private async Task AddAsync()
    {
        IsAdding = true;
        try
        {
            if (await _mainWindowVm.AddShowAsync(_anime, IsCensored)) IsInLibrary = true;
        }
        finally { IsAdding = false; }
    }
}
