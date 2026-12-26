using System.Text.Json;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>
/// A library row made from what the anime database says about a show. One place for it: each page that
/// could add a show used to fill in its own handful of fields, and one added without its other names
/// or its year was then not recognised in the feeds, or filed in a folder of its own.
/// </summary>
public static class NewSeries
{
    /// <param name="after">Feeds bring what comes after this episode; -1 for everything.</param>
    public static Series From(AnimeResult show, int after = -1)
    {
        var names = new[] { show.TitleEnglish, show.TitleJapanese }.Concat(show.Titles.Select(t => t.Title))
            .OfType<string>().Where(t => t.Length > 0).Distinct().ToList();
        return new Series
        {
            MalId = show.MalId,
            Title = show.Title,
            OriginalTitle = show.TitleEnglish ?? show.Title,
            TitleJapanese = show.TitleJapanese ?? string.Empty,
            AlternativeTitlesJson = JsonSerializer.Serialize(names),
            LastEpisodeNumber = after,
            AddedAt = DateTime.UtcNow,
            AiringStatus = AiringStatusNormalizer.Normalize(show.Status),
            TotalEpisodes = show.Episodes,
            Year = show.Year ?? LibraryMetadata.YearOf(show.Aired?.From),
            MediaType = LibraryMetadata.NormalizeType(show.Type),
            IsCensored = show.IsAdult,
            NextEpisode = show.NextEpisode,
            NextEpisodeAt = show.NextEpisodeAt?.UtcDateTime,
        };
    }
}
