namespace Sentrychan.Core.Party;

/// <summary>A spot in the episode where the room got loud.</summary>
public sealed record PartyMoment(double At, int Count, string Reaction);

/// <summary>Finds the spots people will want to talk about afterwards, from who shouted when.</summary>
public static class PartyMoments
{
    private const double Within = 12;

    /// <summary>The loudest spots in the order they came. One shout alone isn't a moment.</summary>
    public static List<PartyMoment> Loudest(IEnumerable<(double At, string Text)> shouts, int most = 3)
    {
        var left = shouts.OrderBy(s => s.At).ToList();
        var found = new List<PartyMoment>();
        while (found.Count < most)
        {
            List<(double At, string Text)> best = [];
            for (var i = 0; i < left.Count; i++)
            {
                var spot = left.Skip(i).TakeWhile(s => s.At - left[i].At <= Within).ToList();
                if (spot.Count > best.Count) best = spot;
            }
            if (best.Count < 2) break;
            found.Add(new(best[0].At, best.Count, best.GroupBy(s => s.Text).MaxBy(g => g.Count())!.Key));
            left.RemoveAll(s => s.At >= best[0].At && s.At <= best[^1].At);
        }
        return [.. found.OrderBy(m => m.At)];
    }
}
