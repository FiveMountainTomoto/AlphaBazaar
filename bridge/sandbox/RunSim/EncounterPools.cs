using System.Collections.Concurrent;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// B5: what an encounter could give, for the observation only (env-server --pools). A merchant's
/// stock, an event's card offers, and the cards its steps (and the encounters they lead to) spawn
/// are sampled with SpawnQuery at the day's tier odds, on this class's own random numbers (seeded
/// by encounter and day, so the summary is the same whichever run asks; the run's own random
/// numbers are never touched). The samples are cached per (encounter, day, hero); the summary adds
/// what depends on the run (cards already held, affordable, tags shared with the board).
///
/// Summary, PL floats: has cards; cards per deal / 5; tier shares (5); size shares (3); item and
/// skill shares; price mean, min, max / 20; log(1 + distinct cards) / 5; the mean of the card's
/// 12 template numbers (Encoder features 4..15); shares already held (same card), held at the same
/// tier (a merge), affordable now, sharing a tag with a board item; then the shares of the 16
/// commonest tags among the hero's cards; then what choosing it gives besides cards (Rewards): gold,
/// experience, income, max health, prestige from its OnCardSelected abilities (an event: the mean over
/// the steps it deals), whether it upgrades, enchants or changes an item's numbers, and the steps'
/// mean price.
/// </summary>
public sealed class EncounterPools
{
    public const int Samples = 32;
    public const int Tags = 16;
    public const int R = 9;
    public const int PL = 1 + 1 + 5 + 3 + 2 + 3 + 1 + 12 + 4 + Tags + R;

    private readonly RunData _data;
    private readonly string _hero;
    private readonly Func<RunData.CardMeta, string, float[]> _features;
    private readonly string[] _tags;
    // Lazy: the runs of one env-server (threads) meet the same encounters on the same day; one samples, the others wait.
    // The last part: the skills held that the encounter's groups ask for (partner skills), "" for none.
    private readonly ConcurrentDictionary<(Guid, int, string), Lazy<Sampled?>> _cache = new();
    private readonly ConcurrentDictionary<Guid, HashSet<Guid>> _askedSkills = new();
    // The card scans behind SpawnQuery, shared by every sample (the same draws, much faster).
    private readonly SpawnQuery.Memo _memo = new();

    /// <summary>The samples as distinct (card, tier, price) with their share of all dealt cards.</summary>
    private sealed record Sampled(List<(RunData.CardMeta Card, string Tier, int Price, float Share)> Distinct, float[] Static)
    {
        /// <summary>Top()'s answer, kept once asked (k is fixed per process).</summary>
        public List<(RunData.CardMeta Card, string Tier, float Share)>? Top;
    }

    public EncounterPools(RunData data, string hero, Func<RunData.CardMeta, string, float[]> features)
    {
        (_data, _hero, _features) = (data, hero, features);
        _tags = data.Cards.Values
            .Where(c => c.Eligibility == "Always" && (c.Heroes.Contains(hero) || c.Heroes.Contains("Common")))
            .SelectMany(c => c.Tags).GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(Tags).Select(g => g.Key).ToArray();
    }

    /// <summary>The summary for an encounter (merchant, event, pedestal, event step, level-up
    /// reward) on a day, or null when it deals no cards.</summary>
    public float[]? For(Guid encounter, RunObservation o)
    {
        var sampled = SampledFor(encounter, o);
        if (sampled is null) return null;
        var x = (float[])sampled.Static.Clone();
        var ids = new HashSet<Guid>();
        var idTier = new HashSet<(Guid, string)>();
        foreach (var h in o.Board.Concat(o.Stash).Concat(o.Skills))
        {
            ids.Add(h.Card.Id);
            idTier.Add((h.Card.Id, h.Tier));
        }
        var boardTags = o.Board.SelectMany(h => h.Card.Tags).ToHashSet();
        var at = 1 + 1 + 5 + 3 + 2 + 3 + 1 + 12;
        foreach (var (card, tier, price, share) in sampled.Distinct)
        {
            if (ids.Contains(card.Id)) x[at] += share;
            if (idTier.Contains((card.Id, tier))) x[at + 1] += share;
            if (price <= o.Gold) x[at + 2] += share;
            if (boardTags.Count > 0 && card.Tags.Any(boardTags.Contains)) x[at + 3] += share;
        }
        return x;
    }

    /// <summary>The k likeliest (card, tier) an encounter deals on the observation's day, with their
    /// share of the cards dealt (exp-085: the network averages its own card vectors with these).</summary>
    public List<(RunData.CardMeta Card, string Tier, float Share)> Top(Guid encounter, RunObservation o, int k)
    {
        var sampled = SampledFor(encounter, o);
        if (sampled is null) return new();
        return sampled.Top ??= sampled.Distinct.GroupBy(d => (d.Card, d.Tier))
            .Select(g => (g.Key.Card, g.Key.Tier, g.Sum(d => d.Share)))
            .OrderByDescending(t => t.Item3).ThenBy(t => t.Card.Id).ThenBy(t => t.Tier, StringComparer.Ordinal)
            .Take(k).ToList();
    }

