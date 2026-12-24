using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using System.Linq;

namespace Sentrychan.UI.ViewModels;

/// <summary>A show in the middle of being watched, on the library's first shelf.</summary>
public sealed class KeepWatchingVm(Series season, int episode, bool isStarted, ShowGroup show)
{
    public Series Season { get; } = season;
    public int Episode { get; } = episode;
    public string Title { get; } = show.Title;
    public string PosterPath => Season.PosterPath;
    public string Where => show.Seasons.Select(ShowLibrary.SeasonOf).Distinct().Count() > 1
        ? $"Season {ShowLibrary.SeasonOf(Season)}, episode {Episode}" : $"Episode {Episode}";
    public string Action { get; } = isStarted ? "Continue" : "Play next";
}
