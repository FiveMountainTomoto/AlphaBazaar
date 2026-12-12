using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Checks only (run --policy human --odds FILE): picks hour encounters, event steps, level-up rewards and monsters with the odds
/// real players showed (tools/s20/human_odds.py, {"encounter"|"step"|"levelup"|"monster": {id: weight}}; 1 for an id it does not have),
/// drawn among the options by weight. Cards are bought by a fixed rule with no skill in it (merge, else buy with probability 0.6),
/// so its boards are weak: what fights give is only comparable with --win-fights. The event audit's "human" policy
/// (bazaar_event_audit_20261124 simsrc/RunSim/EventAudit.cs).
/// </summary>
public sealed class HumanOdds : IRunPolicy
{
    private readonly JObject _odds;
    private readonly Random _rng;

    public HumanOdds(JObject odds, int seed) => (_odds, _rng) = (odds, new Random(seed * 7919 + 13));

    private int Weighted(Decision d, List<int> among, string table)
    {
        var weights = among.Select(i => d.Options[i].Encounter is { } id && _odds[table]?[id.ToString()] is { } v ? (double)v : 1.0).ToList();
        var roll = _rng.NextDouble() * weights.Sum();
        for (var i = 0; i < weights.Count; i++)
            if ((roll -= weights[i]) <= 0) return among[i];
        return among[^1];
    }

    public int Choose(RunSimulator run, Decision d)
    {
        var among = Enumerable.Range(0, d.Options.Count).Where(i => d.Options[i].Kind != "sell").ToList();
        if (among.Count == 0) return 0;
        switch (d.Kind)
        {
            case "encounter": return Weighted(d, among, "encounter");
            case "levelup": return Weighted(d, among, "levelup");
            case "event_step": return Weighted(d, among, "step");
            case "monster": return Weighted(d, among, "monster");
            case "event_offer" or "loot":
                var takes = among.Where(i => d.Options[i].Kind == "take").ToList();
                return takes.Count > 0 ? takes[_rng.Next(takes.Count)] : among[^1];
            case "shop":
                var o = run.Observe();
                var held = o.Board.Concat(o.Stash).Concat(o.Skills).ToList();
                var merges = among.Where(i => d.Options[i].Kind == "buy" && held.Any(h => h.Card.Id == d.Options[i].Card && h.Tier == d.Options[i].Tier)).ToList();
                if (merges.Count > 0) return merges[0];
                var buys = among.Where(i => d.Options[i].Kind == "buy").ToList();
                if (buys.Count > 0 && _rng.NextDouble() < 0.6) return buys[_rng.Next(buys.Count)];
                if (buys.Count == 0 && o.Window is { Count: > 0 } && o.Stash.Count > 0 && _rng.NextDouble() < 0.6)
                {
                    var sells = Enumerable.Range(0, d.Options.Count).Where(i => d.Options[i].Kind == "sell" && o.Stash.Any(h => h.Card.Id == d.Options[i].Card)).ToList();
                    if (sells.Count > 0) return sells.OrderBy(i => d.Options[i].Price).First();
                }
                var reroll = among.Where(i => d.Options[i].Kind == "reroll").Select(i => (int?)i).FirstOrDefault();
                if (reroll is { } r && o.Gold >= d.Options[r].Price + 8 && _rng.NextDouble() < 0.5) return r;
                return among[^1];
            default: return among[_rng.Next(among.Count)];
        }
    }
}
