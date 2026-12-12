using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarGameShared.Domain.Targeting;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// The encounter whose page is open (Season 20): what hears it open and close (TTriggerOnEncounterEntered
/// / Exited: Thieves Guild Discount, the Partner Portal's own Custom_13), what the page itself does when a
/// card is sold on it (Salvage Yard), what its counters hold, the standing price auras on what it offers
/// (a partner's 25% off, Thieves Guild Discount's free item), and the encounters no hour deals
/// (the game mode's exclusion set).
/// </summary>
public sealed partial class RunSimulator
{
    /// <summary>The run's own copy of the exclusion set: encounters in it are not dealt to an hour
    /// (Eligible). GameData starts it with Thieves Guild, Burning Library and the eight Forja pedestals;
    /// a partner skill takes its Forja out and puts the Partner Portal in, so the portal never comes
    /// twice; a Tiny World ticket puts Grand Opening in; Burn it Down swaps Library for Burning Library;
    /// a Medallion sold takes Thieves Guild out and visiting it puts it back. The ids are all hour
    /// encounters; nothing in the data or the DLL says it also stops a step from dealing one by id.</summary>
    private readonly HashSet<Guid> _excluded = new();

    /// <summary>A run taken over mid-way holds skills whose exclusion changes happened before it.</summary>
    private void ApplyExclusionsOf(IEnumerable<Held> cards)
    {
        foreach (var held in cards)
            if (_data.CardRows.TryGetValue(held.Card.Id, out var row))
                foreach (var action in row.SelectTokens("Abilities.*.Action").OfType<JObject>())
                    Exclusion(action);
    }

    /// <summary>An exclusion-set action; false for any other.</summary>
    private bool Exclusion(JObject action)
    {
        var type = (string?)action["$type"];
        if (type is not ("TActionGameAddToExclusionSet" or "TActionGameRemoveFromExclusionSet")) return false;
        foreach (var raw in (action["Ids"] as JArray) ?? new JArray())
            if (Guid.TryParse((string?)raw, out var id))
                if (type == "TActionGameAddToExclusionSet") _excluded.Add(id);
                else _excluded.Remove(id);
        return true;
    }

    private ICard? _openEncounter;
    private JObject? _openRow;

    /// <summary>The open encounter (or the step being run) as a holder of counters: GameData's Custom_0 on
    /// it is a roll or a flag its own abilities set and read (TTargetCardSelf).</summary>
    private Held? _pageSelf;

    private static Held SelfOf(JObject row)
    {
        var self = new Held
        {
            Card = new RunData.CardMeta(Guid.Parse((string)row["Id"]!), (string?)row["InternalName"] ?? "?", "Encounter", "Medium",
                (string?)row["StartingTier"] ?? "Bronze", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "",
                Array.Empty<string>(), Array.Empty<string>(), new JObject()),
            Tier = (string?)row["StartingTier"] ?? "Bronze",
        };
        foreach (var (name, value) in row["Attributes"] as JObject ?? new JObject())
            if (Enum.TryParse<ECardAttributeType>(name, out var type)) self.Add(type, (int)value!);
        return self;
    }

    /// <summary>Runs visit as the page of an encounter: entered before, exited after.</summary>
    private void OnPage(Guid id, CombatEngine.EncounterInfo info, Action visit)
    {
        var (outerCard, outerRow, outerSelf) = (_openEncounter, _openRow, _pageSelf);
        var row = _data.EncounterRows.GetValueOrDefault(id);
        _openRow = row;
        _openEncounter = new EncounterCard(id, (string?)row?["InternalName"] ?? "?",
            Enum.TryParse<ECardType>((string?)row?["Type"], out var type) ? type : ECardType.EventEncounter,
            Enum.TryParse<ETier>((string?)row?["StartingTier"], out var tier) ? tier : ETier.Bronze,
            info.Tags.Select(t => Enum.TryParse<ECardTag>(t, out var tag) ? tag : (ECardTag?)null).OfType<ECardTag>().ToHashSet(),
            ((row?["Heroes"] as JArray) ?? new JArray()).Select(h => Enum.TryParse<EHero>((string?)h, out var hero) ? hero : (EHero?)null).OfType<EHero>().ToHashSet());
        _pageSelf = row is null ? null : SelfOf(row);
        try
        {
            Dispatch(RunTrigger.EncounterEntered, encounter: info);
            foreach (var ability in AbilitiesOn(row, "TTriggerOnEncounterEntered"))
                if (ability["Action"] is JObject action && CardRules.Prerequisites(ability["Prerequisites"], View())) RunAction(action);
            visit();
            Dispatch(RunTrigger.EncounterExited, encounter: info);
        }
        finally
        {
            (_openEncounter, _openRow, _pageSelf) = (outerCard, outerRow, outerSelf);
        }
    }

