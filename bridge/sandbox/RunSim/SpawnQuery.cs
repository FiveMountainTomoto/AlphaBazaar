using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <param name="Enchantment">Dealt enchanted: a group that asks for cards eligible for given
/// enchantments deals them with one of those (Shiny!'s three small items, Hef's Fiery slot).</param>
public sealed record Offer(RunData.CardMeta Card, string Tier, int Price, string? Enchantment = null)
{
    /// <summary>A TSpawnFilterUpgrade slot: a copy of a card the player holds, at its tier;
    /// taking it lifts the player's card a tier instead of adding one.</summary>
    public bool Upgrades { get; init; }
    /// <summary>Dealt Tiny (a Tiny package's item, Farai's and Pearl's Dig Site's one Tiny offer).</summary>
    public bool Tiny { get; init; }
    public int Cells => Tiny ? new Held { Card = Card, Tier = Tier, Deltas = { [BazaarGameShared.Domain.Core.Types.ECardAttributeType.Tiny] = 1 } }.Cells : Card.Cells;
}

/// <summary>
/// Evaluates a TSpawnContextQuery (a merchant's stock, a level-up's skill choice)
/// against the card table. The shared DLL only ships the query's data types; the
/// evaluator is the server's, so this follows the data's own vocabulary:
///
/// - each slot rolls a tier from the day's odds, unless a Tier behaviour fixes it
///   or IgnoreTierTable keeps the card's starting tier; a card can be offered at a
///   tier it has, and DownShiftTier steps down when the rolled tier has nothing;
/// - a card must be SpawningEligibility Always (an explicit id list may name others);
/// - by default only the player's hero's cards; IncludeCommonAndHero adds Common ones,
///   IgnoreHero takes every hero's, ExcludePlayerHero every hero's but the player's
///   (Common included), and a hero constraint in the query decides alone (Curio and
///   Private Pitchfork: Common). Live, queries with none of these dealt 2,158 cards of
///   the player's hero and no Common one (every ordinary merchant, every trainer);
///   those with IncludeCommonAndHero (events: Workshop, Armory...) 214 Common of 646;
/// - a shelf holds 10 cells of items: an item that does not fit the room left is not
///   dealt (IgnoreSpaceConstraint lifts that); skills take no room;
/// - never the same card twice on one shelf (AllowDuplicates lifts that). Cards the
///   player already owns are offered as usual; nothing in the data or the decompiled
///   code says the AllowPlayerDuplicates behaviour flips a default, so it is not read
///   as one;
/// - constraints (tag, hidden tag, type, hero, size, tier, enchantable) nest with
///   And/Or and each can be negated;
/// - a group with Prerequisites is dealt only when they hold, if the caller can judge them
///   (Input.GroupAllowed: the run simulator; shelf samplers without a player leave it out);
/// - TSpawnFilterUpgrade {UpgradeChance, CardType}: each slot of the group has that chance of
///   being an upgrade instead: one of the player's own cards of that type that the group would
///   deal and that has a tier above its own, offered at its tier (see Slot).
///
/// Unknown filter, constraint or behaviour types are counted in Unsupported rather
/// than guessed; dealing goes on without them.
/// </summary>
public sealed class SpawnQuery
{
    public sealed class Input
    {
        public required string Hero;
        public required int Day;
        public HashSet<Guid> Owned = new();
        public HashSet<Guid> Exclude = new();
        /// <summary>Midgame curriculum (env-server --withhold): cards this run must never be dealt (shelves, events,
        /// loot, level-ups, transforms). Applied after the memo lookup, so the shared cache stays unfiltered.
        /// Null deals as before.</summary>
        public Func<Guid, bool>? Withheld;
        /// <summary>Merchant shelves only (RunSimulator.Stock, ShopPool): a slot whose tier came from the
        /// day's table is dealt, with chance NativeTierChance(tier, day), from the items whose starting
        /// tier is that tier, and otherwise uniformly as before (see Slot). Events, level-ups, trainers,
        /// transforms and EncounterPools leave it false, so they deal exactly as before.</summary>
        public bool MerchantShelf;
        /// <summary>The player's cards with their tiers (skills, board, stash): what an upgrade slot
        /// can offer. Empty when there is no player (shelf samplers): upgrade slots then fall back.</summary>
        public IReadOnlyList<Held> OwnedCards = Array.Empty<Held>();
        /// <summary>Judges a group's Prerequisites (CardRules.Prerequisites on the run); null deals
        /// every group, as before.</summary>
        public Func<JToken?, bool>? GroupAllowed;
        /// <summary>Merchant shelves only: the player's copies below Diamond, card -> tier index (board
        /// and stash, the highest). A held card is a candidate only when the slot's tier is at or above
        /// its held tier; the merchant then shows it at the held tier (TierDuplicateCardHandling lowers
        /// a copy to the held tier, it never raises one). Live, merchants offered held cards by held tier
        /// Bronze 74, Silver 13, Gold+ 2 times where a pick at any tier expects 75.6, 31.3, 15.1 and
        /// this rule 77.0, 19.5, 3.8 (1,685 offers, log-likelihood +18 with no free parameter), and never
        /// below the held tier (98 of 98 at it). Not in the memo key: applied after the lookup.</summary>
        public IReadOnlyDictionary<Guid, int>? HeldTiers;
        /// <summary>The tier of the card dealing (an event step, an event): what a TSpawnBehaviorInheritTier
        /// query deals at, instead of the day's tier table. Null leaves InheritTier to the caller
        /// (Transforms, which takes the transformed card's tier).</summary>
        public string? InheritedTier;
        /// <summary>TSpawnBehaviorInheritSize: the size of the card a transform replaces (Catalyst, Fairy
        /// Statue, Echo Crystal: "another item of the same size"). Null deals any size.</summary>
        public string? InheritedSize;
    }

