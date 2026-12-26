using MediatR;

namespace Sentrychan.Core.Events;

/// <summary>
/// Published after a downloaded file has been confirmed complete
/// and successfully moved to its final library location.
/// UI subscribes to refresh the episode grid and series card.
/// </summary>
public record NewFileArrivedEvent(
    int SeriesId,
    int MalId,
    string SeriesTitle,
    int EpisodeNumber,
    string FinalFilePath,
    bool WasLastEpisodeUpdated   // true if series.LastEpisodeNumber was changed
) : INotification;
