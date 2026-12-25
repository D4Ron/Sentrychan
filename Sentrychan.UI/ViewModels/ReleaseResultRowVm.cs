using ReactiveUI;
using Sentrychan.Core.Models;
using System.Reactive;

namespace Sentrychan.UI.ViewModels;

public class ReleaseResultRowVm : ViewModelBase
{
    private readonly ReleaseResult _result;

    public ReleaseResultRowVm(ReleaseResult result, ReactiveCommand<ReleaseResultRowVm, Unit> downloadCommand)
    {
        _result = result;
        DownloadCommand = downloadCommand;
    }

    public string Title => _result.Title;
    public string Size => _result.SizeDisplay;
    public string Date => _result.PublishedAt.ToString("MMM dd yyyy");
    public int Seeders => _result.Seeders;
    public int Leechers => _result.Leechers;
    public string Category => "Anime"; // Default or inferred

    // Trusted is the provider's call; the UI only colours it.
    public bool IsTrusted => _result.IsTrusted;

    private string? _coverUrl;
    /// <summary>The show's picture, once it's known which show it is.</summary>
    public string? CoverUrl { get => _coverUrl; set => this.RaiseAndSetIfChanged(ref _coverUrl, value); }

    public string? ParsedQuality
    {
        get
        {
            if (Title.Contains("1080p", System.StringComparison.OrdinalIgnoreCase)) return "1080p";
            if (Title.Contains("720p", System.StringComparison.OrdinalIgnoreCase)) return "720p";
            if (Title.Contains("480p", System.StringComparison.OrdinalIgnoreCase)) return "480p";
            return Title.Contains("2160p", System.StringComparison.OrdinalIgnoreCase) || Title.Contains("4K", System.StringComparison.Ordinal) ? "2160p" : null;
        }
    }

    private bool _isDownloaded;
    public bool IsDownloaded
    {
        get => _isDownloaded;
        private set => this.RaiseAndSetIfChanged(ref _isDownloaded, value);
    }

    public void MarkDownloaded() => IsDownloaded = true;

    public ReactiveCommand<ReleaseResultRowVm, Unit> DownloadCommand { get; }

    public ReleaseResult GetUnderlyingResult() => _result;
}
