using System.Collections.Concurrent;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Gives the combat engine what TActionCardTransform needs: the run layer's spawn-query evaluator
/// over GameData. A transform's query is evaluated like any shelf (IgnoreHero, AllowDuplicates,
/// Limit...), and TSpawnBehaviorInheritTier, which the shelf evaluator has no use for, is applied
/// here: the new card takes the transformed card's tier, or the highest tier it has below that.
///
/// A tier-inheriting query is evaluated without the day's tier table. The table only picks the
/// tier, and inheriting replaces whatever it picks; rolled first, it made the transform fail
/// whenever it landed on a tier the card lacks. Virus has no Bronze, so on day 4 most of the
/// sandbox's Virus transforms did nothing, while live none was skipped (20 transforms from 32
/// uses in the two Virus fights, every use that had a Small item to take). Of the 70-odd
/// transform abilities only Virus and Blender inherit tier without already ignoring the table.
/// </summary>
public static class Transforms
{
    private static readonly ConcurrentDictionary<JObject, JObject> WithoutTierTable = new(ReferenceEqualityComparer.Instance);

    public static void Install(CardRepository repo, RunData data, Func<string> hero, Func<int> day, Func<Guid, bool>? withheld = null)
    {
        CombatEngine.TransformContexts = repo.TransformContexts;
        CombatEngine.TransformPicker = (context, target, rng) =>
        {
            if (CopyOfBoardCard(context, target, rng) is { } copy) return new() { copy };
            var behaviors = ((context["Behaviors"] as JArray) ?? new JArray()).OfType<JObject>().ToList();
            var inherit = behaviors.Any(b => (string?)b["$type"] == "TSpawnBehaviorInheritTier" && ((bool?)b["Inherits"] ?? false));
            var query = inherit && behaviors.All(b => (string?)b["$type"] != "TSpawnBehaviorIgnoreTierTable")
                ? WithoutTierTable.GetOrAdd(context, original =>
                {
                    var copy = (JObject)original.DeepClone();
                    if (copy["Behaviors"] is not JArray list) copy["Behaviors"] = list = new JArray();
                    list.Add(new JObject { ["$type"] = "TSpawnBehaviorIgnoreTierTable" });
                    return copy;
                })
                : context;
            var offers = new SpawnQuery(data, rng).Evaluate(query, new SpawnQuery.Input { Hero = hero(), Day = day(), InheritedSize = target.Size.ToString(), Withheld = withheld });
            var picks = new List<(TCardBase Template, ETier Tier)>();
            foreach (var offer in offers)
            {
                if (!repo.Items.TryGetValue(offer.Card.Id, out var template)) continue;
                var tier = inherit ? Inherit(offer.Card, target.Tier) : RunData.ToTier(offer.Tier);
                picks.Add((template, tier));
            }
            return picks;
        };
    }

    /// <summary>
    /// TSpawnFilterTarget: "transform into a copy of another Small item you have" (Hologram
    /// Projector). The shelf evaluator has no board, so this resolves the filter's random target
    /// on the transforming card's own board: another card passing its size, id and tag conditions,
    /// copied at its tier.
    /// </summary>
    private static (TCardBase Template, ETier Tier)? CopyOfBoardCard(JObject context, CardInstance source, Random rng)
    {
        var filter = context.SelectTokens("Groups[*].Filters[*]").OfType<JObject>()
            .FirstOrDefault(f => (string?)f["$type"] == "TSpawnFilterTarget");
        if (filter is null || source.Owner is not Combatant owner) return null;
        var conditions = filter.SelectToken("Target.Conditions") as JObject;
        var pool = owner.BoardCards.Where(c => !ReferenceEquals(c, source) && c.State == ECardState.Alive
                                               && Passes(conditions, c)).ToList();
        if (pool.Count == 0) return null;
        var pick = pool[rng.Next(pool.Count)];
        return (pick.Template, pick.Tier);
    }

    private static bool Passes(JObject? condition, CardInstance card)
    {
        if (condition is null) return true;
        var negate = (bool?)condition["IsNot"] ?? false;
        bool result = (string?)condition["$type"] switch
        {
            "TCardConditionalAnd" => ((condition["Conditions"] as JArray) ?? new JArray()).OfType<JObject>().All(c => Passes(c, card)),
            "TCardConditionalOr" => ((condition["Conditions"] as JArray) ?? new JArray()).OfType<JObject>().Any(c => Passes(c, card)),
            "TCardConditionalSize" => ((condition["Sizes"] as JArray) ?? new JArray()).Select(x => (string?)x).Contains(card.Size.ToString()),
            "TCardConditionalId" => (string?)condition["Id"] == card.Template.Id.ToString(),
            "TCardConditionalTag" => ((condition["Tags"] as JArray) ?? new JArray()).Select(x => (string?)x)
                .Any(t => card.Template.Tags.Any(own => own.ToString() == t)),
            _ => true,
        };
        return result != negate;
    }

    private static ETier Inherit(RunData.CardMeta card, ETier wanted)
    {
        var have = card.Tiers.Select(RunData.ToTier).Where(t => t <= wanted).DefaultIfEmpty(RunData.ToTier(card.StartingTier)).Max();
        return have;
    }
}
