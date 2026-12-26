using Avalonia;
using Avalonia.Media;
using ReactiveUI;

namespace Sentrychan.UI.ViewModels;

public enum EpisodeStatus
{
    Missing    = 0,  // no file, not watched, not manually marked
    Pending    = 1,  // DownloadJob exists but file not yet on disk
    Downloaded = 2,  // file exists on disk OR user manually marked
    Watched    = 3,  // watched to the end, or said to be
    NotOnDisk  = 4,  // watched, and its file has since been removed: nothing fetches it unless asked (Fill Gaps)
}

public class EpisodeStatusVm : ViewModelBase
{
    private int _episodeNumber;
    public int EpisodeNumber
    {
        get => _episodeNumber;
        set => this.RaiseAndSetIfChanged(ref _episodeNumber, value);
    }

    private EpisodeStatus _status;
    public EpisodeStatus Status
    {
        get => _status;
        set 
        {
            this.RaiseAndSetIfChanged(ref _status, value);
            this.RaisePropertyChanged(nameof(StatusBrush));
            this.RaisePropertyChanged(nameof(TooltipText));
            this.RaisePropertyChanged(nameof(IsWatched));
            this.RaisePropertyChanged(nameof(TileOpacity));
        }
    }

    private bool _isCurrentEpisode;
    public bool IsCurrentEpisode
    {
        get => _isCurrentEpisode;
        set => this.RaiseAndSetIfChanged(ref _isCurrentEpisode, value);
    }

    /// <summary>Not here and not watched, but before the point downloads start from: nothing will fetch it by itself.</summary>
    public bool IsSkipped { get; init; }

    public DateTime? DownloadedAt { get; set; }

    public bool IsWatched => Status is EpisodeStatus.Watched or EpisodeStatus.NotOnDisk;

    public string SeenText => IsWatched ? "Not watched" : "Watched";

    private string? _still;
    /// <summary>A picture out of the episode, once one has been made.</summary>
    public string? Still
    {
        get => _still;
        set { this.RaiseAndSetIfChanged(ref _still, value); this.RaisePropertyChanged(nameof(HasPicture)); this.RaisePropertyChanged(nameof(IsPlain)); }
    }

    private bool _asPicture;
    /// <summary>Wide tiles with the still on them, instead of small ones with the number.</summary>
    public bool AsPicture
    {
        get => _asPicture;
        set
        {
            this.RaiseAndSetIfChanged(ref _asPicture, value);
            foreach (var p in new[] { nameof(TileWidth), nameof(TileHeight), nameof(HasPicture), nameof(IsPlain) }) this.RaisePropertyChanged(p);
        }
    }
    public bool HasPicture => AsPicture && Still != null;
    public bool IsPlain => !HasPicture;
    public double TileWidth => AsPicture ? 176 : 58;
    public double TileHeight => AsPicture ? 99 : 58;

    /// <summary>What isn't on disk recedes, so the tiles you can play stand out.</summary>
    public double TileOpacity => Status is EpisodeStatus.NotOnDisk or EpisodeStatus.Missing ? 0.55 : 1;

    /// <summary>The number groups counting straight through the show give it ("#50"), when it differs.</summary>
    public int? Absolute { get; init; }

    /// <summary>"#18" under the tile's own number; empty for a show numbered one way.</summary>
    public string AbsoluteText => Absolute is { } a ? $"#{a}" : string.Empty;

    private string Label => Absolute is { } a ? $"Episode {EpisodeNumber} (#{a})" : $"Episode {EpisodeNumber}";

    // Asked of the app, not of its styles: the themes bring some of these colours, and what isn't found there would show as missing.
    public IBrush StatusBrush => (Application.Current!.TryGetResource(Status switch
    {
        EpisodeStatus.Watched    => "StatusGreenBrush",
        EpisodeStatus.Downloaded => "AccentBrush",
        EpisodeStatus.Pending    => "StatusAmberBrush",
        EpisodeStatus.NotOnDisk  => "TextMutedBrush",
        EpisodeStatus.Missing when IsSkipped => "BorderSubtleBrush",
        _                        => "StatusRedBrush"
    }, Application.Current.ActualThemeVariant, out var res) ? (IBrush)res! : Status == EpisodeStatus.NotOnDisk ? Brushes.Gray : Brushes.Red);

    public string TooltipText => Status switch
    {
        EpisodeStatus.Watched    => $"{Label}: watched. Click to play it again.",
        EpisodeStatus.Downloaded => $"{Label}: here, not watched yet. Click to play.",
        EpisodeStatus.Pending    => $"{Label}: on its way",
        EpisodeStatus.NotOnDisk  => $"{Label}: watched, no longer on disk",
        _                        => $"{Label}: not here. Click to look for it."
    };
}