    private static IEnumerable<JObject> AbilitiesOn(JObject? row, string trigger)
        => (row?["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>()
               .Where(a => (string?)J.At(a, "Trigger", "$type") == trigger) ?? Enumerable.Empty<JObject>();

    /// <summary>Whether the open page does something when a card is sold on it (Salvage Yard: Loot for the
    /// card's tags), so selling is one of its choices.</summary>
    private bool SellsHere => _openRow is not null && AbilitiesOn(_openRow, "TTriggerOnCardSold").Any();

    /// <summary>The open page's own "when a card is sold" abilities, each gated as it comes up (the first
    /// whose tags fit sets the page's Custom_0, which shuts the rest until the next sale).</summary>
    private void SoldAtEncounter(Held held)
    {
        if (_dry || _counterfactual || _openRow is null) return;
        foreach (var ability in AbilitiesOn(_openRow, "TTriggerOnCardSold").ToList())
            if (CardRules.Matches(J.At(ability, "Trigger", "Subject", "Conditions"), held)
                && CardRules.Prerequisites(ability["Prerequisites"], View()) && ability["Action"] is JObject action)
                RunAction(action);
    }

    /// <summary>An encounter's "cards are dealt" ability that makes offers Tiny (Farai, Pearl's Dig Site): its
    /// Custom_0 roll reaching the threshold makes TargetCount of the Medium and Large items offered Tiny.
    /// The other dealt-card abilities are the merchants' sale (RunData.Sale) and Farai's and I Got This'
    /// enchanted package, which is not modelled.</summary>
    private List<Offer> TinyDealt(JObject row, List<Offer> offers)
    {
        if (_dry || offers.Count == 0) return offers;
        var dealt = AbilitiesOn(row, "TTriggerOnEncounterCardsDealt").ToList();
        var roll = dealt.Select(a => J.At(a, "Action", "Value") as JObject).FirstOrDefault(v => (string?)v?["$type"] == "TRangeValue");
        foreach (var ability in dealt.Where(a => (string?)J.At(a, "Action", "AttributeType") == "Tiny"
                                                 && (string?)J.At(a, "Action", "Target", "TargetSection") == "SelectionSet"))
        {
            var threshold = (double?)ability.SelectToken("Prerequisites[0].Subject.Conditions.ComparisonValue.Value");
            if (roll is null || threshold is null || CardRules.Value(roll, _rng) < threshold) continue;
            var count = Math.Max(1, (int?)J.At(ability, "Action", "TargetCount", "Value") ?? 1);
            foreach (var i in Enumerable.Range(0, offers.Count)
                         .Where(i => CardRules.Matches(J.At(ability, "Action", "Target", "Conditions"), new Held { Card = offers[i].Card, Tier = offers[i].Tier }))
                         .OrderBy(_ => _rng.Next()).Take(count).ToList())
                offers[i] = offers[i] with { Tiny = true };
        }
        return offers;
    }

    /// <summary>Cards with an aura on the BuyPrice of what is on offer (partner skills, Thieves Guild Discount).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> PricesOffers = new();

    private bool HasOfferPrice(RunData.CardMeta card) => PricesOffers.GetOrAdd(card.Id, _ =>
        Template(card) is { } template && template.Auras.Values.Any(a => a.Action is TAuraActionCardModifyAttribute
        {
            AttributeType: ECardAttributeType.BuyPrice, Target: TTargetCardSection { TargetSection: ETargetCardSectionTargetSection.SelectionSet },
        }));

    /// <summary>The offers at the prices the player pays: the player's auras on the selection set folded
    /// onto each (the engine's own fold, as RerollPrice does for refreshes). Offers keep their listed price
    /// underneath: Thieves Guild Discount's free item lasts until one is bought. The factor is applied the
    /// way the engine applies any Multiply, the product cut to a whole number (2 gold at 25% off is 1);
    /// the server's own rounding there is not in the DLL.</summary>
    private List<Offer> Priced(List<Offer> offers)
    {
        if (_dry || offers.Count == 0 || !_board.Concat(_stash).Concat(_skills).Any(h => HasOfferPrice(h.Card))) return offers;
        var (side, _) = RunSide();
        var shelf = offers.Select(offer =>
        {
            if (Template(offer.Card) is not { } template) return null;
            var card = new CardInstance(template, RunData.ToTier(offer.Tier), null, (EContainerSocketId)0) { Section = EInventorySection.Hand };
            card.Override(ECardAttributeType.BuyPrice, offer.Price);
            return card;
        }).ToList();
        var context = new RunContext
        {
            Day = (uint)Math.Max(1, _day), Hour = (uint)Math.Max(0, _hour), Player = side,
            Opponent = new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = 1, Health = 1 },
            State = new SelectionState(shelf.OfType<ICard>().ToList(), _openEncounter),
        };
        new CombatEngine(context, _rules with { RunPhase = true }, seed: 0).FoldAurasForInspection();
        return offers.Select((offer, i) => shelf[i] is { } card
            ? offer with { Price = Math.Max(0, card.GetAttributeValue(ECardAttributeType.BuyPrice) ?? offer.Price) } : offer).ToList();
    }

    /// <summary>Encounters a sold Globe opened, visited when the choice or page it was sold on is done.</summary>
    private readonly Queue<Option> _visits = new();

    /// <summary>The encounter a card's deal names by type and tier (Globe: an EventEncounter of its tier): one
    /// of the hero's Always events and merchants of that tier, outside the exclusion set, drawn evenly.
    /// Which of them the server draws from, and how often, is not in the data.</summary>
    private Option? GlobeEncounter(JObject query)
    {
        foreach (var filter in query.SelectTokens("Groups[*].Filters[*].Constraints").OfType<JObject>())
        {
            var parts = filter["Constraints"] is JArray inner ? inner.OfType<JObject>().ToList() : new List<JObject> { filter };
            var tiers = parts.Where(p => (string?)p["$type"] == "ConstraintTier").SelectMany(p => ((p["Tiers"] as JArray) ?? new JArray()).Select(t => (string?)t)).ToHashSet();
            if (!parts.Any(p => (string?)p["$type"] == "ConstraintCardType" && ((p["Types"] as JArray) ?? new JArray()).Any(t => (string?)t == "EventEncounter"))) continue;
            bool Mine(Guid id, string[] heroes, string tier)
                => tiers.Contains(tier) && (heroes.Contains(_config.Hero) || heroes.Contains("Common")) && !_excluded.Contains(id);
            var pool = _data.Merchants.Where(m => Mine(m.Id, m.Heroes, m.StartingTier)).Select(m => new Option(m.Id, "merchant", m, null))
                .Concat(_data.Events.Where(e => Mine(e.Id, e.Heroes, e.StartingTier)).Select(e => new Option(e.Id, "event", null, e))).ToList();
            var rng = _counterfactual && _cfRng is not null ? _cfRng : _rng;
            if (pool.Count > 0) return pool[rng.Next(pool.Count)];
        }
        return null;
    }

    /// <summary>What a fight's reward screen deals instead of loot (an expedition monster's Exit step when the
    /// fight is lost, its next step when won).</summary>
    private bool FightReward(Guid encounter, bool won)
    {
        if (!_data.EncounterRows.TryGetValue(encounter, out var row)) return false;
        if (J.At(row, won ? "RewardVictory" : "RewardDefeat", "SpawnContext") is not JObject spawn) return false;
        RunEvent(new JObject { ["SelectionContext"] = new JObject { ["SpawnContext"] = spawn,
            ["Rules"] = new JObject { ["SelectionIsFree"] = true } } }, 0);
        return true;
    }

    /// <summary>A step that turns held cards into others (Charge the Depleted Device, Roast It, Pay Wink's
    /// Toll): each card the target names becomes the query's first card, in its place; any more of them
    /// come beside it. It used to add the query's cards and leave the targets.</summary>
    private void TransformHeld(JObject action, JObject spawn)
    {
        var keepsEnchantment = J.At(spawn, "Behaviors") is JArray behaviors && behaviors.OfType<JObject>()
            .Any(b => (string?)b["$type"] == "TSpawnBehaviorInheritEnchantment" && ((bool?)b["Inherits"] ?? false));
        foreach (var held in Targets(action, preview: false).ToList())
        {
            var input = Input();
            input.InheritedTier = held.Tier;
            input.InheritedSize = held.Size;
            // A step's limit is for the whole deal (Pay Wink's Toll names 20 for up to 20 cards); one card
            // becomes one, unless the step names one target's several results (Boar Roast and Cinders).
            var offers = _spawn.Evaluate(spawn, input);
            if (offers.Count == 0) continue;
            var several = ((spawn["Groups"] as JArray)?.Count ?? 1) > 1 && ((string?)spawn["SelectionMethod"]) != "Random";
            CountTransformed(held.Card);
            Note("gained", $"transform {held.Card.Name}->{offers[0].Card.Name}@{offers[0].Tier}");
            var enchantment = keepsEnchantment && held.Enchantment is { } own && offers[0].Card.Enchantments.Contains(own) ? own : offers[0].Enchantment;
            held.Card = offers[0].Card;
            held.Tier = offers[0].Tier;
            held.Enchantment = enchantment;
            held.Forget();
            if (several)
                foreach (var extra in offers.Skip(1))
                    if (Acquire(extra.Card, extra.Tier, spawned: true, enchantment: extra.Enchantment)) Note("gained", $"{extra.Card.Name}@{extra.Tier}");
        }
    }
}
