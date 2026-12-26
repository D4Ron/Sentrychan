using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Library;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.Services;

/// <summary>
/// Turns playing into progress: the built-in player and the watch party report where they are in an
/// episode, and it's noted as begun, then as watched. Each only once per sitting.
/// </summary>
public static class WatchTracker
{
    /// <summary>A peek isn't watching.</summary>
    private const double BegunAfter = 60;

    private static readonly Dictionary<(int, int), bool> Noted = [];
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>A season's progress changed. Raised on any thread.</summary>
    public static event Action<int>? Changed;

    public static void Report(int? seriesId, int episode, double position, double length, bool finished = false)
    {
        if (seriesId is not > 0 || episode <= 0 || length <= 0) return;
        var seen = finished || position / length >= WatchProgress.SeenAt;
        if (!seen && position < BegunAfter) return;
        lock (Noted)
        {
            // Going back into one already watched to the end starts it over, unless it's the same sitting.
            if (Noted.TryGetValue((seriesId.Value, episode), out var before) && (before || !seen)) return;
            Noted[(seriesId.Value, episode)] = seen;
        }
        _ = SaveAsync(seriesId.Value, episode, seen);
    }

    /// <summary>A new sitting: what was noted before may be noted again.</summary>
    public static void Begin(int? seriesId, int episode)
    {
        if (seriesId is { } id) lock (Noted) Noted.Remove((id, episode));
    }

    /// <summary>Something else changed it (the show page's menu).</summary>
    public static void Raise(int seriesId) => Changed?.Invoke(seriesId);

    public static async Task SaveAsync(int seriesId, int episode, bool seen)
    {
        if (App.Services?.GetService<IDbContextFactory<AppDbContext>>() is not { } factory) return;
        await Gate.WaitAsync();
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            await WatchProgress.RecordAsync(db, seriesId, episode, seen);
            // Friends hear what was watched. They used to be told so when an episode had been downloaded.
            // Never a private show: they would read its name.
            if (seen && await db.Series.FindAsync(seriesId) is { IsCensored: false, MalId: > 0 } show)
                _ = App.Services.GetService<Sentrychan.Core.Interfaces.IAccountService>()?.PostActivityAsync("watched_episode", show.Title, show.MalId, episode);
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILoggerFactory>()?.CreateLogger("Watching").LogWarning("Progress not saved: {Error}", ex.Message);
            return;
        }
        finally { Gate.Release(); }
        Changed?.Invoke(seriesId);
    }
}
