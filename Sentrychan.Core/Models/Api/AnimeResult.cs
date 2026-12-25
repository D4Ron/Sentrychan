using System.Text.Json.Serialization;

namespace Sentrychan.Core.Models.Api;

public class AnimeResult
{
    [JsonPropertyName("mal_id")]
    public int MalId { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("title_english")]
    public string? TitleEnglish { get; set; }

    [JsonPropertyName("title_japanese")]
    public string? TitleJapanese { get; set; }

    [JsonPropertyName("titles")]
    public List<AnimeTitle> Titles { get; set; } = [];

    [JsonPropertyName("images")]
    public AnimeImages Images { get; set; } = new();

    /// <summary>Wide art, from AniList only; null when a show has none.</summary>
    [JsonPropertyName("banner_url")]
    public string? BannerUrl { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("episodes")]
    public int? Episodes { get; set; }

    [JsonPropertyName("score")]
    public double? Score { get; set; }

    [JsonPropertyName("scored_by")]
    public int? ScoredBy { get; set; }

    [JsonPropertyName("rank")]
    public int? Rank { get; set; }

    [JsonPropertyName("popularity")]
    public int? Popularity { get; set; }

    [JsonPropertyName("members")]
    public int Members { get; set; }

    [JsonPropertyName("synopsis")]
    public string? Synopsis { get; set; }

    [JsonPropertyName("background")]
    public string? Background { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("season")]
    public string? Season { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("rating")]
    public string? Rating { get; set; }

    [JsonPropertyName("genres")]
    public List<AnimeTag> Genres { get; set; } = [];

    [JsonPropertyName("themes")]
    public List<AnimeTag> Themes { get; set; } = [];

    [JsonPropertyName("studios")]
    public List<AnimeTag> Studios { get; set; } = [];

    [JsonPropertyName("aired")]
    public AnimeAired? Aired { get; set; }

    [JsonPropertyName("broadcast")]
    public AnimeBroadcast? Broadcast { get; set; }

    [JsonPropertyName("relations")]
    public List<AnimeRelation> Relations { get; set; } = [];

    // ── From AniList only ──

    /// <summary>The next episode to air, and when. Null when none is scheduled.</summary>
    [JsonPropertyName("next_episode")]
    public int? NextEpisode { get; set; }

    [JsonPropertyName("next_episode_at")]
    public DateTimeOffset? NextEpisodeAt { get; set; }

    /// <summary>
    /// How much of the first air date is known. A show announced for "2027" comes with 1 January, which
    /// isn't a date anyone gave. MyAnimeList gives whole dates, so what's stored from there counts as known.
    /// </summary>
    [JsonPropertyName("start_month_known")]
    public bool StartMonthKnown { get; set; } = true;

    [JsonPropertyName("start_day_known")]
    public bool StartDayKnown { get; set; } = true;

    /// <summary>Episodes of a few minutes.</summary>
    [JsonPropertyName("is_short")]
    public bool IsShort { get; set; }

    // Computed — not from API
    public bool IsAdult => Rating?.StartsWith("Rx", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// How many episodes have aired. Counted on from the next one's date, since this may have been
    /// stored days ago. Null when nothing says.
    /// </summary>
    public int? AiredEpisodes(DateTimeOffset now)
    {
        var status = Services.AiringStatusNormalizer.Normalize(Status);
        if (status == Services.AiringStatusNormalizer.NotYetAired) return 0;
        if (status == Services.AiringStatusNormalizer.Finished) return Episodes;
        if (NextEpisode is not { } next || NextEpisodeAt is not { } at) return null;
        var aired = next - 1 + (now < at ? 0 : (int)((now - at).TotalDays / 7) + 1);
        return Episodes is { } all ? Math.Min(aired, all) : aired;
    }

    public string DisplayTitle => TitleEnglish ?? Title;
    public string LargeImageUrl => Images.Jpg.LargeImageUrl ?? Images.Jpg.ImageUrl ?? string.Empty;
}