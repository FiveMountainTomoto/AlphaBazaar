using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Run gains for ghost cards (GhostPool.GainsTable): for each card, how often it was seen on a PvP
/// board by day and the gains it carried when it had any; tools/run_sim/ghost_gains.py builds it
/// from the recorded live PvP opponents (the fight-start board fitted by real-fight: what the card
/// had over its template, tier and enchantment) where a card was seen often enough there, and from
/// simulated runs' PvP boards (run --capture-boards) for the rest.
///   {"cards": {"&lt;id&gt;": {"source": "live"|"sim", "seen": {"&lt;day&gt;": n}, "grown": [[day, {"Attr": v}], ...]}}}
/// A card draws on the nearest day it was seen (the same day first, then earlier, then later): with
/// the share of that day's sightings that carried gains it takes one of that day's gain sets at random,
/// otherwise none. The draw is fixed by the board's key and the card's place in it, so a ghost has
/// the same gains every time it is fought.
/// </summary>
public sealed class GhostGains
{
    private readonly Dictionary<Guid, (SortedDictionary<int, int> Seen, Dictionary<int, List<Dictionary<string, int>>> Grown)> _cards = new();

    public string Path { get; private init; } = "";

    public static GhostGains Load(string path)
    {
        var table = new GhostGains { Path = path };
        var root = JObject.Parse(File.ReadAllText(path));
        foreach (var (id, value) in (JObject)root["cards"]!)
        {
            var o = (JObject)value!;
            var seen = new SortedDictionary<int, int>(((JObject)o["seen"]!).Properties().ToDictionary(p => int.Parse(p.Name), p => (int)p.Value));
            var grown = new Dictionary<int, List<Dictionary<string, int>>>();
            foreach (var entry in ((JArray)o["grown"]!).OfType<JArray>())
            {
                var day = (int)entry[0];
                (grown.TryGetValue(day, out var list) ? list : grown[day] = new()).Add(
                    ((JObject)entry[1]).Properties().ToDictionary(p => p.Name, p => (int)p.Value));
            }
            table._cards[Guid.Parse(id)] = (seen, grown);
        }
        return table;
    }

    /// <summary>The gains a ghost card of this id, on a board of this day and key, at this place, has.</summary>
    public IReadOnlyDictionary<string, int>? Draw(Guid id, int day, string key, int place)
    {
        if (!_cards.TryGetValue(id, out var card) || card.Seen.Count == 0) return null;
        var near = card.Seen.Keys.OrderBy(d => Math.Abs(d - day)).ThenBy(d => d > day).First();
        var grown = card.Grown.GetValueOrDefault(near);
        if (grown is null || grown.Count == 0) return null;
        var roll = new Random(Seeds.Of(StableHash(key), Seeds.Stream.GhostGains, id.GetHashCode() ^ place));
        if (roll.NextDouble() * card.Seen[near] >= grown.Count) return null;
        return grown[roll.Next(grown.Count)];
    }

    /// <summary>FNV-1a over the key's characters (string.GetHashCode differs between processes).</summary>
    private static long StableHash(string text)
    {
        var h = 1469598103934665603UL;
        foreach (var ch in text) { h ^= ch; h *= 1099511628211UL; }
        return (long)h;
    }
}