    public static readonly Dictionary<string, int> Unsupported = new();

    /// <summary>Item cells on a shelf (Small 1, Medium 2, Large 3).</summary>
    public const int ShelfCells = 10;

    private readonly RunData _data;
    private readonly Random _rng;

    public SpawnQuery(RunData data, Random rng)
    {
        _data = data;
        _rng = rng;
    }

    /// <summary>
    /// Optional cache of the card scans (EncounterPools, which samples the same queries thousands of
    /// times): per group, the candidates (without Exclude, which must be empty to use it) and those that
    /// have and allow a tier, in the card table's order. Pure functions of the group, the hero and the
    /// behaviour flags (IncludeCommonAndHero, like IgnoreHero and ExcludePlayerHero, is fixed by the
    /// group and its query), so every draw from the random numbers and every offer stays the same.
    /// Shelf duplicates and shelf room are filtered after the lookup; upgrade slots and group
    /// prerequisites read the Input, not the cache.
    /// </summary>
    public sealed class Memo
    {
        internal readonly ConditionalWeakTable<JObject, ConcurrentDictionary<(bool, bool, string, string?), List<RunData.CardMeta>>> Groups = new();
    }

    public Memo? Cache { get; init; }

    public List<Offer> Evaluate(JObject query, Input input)
    {
        var offers = new List<Offer>();
        // A range Limit deals a random count within it, both ends included (llm_play fix, 2026-11-21:
        // the Shrouded Figure's Gold / XP chests, "up to 30 Gold" = 1-3 Silver Bars of Gold; it fell back
        // to 3 before). Only those two queries in GameData 10-23 have one.
        var limit = query["Limit"] is JObject range && (string?)range["$type"] == "TRangeValue"
            ? _rng.Next((int)Math.Round((double?)range["MinValue"] ?? 1), (int)Math.Round((double?)range["MaxValue"] ?? 1) + 1)
            : Limit(query["Limit"], 3);
        var groups = (query["Groups"] as JArray)?.OfType<JObject>().ToList() ?? new();
        var queryBehaviors = Behaviors(query);
        CountUnknown(queryBehaviors);
        foreach (var group in groups) CountUnknown(Behaviors(group));
        // Grandmaster: "No Upgrades Available" with no Bronze-Gold skill, one upgrade with one,
        // two with two or more.
        if (input.GroupAllowed is { } allowed) groups = groups.Where(g => allowed(g["Prerequisites"])).ToList();
        if (groups.Count == 0) return offers;
        var randomGroups = (string?)query["SelectionMethod"] == "Random";

        if (randomGroups)
        {
            var attempts = 0;
            // A group's own Limit holds here as in a sequential query: Season 20's merchants give a partner
            // hero's few items one slot at most (Nautica: the Jules group, weight 2, Limit 1).
            var dealt = new Dictionary<JObject, int>(ReferenceEqualityComparer.Instance);
            while (offers.Count < limit && groups.Count > 0 && attempts++ < limit * 8)
            {
                var group = Weighted(groups, g => Math.Max(1, (int?)g["RandomWeight"] ?? 1));
                var offer = Slot(group, queryBehaviors.Concat(Behaviors(group)).ToList(), input, offers);
                if (offer is null) continue;
                offers.Add(offer);
                dealt[group] = dealt.GetValueOrDefault(group) + 1;
                if (group["Limit"] is JObject && dealt[group] >= Limit(group["Limit"], limit))
                    groups = groups.Where(g => !ReferenceEquals(g, group)).ToList();
            }
            return offers;
        }

        // Sequential groups are dealt in passes: each pass lets every group, in order, add up to
        // its own Limit (one when it names none), until the shelf is full or nothing more comes.
        // Live: Hef dealt burn, Fiery-eligible, burn from its two groups; level 2 dealt Bronze
        // item, Bronze Loot, then two from the Limit-3 group.
        var taken = new int[groups.Count];
        var progress = true;
        while (offers.Count < limit && progress)
        {
            progress = false;
            for (var i = 0; i < groups.Count && offers.Count < limit; i++)
            {
                var group = groups[i];
                var named = group["Limit"] is JObject;
                var room = named ? Limit(group["Limit"], limit) - taken[i] : 1;
                var behaviors = queryBehaviors.Concat(Behaviors(group)).ToList();
                for (var n = 0; n < room && offers.Count < limit; n++)
                {
                    var offer = Slot(group, behaviors, input, offers);
                    if (offer is null) break;
                    offers.Add(offer);
                    taken[i]++;
                    progress = true;
                }
            }
        }
        return offers;
    }

