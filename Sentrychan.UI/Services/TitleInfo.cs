using System.Collections.Generic;
using System.Threading.Tasks;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;

namespace Sentrychan.UI.Services;

/// <summary>Fetches the story (and cover) of a title added from a list that didn't have them. Once per title and run.</summary>
public static class TitleInfo
{
    private static readonly HashSet<(string, string)> Asked = [];

    public static bool Lacks(Manga manga) =>
        manga.Id > 0 && (string.IsNullOrWhiteSpace(manga.Description) || string.IsNullOrWhiteSpace(manga.CoverPath)) && !Asked.Contains((manga.Source, manga.SourceId));

    /// <summary>True when something was added. Call on the UI thread.</summary>
    public static async Task<bool> FillAsync(Manga manga, IMangaService library, IMangaSourceService? source)
    {
        // The registry answers with a stand-in for a source that's gone; that one knows nothing of this title.
        if (!Lacks(manga) || source == null || source.SourceName != manga.Source || !Asked.Add((manga.Source, manga.SourceId))) return false;
        try
        {
            var details = await source.GetDetailsAsync(manga.SourceId);
            if (details == null || string.IsNullOrWhiteSpace(details.Description) && string.IsNullOrEmpty(details.CoverUrl)) return false;
            await library.FillInfoAsync(manga.Id, details.Description, details.CoverUrl);
            if (string.IsNullOrWhiteSpace(manga.Description)) manga.Description = details.Description;
            if (string.IsNullOrWhiteSpace(manga.CoverPath)) manga.CoverPath = details.CoverUrl;
            return true;
        }
        catch { return false; } // the card does without
    }
}
