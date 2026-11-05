using Avalonia;
using Avalonia.Media;
using ReactiveUI;

namespace Sentrychan.UI.ViewModels;

public enum EpisodeStatus
{
    Missing    = 0,  // no file, not watched, not manually marked
    Pending    = 1,  // DownloadJob exists but file not yet on disk
    Downloaded = 2,  // file exists on disk OR user manually marked
    Watched    = 3,  // user has set their current episode to >= this ep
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

    public DateTime? DownloadedAt { get; set; }

    public bool IsWatched => Status is EpisodeStatus.Watched or EpisodeStatus.NotOnDisk;

    /// <summary>What isn't on disk recedes, so the tiles you can play stand out.</summary>
    public double TileOpacity => Status is EpisodeStatus.NotOnDisk or EpisodeStatus.Missing ? 0.55 : 1;

    /// <summary>The number groups counting straight through the show give it ("#50"), when it differs.</summary>
    public int? Absolute { get; init; }

    /// <summary>"#18" under the tile's own number; empty for a show numbered one way.</summary>
    public string AbsoluteText => Absolute is { } a ? $"#{a}" : string.Empty;

    private string Label => Absolute is { } a ? $"Episode {EpisodeNumber} (#{a})" : $"Episode {EpisodeNumber}";

    public IBrush StatusBrush => (Application.Current!.Styles.TryGetResource(Status switch
    {
        EpisodeStatus.Watched    => "StatusGreenBrush",
        EpisodeStatus.Downloaded => "AccentBrush",
        EpisodeStatus.Pending    => "StatusAmberBrush",
        EpisodeStatus.NotOnDisk  => "TextMutedBrush",
        _                        => "StatusRedBrush"
    }, null, out var res) ? (IBrush)res! : Status == EpisodeStatus.NotOnDisk ? Brushes.Gray : Brushes.Red);

    public string TooltipText => Status switch
    {
        EpisodeStatus.Watched    => $"{Label}: Watched",
        EpisodeStatus.Downloaded => $"{Label}: Downloaded",
        EpisodeStatus.Pending    => $"{Label}: Downloading...",
        EpisodeStatus.NotOnDisk  => $"{Label}: Watched, not on disk",
        _                        => $"{Label}: Missing"
    };
}