    private Offer? Slot(JObject group, List<JObject> behaviors, Input input, List<Offer> shelf)
    {
        var allowDuplicates = behaviors.Any(b => Is(b, "TSpawnBehaviorAllowDuplicates")
                                                 && ((bool?)b["AllowDuplicates"] ?? true));
        var ignoreTierTable = behaviors.Any(b => Is(b, "TSpawnBehaviorIgnoreTierTable"));
        var downShift = behaviors.Any(b => Is(b, "TSpawnBehaviorDownShiftTier"));
        var fixedTiers = behaviors.Where(b => Is(b, "TSpawnBehaviorTier"))
                                  .SelectMany(b => Strings(b["Tiers"])).ToList();
        // When a group pins the dealt tier with TSpawnBehaviorTier (e.g. 2026-12-02 Pip - Surprise Me:
        // ConstraintTier=["Bronze"] + TSpawnBehaviorTier=["Silver"|"Gold"|"Diamond"]), ConstraintTier
        // restricts the card's starting tier while the dealt tier comes from TSpawnBehaviorTier.
        var explicitTier = fixedTiers.Count > 0;
        // InheritTier: the card comes at the dealing card's tier, or the highest it has below, never at
        // the day's table (BPP's preview reads it so too). Live, 20 gumballs from Gumball Machine's Bronze
        // steps (the event is Silver) were all Bronze, on days 3, 4 and 7, where the table expects 9 above
        // Bronze and no Bronze at all on day 7.
        if (fixedTiers.Count == 0 && input.InheritedTier is { } inherited
            && behaviors.Any(b => Is(b, "TSpawnBehaviorInheritTier") && ((bool?)b["Inherits"] ?? true)))
        {
            fixedTiers.Add(inherited);
            downShift = true;
        }

        // A shelf holds ShelfCells of items: one that does not fit what is left is not dealt, unless
        // IgnoreSpaceConstraint. Live, every Limit-10 shelf (Curio, the hero merchants, Farai) came to
        // exactly 10 cells, 39 of 39, with 5 to 9 items.
        var ignoreSpace = behaviors.Any(b => Is(b, "TSpawnBehaviorIgnoreSpaceConstraint"));
        var room = ShelfCells - shelf.Where(o => o.Card.Type == "Item").Sum(o => o.Cells);
        bool Fits(RunData.CardMeta c) => ignoreSpace || c.Type != "Item" || c.Cells <= room;

        // With the memo (EncounterPools only): the group's candidates and, per tier, the fitting ones,
        // scanned once; filtering the shelf (duplicates, room) after the tier keeps the same cards in
        // the same order.
        ConcurrentDictionary<(bool, bool, string, string?), List<RunData.CardMeta>>? memo = null;
        (bool, bool, string, string?) key = default;
        if (Cache is not null && input.Exclude.Count == 0)
        {
            memo = Cache.Groups.GetValue(group, _ => new());
            key = (behaviors.Any(b => Is(b, "TSpawnBehaviorIgnoreHero")), behaviors.Any(b => Is(b, "TSpawnBehaviorExcludePlayerHero")), input.Hero, null);
        }
        var all = memo is null ? Candidates(group, behaviors, input) : memo.GetOrAdd(key, _ => Candidates(group, behaviors, input).ToList());
        var candidates = all
            .Where(c => input.Withheld is null || !input.Withheld(c.Id))
            .Where(c => allowDuplicates || shelf.All(o => o.Card.Id != c.Id))
            .Where(Fits)
            .ToList();
        if (input.InheritedSize is { } size && behaviors.Any(b => Is(b, "TSpawnBehaviorInheritSize") && ((bool?)b["Inherits"] ?? true)))
            candidates.RemoveAll(c => c.Size != size);

        if (UpgradeFilter(group) is { } upgrade && _rng.NextDouble() < upgrade.Chance)
        {
            var ids = candidates.Select(c => c.Id).ToHashSet();
            var own = input.OwnedCards
                .Where(h => h.Card.Type == upgrade.CardType && ids.Contains(h.Card.Id) && NextTier(h.Card, h.Tier) is not null
                            && TierAllowed(group, h.Card, h.Tier))
                .ToList();
            if (own.Count > 0)
            {
                var held = own[_rng.Next(own.Count)];
                return new Offer(held.Card, held.Tier, _data.BuyPrice(held.Card, held.Tier)) { Upgrades = true };
            }
            if (upgrade.Chance >= 1) return null;
        }
        if (candidates.Count == 0) return null;

        // ForceNative: only cards whose own starting tier is the tier dealt (Haddy - Gold Skill).
        var forceNative = behaviors.Any(b => Is(b, "TSpawnBehaviorForceNative") && ((bool?)b["ForceNative"] ?? true));
        // Enchantment: the card comes with one of those it takes (Raid the Vault's enchanted loot).
        var enchantments = behaviors.Where(b => Is(b, "TSpawnBehaviorEnchantment") && (bool?)b["IsNot"] != true)
                                    .SelectMany(b => Strings(b["Enchantments"])).Distinct().ToList();

        bool HeldAbove(RunData.CardMeta c, string at)
            => input.HeldTiers is { } held && held.TryGetValue(c.Id, out var h) && h > Array.IndexOf(RunData.TierOrder, at);

        if (ignoreTierTable && fixedTiers.Count == 0)
        {
            var pickable = input.HeldTiers is null ? candidates : candidates.Where(c => !HeldAbove(c, c.StartingTier)).ToList();
            if (pickable.Count == 0) return null;
            var card = pickable[_rng.Next(pickable.Count)];
            return Enchanted(group, new Offer(card, card.StartingTier, _data.BuyPrice(card, card.StartingTier)), enchantments);
        }

        var tier = fixedTiers.Count > 0 ? fixedTiers[_rng.Next(fixedTiers.Count)] : RollTier(input.Day);
        var start = Array.IndexOf(RunData.TierOrder, tier);
        for (var index = start; index >= 0; index--)
        {
            var at = RunData.TierOrder[index];
            var fitting = memo is null
                ? candidates.Where(c => c.HasTier(at) && TierAllowed(group, c, explicitTier ? c.StartingTier : at) && !HeldAbove(c, at)).ToList()
                : memo.GetOrAdd(key with { Item4 = explicitTier ? $"fixed:{at}" : at },
                        _ => ((List<RunData.CardMeta>)all).Where(c => c.HasTier(at) && TierAllowed(group, c, explicitTier ? c.StartingTier : at)).ToList())
                    .Where(c => allowDuplicates || shelf.All(o => o.Card.Id != c.Id)).Where(Fits).Where(c => !HeldAbove(c, at))
                    .Where(c => input.Withheld is null || !input.Withheld(c.Id)).ToList();
            if (forceNative) fitting.RemoveAll(c => c.StartingTier != at);
            if (fitting.Count > 0)
            {
                var pickFrom = fitting;
                // Native-tier preference at merchants (rolled tier only, never on a down-shift or a fixed tier).
                if (input.MerchantShelf && fixedTiers.Count == 0 && index == start)
                {
                    var native = fitting.Where(c => c.Type == "Item" && c.StartingTier == at).ToList();
                    var chance = NativeTierChance(at, input.Day);
                    if (native.Count > 0 && chance > 0 && _rng.NextDouble() < chance)
                        pickFrom = native;
                }
                var card = pickFrom[_rng.Next(pickFrom.Count)];
                return Enchanted(group, new Offer(card, at, _data.BuyPrice(card, at)), enchantments);
            }
            if (!downShift) break;
        }
        // An event that names its cards gives them whatever the day rolled: none of them exists at the rolled
        // tier or below, so they come at their own (Get shrunk: the Legendary Depleted Device; Surprise Me: an
        // expedition ticket; Sprout: Diamond items; Inspired by Jules: the Diamond skill). Rolled only, these
        // came on no day but those that roll their tier. Merchants (Farai's packages) stay with the roll.
        if (!input.MerchantShelf && fixedTiers.Count == 0 && NamesCards(group)
            && candidates.Where(c => Array.IndexOf(RunData.TierOrder, c.StartingTier) > start).ToList() is { Count: > 0 } above
            && above.Count == candidates.Count)
        {
            var card = above[_rng.Next(above.Count)];
            return Enchanted(group, new Offer(card, card.StartingTier, _data.BuyPrice(card, card.StartingTier)), enchantments);
        }
        return null;
    }