    private Sampled? SampledFor(Guid encounter, RunObservation o)
    {
        var asked = _askedSkills.GetOrAdd(encounter, id =>
            Queries(id).SelectMany(q => (q["Groups"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                       .Select(g => SkillAsked(g["Prerequisites"])).OfType<Guid>().ToHashSet());
        var held = asked.Count == 0 ? new List<Guid>()
            : o.Skills.Select(h => h.Card.Id).Where(asked.Contains).Distinct().OrderBy(id => id).ToList();
        return _cache.GetOrAdd((encounter, o.Day, string.Join(",", held)),
                               key => new Lazy<Sampled?>(() => Sample(key.Item1, key.Item2, held.ToHashSet()))).Value;
    }

    /// <summary>The skill a group is only dealt with (a Season 20 merchant's partner groups: at least one of
    /// the partner's skill among the player's), or null. The pools judge no other prerequisite.</summary>
    internal static Guid? SkillAsked(JToken? prerequisites)
        => ((prerequisites as JArray) ?? new JArray()).OfType<JObject>()
            .Where(p => (string?)p["$type"] == "TPrerequisiteCardCount" && (string?)p["Comparison"] == "GreaterThanOrEqual" && ((int?)p["Amount"] ?? 0) >= 1
                        && ((string?)J.At(p, "Subject", "TargetSection") ?? "").Contains("Skills")
                        && (string?)J.At(p, "Subject", "Conditions", "$type") == "TCardConditionalId")
            .Select(p => Guid.TryParse((string?)J.At(p, "Subject", "Conditions", "Id"), out var id) ? id : (Guid?)null)
            .FirstOrDefault(id => id is not null);

    private List<JObject> Queries(Guid encounter)
    {
        var queries = new List<JObject>();
        if (_data.MerchantsById.TryGetValue(encounter, out var merchant)) queries.Add(merchant.SpawnContext);
        else if (_data.EncounterRows.TryGetValue(encounter, out var row))
            Collect(row, queries, new HashSet<JObject>(ReferenceEqualityComparer.Instance), 0);
        return queries;
    }

    private Sampled? Sample(Guid encounter, int day, HashSet<Guid> skills)
    {
        var queries = Queries(encounter);
        var rewards = new float[R];
        if (!_data.MerchantsById.ContainsKey(encounter) && _data.EncounterRows.TryGetValue(encounter, out var row)) rewards = Rewards(row);
        var x = new float[PL];
        Array.Copy(rewards, 0, x, PL - R, R);
        var none = new List<(RunData.CardMeta, string, int, float)>();
        if (queries.Count == 0) return rewards.Any(v => v != 0) ? new Sampled(none, x) : null;

        // Guid.GetHashCode is a function of the bytes (HashCode.Combine is seeded per process).
        var rng = new Random((encounter.GetHashCode() * 31 + day) & 0x7fffffff);
        var spawn = new SpawnQuery(_data, rng) { Cache = _memo };
        var offers = new List<Offer>();
        var deals = 0;
        for (var s = 0; s < Samples; s++)
            foreach (var query in queries)
            {
                var dealt = spawn.Evaluate(query, new SpawnQuery.Input { Hero = _hero, Day = day,
                    GroupAllowed = prerequisites => SkillAsked(prerequisites) is not { } skill || skills.Contains(skill) });
                if (dealt.Count == 0) continue;
                offers.AddRange(dealt);
                deals++;
            }
        if (offers.Count == 0) return rewards.Any(v => v != 0) ? new Sampled(none, x) : null;

        var n = (float)offers.Count;
        var i = 0;
        x[i++] = 1;
        x[i++] = offers.Count / (float)Math.Max(1, deals) / 5f;
        foreach (var tier in RunData.TierOrder) x[i++] = offers.Count(f => f.Tier == tier) / n;
        foreach (var size in new[] { "Small", "Medium", "Large" }) x[i++] = offers.Count(f => f.Card.Size == size) / n;
        x[i++] = offers.Count(f => f.Card.Type == "Item") / n;
        x[i++] = offers.Count(f => f.Card.Type == "Skill") / n;
        x[i++] = (float)offers.Average(f => f.Price) / 20f;
        x[i++] = offers.Min(f => f.Price) / 20f;
        x[i++] = offers.Max(f => f.Price) / 20f;
        x[i++] = (float)Math.Log(1 + offers.Select(f => f.Card.Id).Distinct().Count()) / 5f;
        var mean = new float[12];
        foreach (var f in offers)
        {
            var feat = _features(f.Card, f.Tier);
            for (var a = 0; a < 12; a++) mean[a] += feat[4 + a] / n;
        }
        foreach (var v in mean) x[i++] = v;
        i += 4;  // the run-dependent shares, filled in For()
        foreach (var tag in _tags) x[i++] = offers.Count(f => f.Card.Tags.Contains(tag)) / n;
        var distinct = offers.GroupBy(f => (f.Card, f.Tier, f.Price))
            .Select(g => (g.Key.Card, g.Key.Tier, g.Key.Price, g.Count() / n)).ToList();
        return new Sampled(distinct, x);
    }

    /// <summary>Rewards besides cards: an event's mean over the steps it deals (ids in its selection),
    /// a step's or level-up reward's own abilities, a pedestal's behaviour.</summary>
    private float[] Rewards(JObject row)
    {
        var steps = new List<JObject>();
        if (J.At(row, "SelectionContext", "SpawnContext") is JObject selection)
            foreach (var filter in selection.SelectTokens("Groups[*].Filters[*]").OfType<JObject>())
                if ((string?)filter["$type"] == "TSpawnFilterIdList")
                    foreach (var raw in (filter["Ids"] as JArray)?.Select(t => (string?)t) ?? Enumerable.Empty<string?>())
                        if (Guid.TryParse(raw, out var id) && _data.EncounterRows.TryGetValue(id, out var step)
                            && (string?)step["$type"] == "TCardEncounterStep")
                            steps.Add(step);
        if (steps.Count == 0) return Own(row);
        var mean = new float[R];
        foreach (var step in steps)
        {
            var own = Own(step);
            for (var i = 0; i < R; i++) mean[i] += own[i] / steps.Count;
        }
        return mean;
    }

    private static float[] Own(JObject row)
    {
        var r = new float[R];
        var behavior = (string?)J.At(row, "Behavior", "$type");
        if (behavior == "TPedestalBehaviorUpgrade") r[5] = 1;
        if (behavior == "TPedestalBehaviorEnchant") r[6] = 1;
        r[8] = ((int?)J.At(row, "Attributes", "BuyPrice") ?? 0) / 20f;
        foreach (var ability in (row["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            if ((string?)J.At(ability, "Trigger", "$type") != "TTriggerOnCardSelected" || ability["Action"] is not JObject action) continue;
            switch ((string?)action["$type"])
            {
                case "TActionPlayerModifyAttribute":
                    var amount = Amount(action["Value"]) * ((string?)action["Operation"] == "Subtract" ? -1 : 1);
                    var at = (string?)action["AttributeType"] switch
                    {
                        "Gold" => 0, "Experience" => 1, "Income" => 2, "HealthMax" => 3, "Prestige" => 4, _ => -1,
                    };
                    if (at >= 0) r[at] += (float)amount / new[] { 20f, 5f, 5f, 200f, 5f }[at];
                    break;
                case "TActionCardUpgrade": r[5] = 1; break;
                case "TActionCardEnchant" or "TActionCardEnchantRandom": r[6] = 1; break;
                case "TActionCardModifyAttribute": r[7] = 1; break;
            }
        }
        return r;
    }

    /// <summary>A fixed value, or a range's middle; values that depend on the run count as 0.</summary>
    private static double Amount(JToken? token) => token is not JObject v ? 0 : (string?)v["$type"] switch
    {
        "TFixedValue" => (double?)v["Value"] ?? 0,
        "TRangeValue" => (((double?)v["MinValue"] ?? 0) + ((double?)v["MaxValue"] ?? (double?)v["MinValue"] ?? 0)) / 2,
        _ => 0,
    };

    /// <summary>Card queries an encounter row can run: its selection's (cards rather than steps),
    /// every SpawnContext in its abilities (a step's TActionGameSpawnCards), the steps it deals
    /// and the encounter it leads to, a few levels deep. Queries that deal steps evaluate to no
    /// cards and drop out when sampled.</summary>
    private void Collect(JObject row, List<JObject> queries, HashSet<JObject> seen, int depth)
    {
        if (depth > 3 || !seen.Add(row)) return;
        if (J.At(row, "SelectionContext", "SpawnContext") is JObject selection)
        {
            queries.Add(selection);
            foreach (var group in (selection["Groups"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                foreach (var filter in (group["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                    if ((string?)filter["$type"] == "TSpawnFilterIdList")
                        foreach (var raw in (filter["Ids"] as JArray)?.Select(t => (string?)t) ?? Enumerable.Empty<string?>())
                            if (Guid.TryParse(raw, out var id) && _data.EncounterRows.TryGetValue(id, out var step))
                                Collect(step, queries, seen, depth + 1);
        }
        if (row["Abilities"] is JObject abilities)
            foreach (var token in abilities.SelectTokens("$..SpawnContext").OfType<JObject>())
                queries.Add(token);
        if (Guid.TryParse((string?)row["NextEncounterOnSelection"], out var next) && _data.EncounterRows.TryGetValue(next, out var nextRow))
            Collect(nextRow, queries, seen, depth + 1);
    }
}
