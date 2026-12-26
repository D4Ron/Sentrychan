using System.Net;

namespace Sentrychan.Core.Services;

/// <summary>The link behind a release no longer exists: whoever posted it, or the site, took it down.</summary>
public sealed class ReleaseGoneException() : Exception(Reason)
{
    /// <summary>
    /// Shown on the failed download, and how <see cref="Library.EpisodeLedger"/> tells a dead link (only that
    /// release is out) from a download that failed for another reason (the episode rests a while).
    /// </summary>
    public const string Reason = "This release was taken down, so there's nothing left to download. Another one of the same episode will do.";
}

/// <summary>Whether a release that was seen a while ago is still there.</summary>
public static class ReleaseLink
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Sentrychan/2.0");
        return http;
    }

    /// <summary>Only these say the release itself is gone; anything else can be the site having a bad moment.</summary>
    public static bool MeansGone(HttpStatusCode status) => status is HttpStatusCode.NotFound or HttpStatusCode.Gone;

    /// <summary>True only when the site says so. A magnet has no page to ask, and no answer proves nothing.</summary>
    public static async Task<bool> IsGoneAsync(string link, CancellationToken ct = default)
    {
        if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var response = await Http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, ct);
            return MeansGone(response.StatusCode);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }
}
