using System.Text.Json;

namespace Sentrychan.Core.Library;

/// <param name="Since">When it was found to be missing.</param>
/// <param name="Tries">How often it has been searched for.</param>
public sealed record MissedEpisode(DateTime Since, DateTime? LastTry, int Tries);

/// <summary>
/// Episodes that are out, that a followed show doesn't have, and that the feeds won't bring any more. A feed
/// only holds the latest few dozen releases: with the computer off for some days an episode came and went
/// unseen, the next one was taken, and the hole stayed for good. These are searched for by name, soon at
/// first and then less and less often.
/// </summary>
public sealed class CatchUp
{
    public const string ListKey = "CatchUpEpisodes";
    public const string EnabledKey = "CatchUpMissedEpisodes";

    /// <summary>
    /// A show further behind than this was joined in the middle on purpose (episode 1,150 of something);
    /// it isn't filled in from the start.
    /// </summary>
    public const int MostBehind = 26;

    /// <summary>How many are searched for in one check.</summary>
    public const int PerCheck = 4;

    private static readonly double[] WaitHours = [0, 1, 3, 6, 12, 24];
    internal const int GiveUpAfter = 20;

    private readonly Dictionary<string, MissedEpisode> _list;
    public bool Changed { get; private set; }

    public CatchUp(string? json = null)
    {
        try { _list = string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<Dictionary<string, MissedEpisode>>(json) ?? []; }
        catch (JsonException) { _list = []; }
    }

    private static string Key(int malId, int episode) => $"{malId}:{episode}";

    public void Note(int malId, int episode, DateTime now)
    {
        if (malId > 0 && episode > 0) Changed |= _list.TryAdd(Key(malId, episode), new(now, null, 0));
    }

    public void Done(int malId, int episode) => Changed |= _list.Remove(Key(malId, episode));

    public void Tried(int malId, int episode, DateTime now)
    {
        if (!_list.TryGetValue(Key(malId, episode), out var m)) return;
        _list[Key(malId, episode)] = m with { LastTry = now, Tries = m.Tries + 1 };
        Changed = true;
    }

    public bool IsDue(int malId, int episode, DateTime now) =>
        _list.TryGetValue(Key(malId, episode), out var m) && IsDue(m, now);

    private static bool IsDue(MissedEpisode m, DateTime now) =>
        m.Tries < GiveUpAfter && (m.LastTry is not { } last || now - last >= TimeSpan.FromHours(WaitHours[Math.Min(m.Tries, WaitHours.Length - 1)]));

    /// <summary>What to look for now: the ones tried least first, and a show's episodes in order.</summary>
    public IReadOnlyList<(int MalId, int Episode)> Due(DateTime now) =>
        _list.Where(e => IsDue(e.Value, now))
            .Select(e => (Parts: e.Key.Split(':'), e.Value))
            .Where(e => e.Parts.Length == 2)
            .Select(e => (MalId: int.Parse(e.Parts[0]), Episode: int.Parse(e.Parts[1]), e.Value.Tries))
            .OrderBy(e => e.Tries).ThenBy(e => e.MalId).ThenBy(e => e.Episode)
            .Select(e => (e.MalId, e.Episode)).ToList();

    /// <summary>Drops shows that aren't followed any more.</summary>
    public void KeepOnly(IEnumerable<int> malIds)
    {
        var known = malIds.Select(id => id + ":").ToList();
        foreach (var key in _list.Keys.Where(k => !known.Any(k.StartsWith)).ToList()) Changed |= _list.Remove(key);
    }

    public string Save() => JsonSerializer.Serialize(_list);
}