    /// <summary>Whether a group's filters are all id lists.</summary>
    private static bool NamesCards(JObject group)
        => (group["Filters"] as JArray)?.OfType<JObject>().ToList() is { Count: > 0 } filters && filters.All(f => Is(f, "TSpawnFilterIdList"));

    /// <summary>
    /// A group that asks for cards eligible for given enchantments deals them enchanted with one
    /// of those, at random among the ones the card takes. Live: Shiny! (the first level-up) dealt
    /// 72 of 72 small items enchanted; Hef's Fiery group, Cobweb's Heavy, Freiya's Icy, Chronos'
    /// Turbo and Knightshade's Toxic slots came with that enchantment, their other slots without.
    /// </summary>
    private Offer Enchanted(JObject group, Offer offer, List<string> behavior)
    {
        var wanted = new List<string>(behavior);
        void Collect(JToken? token)
        {
            if (token is not JObject constraint) return;
            if (Is(constraint, "ConstraintEnchantmentEligible") && (bool?)constraint["IsNot"] != true)
                wanted.AddRange(Strings(constraint["Enchantments"]));
            foreach (var child in Children(constraint)) Collect(child);
        }
        foreach (var filter in (group["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            Collect(filter["Constraints"]);
        var options = wanted.Distinct().Where(offer.Card.Enchantments.Contains).ToList();
        return options.Count == 0 ? offer : offer with { Enchantment = options[_rng.Next(options.Count)] };
    }

    private IEnumerable<RunData.CardMeta> Candidates(JObject group, List<JObject> behaviors, Input input)
    {
        var ignoreHero = behaviors.Any(b => Is(b, "TSpawnBehaviorIgnoreHero"));
        var excludeHero = behaviors.Any(b => Is(b, "TSpawnBehaviorExcludePlayerHero"));
        var includeCommon = behaviors.Any(b => Is(b, "TSpawnBehaviorIncludeCommonAndHero"));
        foreach (var filter in (group["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            switch ((string?)filter["$type"])
            {
                case "TSpawnFilterIdList":
                    // A named skill of other heroes only is not dealt: Partner Portal names all eight partner
                    // skills with no prerequisite, and each is for every hero but its own. Named items are
                    // dealt to any hero as before (packages, Cores).
                    foreach (var raw in Strings(filter["Ids"]))
                        if (Guid.TryParse(raw, out var id) && _data.Cards.TryGetValue(id, out var named)
                            && !input.Exclude.Contains(id)
                            && (named.Type != "Skill" || ignoreHero || named.Heroes.Contains(input.Hero) || named.Heroes.Contains("Common")))
                            yield return named;
                    break;
                case "TSpawnFilterQuery":
                    var constraints = filter["Constraints"] as JObject;
                    var namesHero = constraints is not null && MentionsHero(constraints);
                    foreach (var card in _data.Cards.Values)
                    {
                        if (card.Eligibility != "Always" || input.Exclude.Contains(card.Id)) continue;
                        // The default is the player's hero only: live, Jay Jay, Kina, Aila and the other
                        // ordinary merchants (1,516 items) and every trainer (568 skills) offered no
                        // Common card. IncludeCommonAndHero adds Common ones (events: Workshop, Armory).
                        // ExcludePlayerHero turns the hero filter around: every other hero's items and
                        // Common ones, never the player's own (live Stickybeans: 31 other-hero, 9 Common, 0 own).
                        if (!ignoreHero && !excludeHero && !namesHero && !card.Heroes.Contains(input.Hero)
                            && !(includeCommon && card.Heroes.Contains("Common")))
                            continue;
                        if (excludeHero && card.Heroes.Contains(input.Hero)) continue;
                        if (constraints is null || Matches(constraints, card, null)) yield return card;
                    }
                    break;
                case "TSpawnFilterUpgrade":
                    break;  // not a candidate filter: the chance of an upgrade slot (UpgradeFilter)
                default:
                    Count((string?)filter["$type"] ?? "?");
                    break;
            }
        }
    }

    /// <summary>
    /// TSpawnFilterUpgrade {UpgradeChance, CardType}: the chance that a slot offers an upgrade of one
    /// of the player's own cards (at its tier; taking it lifts the card a tier) instead of a new
    /// card; with no own card to offer, the slot deals as usual, or nothing at chance 1.
    /// Live: Grandmaster (1.0) offered only the player's own Bronze-Gold skills, 12 of 12, at their
    /// tiers (Bronze ones on days with no Bronze odds), and the pick left one copy a tier up.
    /// At the 0.25 trainers (Bjorn, Nufu, Zara...) 12 of 147 offers (8.2%) were the player's own skill
    /// at its tier (these upgrade slots deal 8.9% on the same visits; chance draws alone 2.6 offers),
    /// and none came above the day's tiers, where "the dealt card comes a tier up" expected 10.9.
    /// </summary>
    /// <summary>
    /// Chance that a merchant slot whose tier was rolled from the day's table is dealt from the items
    /// whose starting tier equals that tier, instead of uniformly from every item that has the tier.
    /// Fitted on real Vanessa first shelves against this simulator's own per-merchant candidate pools
    /// (autoresearch_reviews/bazaar_gold_rarity_20261120): Gold slots 83,290 offers, q = 0.351
    /// [0.347, 0.355], log-lik +20,955 over uniform (one parameter), the same in patches 0930 / 1013 /
    /// 1023 (0.348 / 0.351 / 0.360); rising with day: 6 0.115, 7 0.203, 8 0.312, 9 0.353, 10 0.390,
    /// 11+ 0.381. Silver slots 127,748 offers, q = 0.071 [0.065, 0.076], +334; days 10+ 0.02-0.04.
    /// Each slot is independent (shelves with 2 or 3 Gold slots are binomial), no slot-position or
    /// recording-method effect, and "already shown this run" has no weight once this is in (b = -0.02).
    /// Uniform dealing gave Gold-starting items 17% of Gold slots where live gave 40-49%.
    /// </summary>
    private static double NativeTierChance(string tier, int day) => tier switch
    {
        "Gold" => day <= 6 ? 0.12 : day == 7 ? 0.20 : day == 8 ? 0.31 : day == 9 ? 0.35 : 0.39,
        "Silver" => day <= 9 ? 0.07 : 0.04,
        _ => 0,
    };

    private static (double Chance, string CardType)? UpgradeFilter(JObject group)
    {
        var filter = ((group["Filters"] as JArray) ?? new JArray()).OfType<JObject>()
            .Where(f => (string?)f["$type"] == "TSpawnFilterUpgrade")
            .MaxBy(f => (double?)f["UpgradeChance"] ?? 0);
        var chance = (double?)filter?["UpgradeChance"] ?? 0;
        return chance > 0 ? (chance, (string?)filter!["CardType"] ?? "Skill") : null;
    }

    private static string? NextTier(RunData.CardMeta card, string tier)
    {
        var next = Array.IndexOf(RunData.TierOrder, tier) + 1;
        return next > 0 && next < RunData.TierOrder.Length && card.HasTier(RunData.TierOrder[next])
            ? RunData.TierOrder[next] : null;
    }

    // Tier constraints are judged on the tier the card would be offered at.
    private bool TierAllowed(JObject group, RunData.CardMeta card, string tier)
    {
        foreach (var filter in (group["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            if (filter["Constraints"] is JObject constraints && !Matches(constraints, card, tier))
                return false;
        return true;
    }

    private bool Matches(JObject constraint, RunData.CardMeta card, string? tier)
    {
        var negate = (bool?)constraint["IsNot"] ?? false;
        bool result;
        switch ((string?)constraint["$type"])
        {
            case "ConstraintAnd":
                result = Children(constraint).All(c => Matches(c, card, tier));
                break;
            case "ConstraintOr":
                result = Children(constraint).Any(c => Matches(c, card, tier));
                break;
            case "ConstraintTag":
                result = Strings(constraint["Tags"]).Any(card.Tags.Contains);
                break;
            case "ConstraintHiddenTag":
                result = Strings(constraint["HiddenTags"]).Any(card.HiddenTags.Contains);
                break;
            case "ConstraintCardType":
                result = Strings(constraint["Types"]).Contains(card.Type);
                break;
            case "ConstraintHero":
                result = Strings(constraint["Heroes"]).Any(card.Heroes.Contains);
                break;
            case "ConstraintIsOnlyHero":
                var allowed = Strings(constraint["Heroes"]);
                result = card.Heroes.Length > 0 && card.Heroes.All(allowed.Contains);
                break;
            case "ConstraintSize":
                result = Strings(constraint["Sizes"]).Contains(card.Size);
                break;
            case "ConstraintTier":
                // Before a tier is rolled, keep the card if any of its tiers could pass.
                var tiers = Strings(constraint["Tiers"]);
                result = tier is null ? card.Tiers.Any(t => tiers.Contains(t) != negate) : tiers.Contains(tier);
                if (tier is null) return result;
                break;
            case "ConstraintEnchantmentEligible":
                var enchantments = Strings(constraint["Enchantments"]);
                result = enchantments.Length == 0 ? card.EnchantmentEligible : card.Enchantments.Any(enchantments.Contains);
                break;
            case "ConstraintId":
                result = Strings(constraint["Ids"]).Contains(card.Id.ToString());
                break;
            default:
                Count((string?)constraint["$type"] ?? "?");
                result = true;
                break;
        }
        return result != negate;
    }

    private static bool MentionsHero(JObject constraint)
        => (string?)constraint["$type"] is "ConstraintHero" or "ConstraintIsOnlyHero"
           || Children(constraint).Any(MentionsHero);

    private string RollTier(int day)
    {
        var odds = _data.TierOdds(day);
        var roll = _rng.NextDouble() * odds.Sum(o => o.Chance);
        foreach (var (tier, chance) in odds)
        {
            roll -= chance;
            if (roll <= 0) return tier;
        }
        return odds[^1].Tier;
    }

    private T Weighted<T>(IList<T> items, Func<T, int> weight)
    {
        var total = items.Sum(weight);
        var roll = _rng.Next(total);
        foreach (var item in items)
        {
            roll -= weight(item);
            if (roll < 0) return item;
        }
        return items[^1];
    }

    private static int Limit(JToken? token, int fallback)
        => token is JObject value && (string?)value["$type"] == "TFixedValue"
            ? (int)Math.Round((double)value["Value"]!)
            : fallback;

    private static List<JObject> Behaviors(JObject owner)
        => (owner["Behaviors"] as JArray)?.OfType<JObject>().ToList() ?? new();

    /// <summary>The behaviours read here, plus those a caller reads (InheritTier: here when the caller
    /// names the dealing card's tier, else Transforms;
    /// AvoidAdjacentSocketEffect: RunSimulator's socket steps) and AllowPlayerDuplicates, left
    /// unread on purpose (see the summary). Any other behaviour is counted in Unsupported once
    /// per Evaluate: one that changes what is dealt went unnoticed before (IncludeCommonAndHero).</summary>
    private static readonly HashSet<string> KnownBehaviors = new()
    {
        "TSpawnBehaviorAllowDuplicates", "TSpawnBehaviorIgnoreTierTable", "TSpawnBehaviorDownShiftTier",
        "TSpawnBehaviorTier", "TSpawnBehaviorIgnoreHero", "TSpawnBehaviorExcludePlayerHero",
        "TSpawnBehaviorIncludeCommonAndHero", "TSpawnBehaviorAllowPlayerDuplicates",
        "TSpawnBehaviorIgnoreSpaceConstraint",
        "TSpawnBehaviorInheritTier", "TSpawnBehaviorAvoidAdjacentSocketEffect",
        "TSpawnBehaviorForceNative", "TSpawnBehaviorEnchantment", "TSpawnBehaviorInheritSize",
        "TSpawnBehaviorInheritEnchantment",
    };

    private static void CountUnknown(List<JObject> behaviors)
    {
        foreach (var behavior in behaviors)
            if ((string?)behavior["$type"] is not { } type || !KnownBehaviors.Contains(type))
                Count((string?)behavior["$type"] ?? "?");
    }

    private static IEnumerable<JObject> Children(JObject constraint)
        => (constraint["Constraints"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>();

    private static bool Is(JObject token, string type) => (string?)token["$type"] == type;

    private static string[] Strings(JToken? token)
        => token is JArray array ? array.Select(t => (string)t!).ToArray() : Array.Empty<string>();

    private static void Count(string type)
    {
        lock (Unsupported) Unsupported[type] = Unsupported.GetValueOrDefault(type) + 1;
    }
}
