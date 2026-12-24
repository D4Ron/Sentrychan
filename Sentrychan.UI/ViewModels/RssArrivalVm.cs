using ReactiveUI;
using System.Reactive;

namespace Sentrychan.UI.ViewModels;

/// <summary>
/// Represents a single raw RSS arrival item shown in the Discover side panel.
/// No Jikan lookup is performed — the title is taken directly from the RSS feed,
/// making this instant to display without any API rate-limiting delays.
/// </summary>
public class RssArrivalVm : ViewModelBase
{
    public string Title { get; init; } = string.Empty;
    public string ReleaseGroup { get; init; } = string.Empty;  // e.g. "[Group]"
    public string Quality { get; init; } = string.Empty;       // e.g. "1080p"
    public string FeedUrl { get; init; } = string.Empty;
    public string DownloadLink { get; init; } = string.Empty;
    public DateTime PublishedAt { get; init; }

    /// <summary>
    /// Download command passed in by the parent SeasonalViewModel.
    /// Triggers sending this item's DownloadLink to the chosen backend.
    /// </summary>
    public ReactiveCommand<RssArrivalVm, Unit>? DownloadCommand { get; set; }

    private bool _isDownloading;
    public bool IsDownloading
    {
        get => _isDownloading;
        set => this.RaiseAndSetIfChanged(ref _isDownloading, value);
    }

    private bool _isDownloaded;
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set => this.RaiseAndSetIfChanged(ref _isDownloaded, value);
    }

    // Whether a feed is adult is a loaded provider's call; with none, nothing is flagged.
    public bool IsCensored =>
        (App.Services?.GetService(typeof(Sentrychan.Core.Interfaces.IReleaseProviders))
            as Sentrychan.Core.Interfaces.IReleaseProviders)?.IsAdultFeed(FeedUrl) == true;
}
