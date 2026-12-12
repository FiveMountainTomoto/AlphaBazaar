using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// What a merchant can put on the shelf, by sampling the simulator's own stocking many times.
///
///   shop-pool --visits visits.jsonl --out pools.jsonl [--samples 2000]
///
/// Each visit line: {visit_id, merchant (encounter template id), day, hero, owned_skills: [ids],
/// held: [{id, tier}], exclude: [ids]}. The answer lists every (card, tier) the simulator's
/// stocking produced and how often, so a live shelf can be checked card by card: an offer outside
/// the pool is a rule the simulator does not have; tiers can be compared against the frequencies.
/// </summary>
public static class ShopPool
{
    public static int Execute(string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var data = RunData.Load(dbPath);
        var samples = int.TryParse(Arg("--samples"), out var n) ? n : 2000;
        using var output = new StreamWriter(Arg("--out") ?? "shop_pools.jsonl");
        foreach (var line in File.ReadLines(Arg("--visits")!))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var visit = JObject.Parse(line);
            var merchantId = Guid.Parse((string)visit["merchant"]!);
            var merchant = data.MerchantsById.GetValueOrDefault(merchantId);
            if (merchant == null)
            {
                output.WriteLine(JsonConvert.SerializeObject(new { visit_id = (string?)visit["visit_id"], error = "not a merchant the simulator knows" }));
                continue;
            }
            var held = ((JArray?)visit["held"] ?? new JArray())
                .Select(h => (Id: Guid.Parse((string)h["id"]!), Tier: (string?)h["tier"] ?? "Bronze")).ToList();
            var pool = new Dictionary<string, Dictionary<string, int>>();
            var spawn = new SpawnQuery(data, new Random(17));
            for (var i = 0; i < samples; i++)
            {
                var input = new SpawnQuery.Input
                {
                    Hero = (string?)visit["hero"] ?? "Vanessa",
                    Day = (int?)visit["day"] ?? 1,
                    MerchantShelf = true,
                    Owned = ((JArray?)visit["owned_skills"] ?? new JArray()).Select(x => Guid.Parse((string)x!)).ToHashSet(),
                    Exclude = ((JArray?)visit["exclude"] ?? new JArray()).Select(x => Guid.Parse((string)x!)).ToHashSet(),
                    // Same as RunSimulator.Stock: a card held above the slot's tier is not dealt.
                    // A partner hero's groups need the partner's skill; other prerequisites are not judged.
                    GroupAllowed = prerequisites => EncounterPools.SkillAsked(prerequisites) is not { } skill
                        || ((JArray?)visit["owned_skills"] ?? new JArray()).Any(x => Guid.Parse((string)x!) == skill),
                    HeldTiers = held.Where(h => h.Tier is not ("Diamond" or "Legendary"))
                        .GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.Max(h => Array.IndexOf(RunData.TierOrder, h.Tier))),
                };
                foreach (var offer in spawn.Evaluate(merchant.SpawnContext, input))
                {
                    var tier = offer.Tier;
                    // Same as RunSimulator.Stock: a held copy below Diamond sets the offer to its tier.
                    var heldTier = held.Where(h => h.Id == offer.Card.Id && h.Tier is not ("Diamond" or "Legendary"))
                        .Select(h => Array.IndexOf(RunData.TierOrder, h.Tier)).DefaultIfEmpty(-1).Max();
                    if (heldTier >= 0 && offer.Card.HasTier(RunData.TierOrder[heldTier]))
                        tier = RunData.TierOrder[heldTier];
                    var key = offer.Card.Id.ToString();
                    if (!pool.TryGetValue(key, out var tiers)) pool[key] = tiers = new();
                    tiers[tier] = tiers.GetValueOrDefault(tier) + 1;
                }
            }
            output.WriteLine(JsonConvert.SerializeObject(new
            {
                visit_id = (string?)visit["visit_id"],
                merchant = merchant.Name,
                pricing = new { merchant.SaleChance, merchant.SaleMultiplier, merchant.SaleCount, merchant.FlatDiscount,
                                merchant.AlwaysMultiplier, merchant.Free, merchant.PickOne },
                samples,
                pool,
                unsupported = SpawnQuery.Unsupported,
            }));
        }
        return 0;
    }
}
