using BazaarGameShared.Domain.Core.Types;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// What the run layer needs from GameData beyond what combat already loads: the
/// game mode (days, prices, tier odds by day, prestige), every card's spawn
/// metadata, merchants, events, pedestals, combat encounters and level-ups.
/// Read as raw JSON on purpose: the spawning schema is plain data, and reading it
/// raw means a newer database than the shared DLL never fails a whole encounter.
/// </summary>
public sealed class RunData
{
    public static readonly string[] TierOrder = { "Bronze", "Silver", "Gold", "Diamond", "Legendary" };

    public JObject GameMode = null!;
    public readonly Dictionary<Guid, CardMeta> Cards = new();
    public readonly List<Merchant> Merchants = new();
    /// <summary>Every merchant by id, GuidOnly ones included (Pol: reached only through another
    /// card, never dealt at random); the random pool is Merchants.</summary>
    public readonly Dictionary<Guid, Merchant> MerchantsById = new();
    public readonly List<EncounterMeta> Events = new();
    public readonly List<EncounterMeta> Pedestals = new();
    /// <summary>
    /// The third option of an encounter hour. Live (123 hours), nearly every hour is one merchant,
    /// one ordinary event or pedestal, and one GuidOnly encounter the server deals from its own
    /// day table (Rest, Snack Time, Look for Spare Change (Day 1-3), Armory (Silver)...). This is
    /// the GuidOnly events and pedestals that can stand in that slot: level-up, tutorial and
    /// merchant cards left out; a "Day a-b" in the name bounds the days it can appear.
    /// </summary>
    public readonly List<EncounterMeta> Specials = new();
    public readonly Dictionary<Guid, (int From, int To)> SpecialDays = new();
    /// <summary>Every encounter-family card by id (steps, GuidOnly follow-ups, level-up offers).</summary>
    public readonly Dictionary<Guid, JObject> EncounterRows = new();
    /// <summary>The "(Level Up)" encounters the server deals on level-up.</summary>
    public readonly List<EncounterMeta> LevelUps = new();
    public readonly List<CombatEncounter> Combats = new();
    /// <summary>Every monster encounter by id, GuidOnly ones included (an expedition's own monsters,
    /// dealt by RunConfig.ReplacementSets); the random monster pool is Combats.</summary>
    public readonly Dictionary<Guid, CombatEncounter> CombatsById = new();
    /// <summary>Expedition tickets: the item, the expedition it opens and the day its tooltip names
    /// ("On Day 6, allows you to embark on the Crash Site Expedition"). The expedition (GuidOnly, BuyPrice
    /// 9999999) is free only with the ticket, whose aura multiplies its BuyPrice by 0, and the ticket
    /// destroys itself when the expedition is chosen. Crash Site (day 6) and Temple (day 9).</summary>
    public readonly List<(Guid Ticket, Guid Expedition, int Day)> Tickets = new();
    public readonly Dictionary<int, int> HealthIncreaseByLevel = new();
    /// <summary>level_ups.Rewards: the spawn query that deals the level-up choices, by the level left.</summary>
    public readonly Dictionary<int, JObject> LevelUpRewards = new();
    /// <summary>Board-socket effects (Jules' Cooler and Stove, The Dragons' A-G Notes), kept apart
    /// from Cards so no shelf query can deal them; with each Note's index (A = 0 ... G = 6).</summary>
    public readonly Dictionary<Guid, CardMeta> SocketEffects = new();
    public readonly Dictionary<Guid, int> MusicNotes = new();
    public readonly Dictionary<Guid, JObject> SocketEffectRows = new();
    /// <summary>Items that exist to be sold (The Dragons' A Note ... G Note, hidden tag SpawnMusicNote:
    /// selling one adds its Note and an enchanted small weapon), with their raw rows for the
    /// OnCardSold abilities. Real players sell them at once: 3 of the ghost pool's 1,300 Hero8 boards
    /// hold one when a fight starts.</summary>
    public readonly Dictionary<Guid, JObject> SoldOnPurchase = new();
    /// <summary>TCardPlayerEffect rows by id ("[PlayerAttributes] Add random Stove or Cooler"...).</summary>
    public readonly Dictionary<Guid, JObject> PlayerEffects = new();
    /// <summary>Items' and skills' raw rows (quests, ability prerequisites), for what Cards does not keep.</summary>
    public readonly Dictionary<Guid, JObject> CardRows = new();

    public int ExperiencePerLevel => (int)GameMode["ExperiencePerLevel"]!;
    public int ExperiencePerHourValue => (int?)GameMode["ExperiencePerHour"] ?? 1;
    public int HoursInADay => (int)GameMode["HoursInADay"]!;
    public int VictoriesToWin => (int)GameMode["VictoriesToWin"]!;
    public int PrestigeInitial => (int)GameMode["Prestige"]!["PrestigeInitial"]!;
    public int FatesAtOrBelow => (int?)J.At(GameMode, "Fates", "SpawnAtOrBelowPrestigeValue") ?? 0;
    public int AfterFates => (int?)J.At(GameMode, "Fates", "AfterFatesPrestigeValue") ?? 1;
    /// <summary>Encounters no hour deals until something takes them out (game mode ExclusionSet: Thieves
    /// Guild, Burning Library, the eight Forja pedestals of the partners). A run keeps its own copy, which
    /// TActionGameAddToExclusionSet / RemoveFromExclusionSet change (RunSimulator.Excluded).</summary>
    public HashSet<Guid> ExclusionSet => ((GameMode["ExclusionSet"] as JArray) ?? new JArray()).Select(t => Guid.Parse((string)t!)).ToHashSet();
    /// <summary>The encounter offered when Fates triggers (Futura: Legacy, Crossroads or Bounty).</summary>
    public Guid? FatesEncounter => Guid.TryParse((string?)J.At(GameMode, "Fates", "TemplateId"), out var id) ? id : null;

    public sealed record CardMeta(Guid Id, string Name, string Type, string Size, string StartingTier,
                                  string[] Heroes, string[] Tags, string[] HiddenTags,
                                  string Eligibility, string[] Tiers, string[] Enchantments,
                                  JObject TierData)
    {
        /// <summary>The printed size's cells; a held card's own are Held.Cells (Tiny).</summary>
        public int Cells => CellsOf(Size);
        public static int CellsOf(string size) => size switch { "Small" => 1, "Medium" => 2, "Large" => 3, _ => 2 };
        public bool HasTier(string tier) => Tiers.Contains(tier);
        public bool EnchantmentEligible => Enchantments.Length > 0;

        /// <summary>The tiers at which, and the enchantments with which, the card has an ability that can crit (CanCrit).</summary>
        public IReadOnlySet<string> CritTiers { get; init; } = new HashSet<string>();
        public IReadOnlySet<string> CritEnchantments { get; init; } = new HashSet<string>();

        /// <summary>
        /// The shipped TCardConditionalCanCrit.CanCrit: the CanCrit hidden tag, or an Item with an active ability fired on use
        /// (TTriggerOnCardFired) whose action is Damage, Shield, Heal, ReviveHeal, Burn, Poison or Regen. The rule here used to be
        /// "has Damage or Crit Chance", which took no Shield, Heal, Burn, Poison or Regen item ("upgrade an item that can crit").
        /// </summary>
        public bool CanCrit(string tier, string? enchantment)
            => HiddenTags.Contains("CanCrit")
               || Type == "Item" && (CritTiers.Contains(tier) || enchantment is not null && CritEnchantments.Contains(enchantment));
    }

    private static readonly HashSet<string> CritActions = new()
    {
        "TActionPlayerDamage", "TActionPlayerShieldApply", "TActionPlayerHeal", "TActionPlayerReviveHeal",
        "TActionPlayerBurnApply", "TActionPlayerPoisonApply", "TActionPlayerRegenApply",
    };

    private static bool CritAbility(JToken? ability)
        => (string?)ability?["Trigger"]?["$type"] == "TTriggerOnCardFired" && CritActions.Contains((string?)ability?["Action"]?["$type"] ?? "");

    public sealed record Merchant(Guid Id, string Name, string[] Heroes, string StartingTier,
                                  JObject SpawnContext, int RerollsAllowed, int RerollCost,
                                  int RerollIncrease, bool SingleSpawn, int Experience)
    {
        /// <summary>The shelf sale every ordinary merchant runs when its cards are dealt: roll
        /// Custom_0 in a range, and at or above a threshold multiply BuyPrice of some random
        /// offers (live: Jay Jay 4 -> 3, Pol 12 -> 9; data: 20% chance, x0.75, one card).</summary>
        public double SaleChance { get; init; }
        public double SaleMultiplier { get; init; } = 1;
        public int SaleCount { get; init; }
        /// <summary>Price changes every offer gets (Valpak, "always sells discounted items": -1 and x0.75),
        /// summed without their conditions, for shop-pool's report; StandingPrice applies PriceRules.</summary>
        public int FlatDiscount { get; init; }
        public double AlwaysMultiplier { get; init; } = 1;
        /// <summary>The same changes as rules, in ability order, each only on offers its target's
        /// BuyPrice condition accepts: Valpak takes 1 off offers priced 3 or less and x0.75 off the
        /// dearer ones (live, 51 offers: 2 -> 1, 4 -> 3, 8 -> 6, 12 -> 9, 24 -> 18; both together
        /// gave 4 -> 2 and 8 -> 5).</summary>
        public IReadOnlyList<PriceRule> PriceRules { get; init; } = Array.Empty<PriceRule>();
        /// <summary>What the merchant pays over an item's value while its page is open: its auras adding to
        /// SellPrice on AbsolutePlayerHandAndStash, board and stash alike (live, 1265 cards on these pages:
        /// Barkun's Small items +1, Midsworth's Medium +2, Quixel's Large +3, every match and nothing else;
        /// 4 sales there paid that. Laurel, Toys +1, the same aura on a tag, has no live sample).</summary>
        public IReadOnlyList<SellPremium> SellPremiums { get; init; } = Array.Empty<SellPremium>();
        /// <summary>Rules.SelectionIsFree / !CanSelectMultiple (Farai: one free package).</summary>
        public bool Free { get; init; }
        public bool PickOne { get; init; }

        /// <summary>An offer's price after the merchant's standing price changes (not the sale).</summary>
        public int StandingPrice(int price)
        {
            if (Free) return 0;
            double p = price;
            foreach (var rule in PriceRules)
            {
                if (!rule.Accepts(p)) continue;
                p = rule.Operation == "Subtract" ? Math.Max(0, p - rule.Value)
                    : rule.Operation == "Multiply" ? p * rule.Value : p;
            }
            return (int)Math.Round(p, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>A merchant aura's addition to the sell value of the items it accepts: those of some sizes
    /// (TCardConditionalSize) or carrying some tags (TCardConditionalTag), or all of them.</summary>
    public sealed record SellPremium(int Amount, string[]? Sizes, bool NotSizes, string[]? Tags, bool AllTags)
    {
        public bool Accepts(CardMeta card, string size, IEnumerable<string> runTags)
        {
            if (Sizes is not null && Sizes.Contains(size) == NotSizes) return false;
            if (Tags is null) return true;
            var tags = card.Tags.Concat(runTags).ToHashSet();
            return AllTags ? Tags.All(tags.Contains) : Tags.Any(tags.Contains);
        }
    }

    /// <summary>A merchant's SellPremiums out of its auras (19.2 and 10-23: Barkun, Midsworth, Quixel and its
    /// tutorial copy, Laurel). An aura on any other condition is left out (there is none).</summary>
    private static List<SellPremium> SellPremiumsOf(JObject row)
    {
        var premiums = new List<SellPremium>();
        foreach (var aura in (row["Auras"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var action = aura["Action"] as JObject;
            if ((string?)action?["$type"] != "TAuraActionCardModifyAttribute" || (string?)action!["AttributeType"] != "SellPrice"
                || (string?)action["Operation"] != "Add" || (string?)J.At(action, "Target", "TargetSection") != "AbsolutePlayerHandAndStash"
                || (string?)J.At(action, "Value", "$type") != "TFixedValue")
                continue;
            var condition = J.At(action, "Target", "Conditions") as JObject;
            var type = (string?)condition?["$type"];
            if (condition is not null && type is not ("TCardConditionalSize" or "TCardConditionalTag")) continue;
            premiums.Add(new SellPremium((int)((double?)J.At(action, "Value", "Value") ?? 0),
                type == "TCardConditionalSize" ? Strings(condition!["Sizes"]) : null, (bool?)condition?["IsNot"] ?? false,
                type == "TCardConditionalTag" ? Strings(condition!["Tags"]) : null, (string?)condition?["Operator"] == "All"));
        }
        return premiums;
    }

    /// <summary>A standing BuyPrice change, with its target's BuyPrice condition if it has one.</summary>
    public sealed record PriceRule(string Operation, double Value, string? Comparison, double Threshold)
    {
        public bool Accepts(double price) => Comparison switch
        {
            null => true,
            "LessThanOrEqual" => price <= Threshold,
            "LessThan" => price < Threshold,
            "GreaterThan" => price > Threshold,
            "GreaterThanOrEqual" => price >= Threshold,
            "Equal" => Math.Abs(price - Threshold) < 1e-9,
            _ => true,
        };
    }

    private static List<PriceRule> AlwaysPriceRules(JObject row)
    {
        var rules = new List<PriceRule>();
        foreach (var ability in (row["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            if (ability["Prerequisites"] is JArray { Count: > 0 }) continue;
            var actions = new List<JObject>();
            if (ability["Action"] is JObject action)
            {
                if ((string?)action["$type"] == "TActionAnd") actions.AddRange((action["Actions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>());
                else actions.Add(action);
            }
            foreach (var a in actions.Where(a => (string?)a["AttributeType"] == "BuyPrice" && a["TargetCount"] is null or { Type: JTokenType.Null }))
            {
                var condition = J.At(a, "Target", "Conditions") as JObject;
                var onPrice = (string?)condition?["$type"] == "TCardConditionalAttribute" && (string?)condition!["Attribute"] == "BuyPrice";
                rules.Add(new PriceRule((string?)a["Operation"] ?? "", (double?)J.At(a, "Value", "Value") ?? 0,
                    onPrice ? (string?)condition!["ComparisonOperator"] : null,
                    onPrice ? (double?)J.At(condition, "ComparisonValue", "Value") ?? 0 : 0));
            }
        }
        return rules;
    }

    /// <summary>A merchant's on-deal price abilities, nested TActionAnd included: those gated on
    /// the Custom_0 roll are the sale (see Sale), ungated ones apply to every offer.</summary>
    private static (int Flat, double Multiplier) AlwaysPrices(JObject row)
    {
        var flat = 0;
        var multiplier = 1.0;
        foreach (var ability in (row["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            if (ability["Prerequisites"] is JArray { Count: > 0 }) continue;
            var actions = new List<JObject>();
            if (ability["Action"] is JObject action)
            {
                if ((string?)action["$type"] == "TActionAnd") actions.AddRange((action["Actions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>());
                else actions.Add(action);
            }
            foreach (var a in actions.Where(a => (string?)a["AttributeType"] == "BuyPrice" && a["TargetCount"] is null or { Type: JTokenType.Null }))
            {
                var value = (double?)J.At(a, "Value", "Value") ?? 0;
                if ((string?)a["Operation"] == "Subtract") flat += (int)value;
                else if ((string?)a["Operation"] == "Multiply") multiplier *= value;
            }
        }
        return (flat, multiplier);
    }

    /// <summary>Reads the sale out of a merchant's TTriggerOnEncounterCardsDealt abilities.</summary>
    private static (double Chance, double Multiplier, int Count) Sale(JObject row)
    {
        var abilities = (row["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>().ToList() ?? new();
        var roll = abilities.Select(a => J.At(a, "Action", "Value") as JObject)
            .FirstOrDefault(v => (string?)v?["$type"] == "TRangeValue");
        static JObject? PriceMultiply(JObject ability)
        {
            var action = ability["Action"] as JObject;
            var candidates = (string?)action?["$type"] == "TActionAnd"
                ? (action!["Actions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()
                : action is null ? Enumerable.Empty<JObject>() : new[] { action };
            return candidates.FirstOrDefault(a => (string?)a["AttributeType"] == "BuyPrice" && (string?)a["Operation"] == "Multiply");
        }
        var sale = abilities.FirstOrDefault(a => a["Prerequisites"] is JArray { Count: > 0 } && PriceMultiply(a) is not null);
        if (roll is null || sale is null) return (0, 1, 0);
        var saleAction = PriceMultiply(sale)!;
        var min = (double?)roll["MinValue"] ?? 0;
        var max = (double?)roll["MaxValue"] ?? 100;
        var threshold = (double?)sale.SelectToken("Prerequisites[0].Subject.Conditions.ComparisonValue.Value") ?? max;
        // Whole values from min to max, each equally likely (TRangeValue draws from [min, max + 1)).
        var chance = max > min ? Math.Clamp((max + 1 - threshold) / (max + 1 - min), 0, 1) : 0;
        return (chance, (double?)J.At(saleAction, "Value", "Value") ?? 1,
                (int?)J.At(saleAction, "TargetCount", "Value") ?? 1);
    }

    public sealed record EncounterMeta(Guid Id, string Name, string Type, string[] Heroes,
                                       string StartingTier, int Experience, bool SingleSpawn,
                                       JObject Raw);

    public sealed record CombatEncounter(Guid Id, string Name, Guid MonsterId, int Level,
                                         string Tier, int Gold, int Experience);

    public static RunData Load(string dbPath)
    {
        var data = new RunData();
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        connection.Open();
        foreach (var row in Rows(connection, "SELECT Data FROM game_modes"))
            data.GameMode = row;
        foreach (var row in Rows(connection, "SELECT Data FROM level_ups"))
        {
            data.HealthIncreaseByLevel[(int)row["Level"]!] = (int?)row["HealthIncrease"] ?? 0;
            if (row["Rewards"] is JObject rewards) data.LevelUpRewards[(int)row["Level"]!] = rewards;
        }

        foreach (var row in Rows(connection, "SELECT Data FROM cards"))
        {
            var type = (string?)row["$type"];
            var id = Guid.Parse((string)row["Id"]!);
            var name = (string?)row["InternalName"] ?? "?";
            var heroes = Strings(row["Heroes"]);
            var eligibility = (string?)row["SpawningEligibility"] ?? "Never";
            var tier = (string?)row["StartingTier"] ?? "Bronze";
            if (type is not null && type.StartsWith("TCardEncounter")) data.EncounterRows[id] = row;
            if (type is "TCardEncounterEvent" or "TCardEncounterPedestal" && eligibility == "GuidOnly"
                && !Strings(row["Tags"]).Contains("Merchant")
                && !name.Contains("Level Up") && !name.Contains("Tutorial") && !name.Contains("Start Run"))
            {
                data.Specials.Add(new EncounterMeta(id, name, type == "TCardEncounterPedestal" ? "Pedestal" : "Event",
                    heroes, tier, (int?)row["ExperienceAwardUponSelection"] ?? 0,
                    (bool?)row["IsSingleSpawn"] ?? false, row));
                var days = System.Text.RegularExpressions.Regex.Match(name, @"Day (\d+)(?:\s*(?:-|to)\s*(\d+))?(\+)?");
                if (days.Success)
                {
                    var from = int.Parse(days.Groups[1].Value);
                    var to = days.Groups[2].Success ? int.Parse(days.Groups[2].Value) : days.Groups[3].Success ? 99 : from;
                    data.SpecialDays[id] = (from, to);
                }
            }
            if (type is "TCardEncounterEvent" or "TCardEncounterPedestal" && name.Contains("(Level Up)"))
                data.LevelUps.Add(new EncounterMeta(id, name, type == "TCardEncounterPedestal" ? "Pedestal" : "Event",
                    heroes, tier, (int?)row["ExperienceAwardUponSelection"] ?? 0, false, row));
            switch (type)
            {
                case "TCardItem" or "TCardSkill":
                    var tiers = (row["Tiers"] as JObject) ?? new JObject();
                    data.CardRows[id] = row;
                    data.Cards[id] = new CardMeta(
                        id, name, type == "TCardItem" ? "Item" : "Skill",
                        (string?)row["Size"] ?? "Medium", tier, heroes,
                        Strings(row["Tags"]), Strings(row["HiddenTags"]), eligibility,
                        // Not below its starting tier: every Legendary card lists a Diamond block too, and no
                        // such card is ever Diamond (S20 pool: 3572 of 3572 Legendary), but shelves that
                        // rolled Diamond offered Sizeinator and the other Always ones at it.
                        TierOrder.Where(t => tiers.ContainsKey(t) && Array.IndexOf(TierOrder, t) >= Array.IndexOf(TierOrder, tier)).ToArray(),
                        (row["Enchantments"] as JObject)?.Properties().Select(p => p.Name).ToArray()
                            ?? Array.Empty<string>(),
                        tiers)
                    {
                        // CardInstance.GetActiveAbilities: the tier's AbilityIds, and an enchantment's own abilities.
                        CritTiers = tiers.Properties().Where(t => (t.Value["AbilityIds"] as JArray ?? new JArray())
                            .Any(a => CritAbility(row["Abilities"]?[(string)a!]))).Select(t => t.Name).ToHashSet(),
                        CritEnchantments = ((row["Enchantments"] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                            .Where(e => (e.Value["Abilities"] as JObject)?.Properties().Any(a => CritAbility(a.Value)) == true)
                            .Select(e => e.Name).ToHashSet(),
                    };
                    if (type == "TCardItem" && Strings(row["HiddenTags"]).Contains("SpawnMusicNote")) data.SoldOnPurchase[id] = row;
                    if (type == "TCardItem" && Ticket(row) is { } ticket) data.Tickets.Add((id, ticket.Expedition, ticket.Day));
                    break;
                case "TCardSocketEffect" or "TCardMusicNoteSocketEffect":
                    var effectTiers = (row["Tiers"] as JObject) ?? new JObject();
                    data.SocketEffects[id] = new CardMeta(
                        id, name, "SocketEffect", (string?)row["Size"] ?? "Small", tier, heroes,
                        Strings(row["Tags"]), Strings(row["HiddenTags"]), eligibility,
                        TierOrder.Where(t => effectTiers.ContainsKey(t)).ToArray(), Array.Empty<string>(), effectTiers);
                    data.SocketEffectRows[id] = row;
                    if (Enum.TryParse<EMusicNote>((string?)row["MusicNote"], out var note)) data.MusicNotes[id] = (int)note;
                    break;
                case "TCardPlayerEffect":
                    data.PlayerEffects[id] = row;
                    break;
                case "TCardEncounterEvent" when eligibility == "GuidOnly"
                                                 && Strings(row["Tags"]).Contains("Merchant")
                                                 && J.At(row, "SelectionContext", "SpawnContext") is JObject guidOnlySpawn:
                {
                    var guidOnlyReroll = J.At(row, "SelectionContext", "Rules", "RerollRules");
                    data.MerchantsById[id] = new Merchant(id, name, heroes, tier, guidOnlySpawn,
                        (int?)J.At(guidOnlyReroll, "TotalAllowedRerolls") ?? 0,
                        (int?)J.At(guidOnlyReroll, "StartingCost") ?? 0,
                        (int?)J.At(guidOnlyReroll, "CostIncrease") ?? 0,
                        (bool?)row["IsSingleSpawn"] ?? false,
                        (int?)row["ExperienceAwardUponSelection"] ?? 0)
                    {
                        SaleChance = Sale(row).Chance, SaleMultiplier = Sale(row).Multiplier, SaleCount = Sale(row).Count,
                        FlatDiscount = AlwaysPrices(row).Flat, AlwaysMultiplier = AlwaysPrices(row).Multiplier,
                        PriceRules = AlwaysPriceRules(row), SellPremiums = SellPremiumsOf(row),
                        Free = (bool?)J.At(row, "SelectionContext", "Rules", "SelectionIsFree") ?? false,
                        PickOne = !((bool?)J.At(row, "SelectionContext", "Rules", "CanSelectMultiple") ?? true),
                    };
                    break;
                }
                case "TCardEncounterEvent" when eligibility == "Always":
                    var context = row["SelectionContext"] as JObject;
                    if (Strings(row["Tags"]).Contains("Merchant")
                        && context?["SpawnContext"] is JObject spawn)
                    {
                        var reroll = J.At(context, "Rules", "RerollRules");
                        data.Merchants.Add(new Merchant(
                            id, name, heroes, tier, spawn,
                            (int?)J.At(reroll, "TotalAllowedRerolls") ?? 0,
                            (int?)J.At(reroll, "StartingCost") ?? 0,
                            (int?)J.At(reroll, "CostIncrease") ?? 0,
                            (bool?)row["IsSingleSpawn"] ?? false,
                            (int?)row["ExperienceAwardUponSelection"] ?? 0)
                        {
                            SaleChance = Sale(row).Chance,
                            SaleMultiplier = Sale(row).Multiplier,
                            SaleCount = Sale(row).Count,
                            FlatDiscount = AlwaysPrices(row).Flat,
                            AlwaysMultiplier = AlwaysPrices(row).Multiplier,
                            PriceRules = AlwaysPriceRules(row),
                            SellPremiums = SellPremiumsOf(row),
                            Free = (bool?)J.At(context, "Rules", "SelectionIsFree") ?? false,
                            PickOne = !((bool?)J.At(context, "Rules", "CanSelectMultiple") ?? true),
                        });
                        data.MerchantsById[id] = data.Merchants[^1];
                    }
                    else
                    {
                        data.Events.Add(new EncounterMeta(
                            id, name, "Event", heroes, tier,
                            (int?)row["ExperienceAwardUponSelection"] ?? 0,
                            (bool?)row["IsSingleSpawn"] ?? false, row));
                    }
                    break;
                case "TCardEncounterPedestal" when eligibility == "Always":
                    data.Pedestals.Add(new EncounterMeta(
                        id, name, "Pedestal", heroes, tier,
                        (int?)row["ExperienceAwardUponSelection"] ?? 0,
                        (bool?)row["IsSingleSpawn"] ?? false, row));
                    break;
                case "TCardEncounterCombat":
                    var combatant = row["CombatantType"];
                    if ((string?)J.At(combatant, "$type") != "TCombatantMonster"
                        || !Guid.TryParse((string?)J.At(combatant, "MonsterTemplateId"), out var monsterId)) break;
                    var monsterEncounter = new CombatEncounter(
                        id, name, monsterId,
                        (int?)combatant!["Level"] ?? 0, tier,
                        (int?)row["RewardCombatGold"] ?? 0, (int?)row["RewardCombatXp"] ?? 0);
                    data.CombatsById[id] = monsterEncounter;
                    if (eligibility == "Always") data.Combats.Add(monsterEncounter);
                    break;
            }
        }
        // Expeditions and their rooms are not the special slot's: a ticket opens one on its day
        // (RunSimulator.OfferEncounters) and its step's replacement set deals the rest
        // (RunConfig.ReplacementSets). Live play's special_seen lists Crash Site Expedition and Crystal
        // Growth Chamber on day 6 only because ticket holders went there.
        var expeditions = data.Tickets.Select(t => t.Expedition).ToHashSet();
        data.Specials.RemoveAll(e => expeditions.Contains(e.Id)
                                     || System.Text.RegularExpressions.Regex.IsMatch(e.Name, @"^\[[^\]]*Expedition\]"));
        return data;
    }

    /// <summary>An expedition ticket: an item whose aura sets one encounter's BuyPrice (the expedition's
    /// 9999999) and whose tooltip names the day ("On Day 6, ..."). Null for any other item.</summary>
    private static (Guid Expedition, int Day)? Ticket(JObject row)
    {
        var tips = string.Join(" ", ((J.At(row, "Localization", "Tooltips") as JArray) ?? new JArray())
            .Select(t => (string?)J.At(t, "Content", "Text")));
        var day = System.Text.RegularExpressions.Regex.Match(tips, @"On Day (\d+)");
        if (!day.Success) return null;
        foreach (var aura in (row["Auras"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
            if ((string?)J.At(aura, "Action", "AttributeType") == "BuyPrice"
                && (string?)J.At(aura, "Action", "Target", "Conditions", "$type") == "TCardConditionalId"
                && Guid.TryParse((string?)J.At(aura, "Action", "Target", "Conditions", "Id"), out var expedition))
                return (expedition, int.Parse(day.Groups[1].Value));
        return null;
    }

    /// <summary>An encounter row as an encounter hour offers it (an expedition, a replacement set's room).</summary>
    public static EncounterMeta MetaOf(JObject row)
        => new(Guid.Parse((string)row["Id"]!), (string?)row["InternalName"] ?? "?",
               (string?)row["$type"] == "TCardEncounterPedestal" ? "Pedestal" : "Event", Strings(row["Heroes"]),
               (string?)row["StartingTier"] ?? "Bronze", (int?)row["ExperienceAwardUponSelection"] ?? 0,
               (bool?)row["IsSingleSpawn"] ?? false, row);

    /// <summary>Tier odds for shop items and skills on a given day (the table stops at day 20).</summary>
    public IReadOnlyList<(string Tier, double Chance)> TierOdds(int day)
    {
        var table = (JObject)GameMode["ItemSkillSpawnTierPercantagesByDay"]!;
        var key = Math.Clamp(day, 1, table.Properties().Select(p => int.Parse(p.Name)).Max()).ToString();
        var odds = (JObject)table[key]!;
        return TierOrder.Where(t => odds.ContainsKey(t))
                        .Select(t => (t, (double)odds[t]!))
                        .Where(o => o.Item2 > 0)
                        .ToList();
    }

    /// <summary>The price a tier lists or inherits from a tier below it (TierResolver.Price), else the table's.</summary>
    private static int? Listed(CardMeta card, string tier, string name)
    {
        int? listed = null;
        foreach (var t in TierOrder)
        {
            if ((int?)J.At(card.TierData, t, "Attributes", name) is { } value) listed = value;
            if (t == tier) break;
        }
        return listed;
    }

    public int BuyPrice(CardMeta card, string tier)
    {
        var listed = Listed(card, tier, "BuyPrice");
        if (listed is not null) return listed.Value;
        var table = card.Type == "Skill" ? "SkillBuyPrices" : "ItemBuyPrices";
        var size = card.Type == "Skill" ? "Medium" : card.Size;
        return (int?)J.At(GameMode, "StandardPrices", table, size, tier) ?? 0;
    }

    public int SellPrice(CardMeta card, string tier)
    {
        var listed = Listed(card, tier, "SellPrice");
        if (listed is not null) return listed.Value;
        var table = card.Type == "Skill" ? "SkillSellPrices" : "ItemSellPrices";
        var size = card.Type == "Skill" ? "Medium" : card.Size;
        return (int?)J.At(GameMode, "StandardPrices", table, size, tier) ?? 0;
    }

    public static ETier ToTier(string tier) => Enum.Parse<ETier>(tier);

    private static IEnumerable<JObject> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return JObject.Parse(reader.GetString(0));
    }

    private static string[] Strings(JToken? token)
        => token is JArray array ? array.Select(t => (string)t!).ToArray() : Array.Empty<string>();
}

/// <summary>Null-safe walk through GameData JSON, where absent members are often explicit nulls.</summary>
public static class J
{
    public static JToken? At(JToken? token, params string[] path)
    {
        foreach (var key in path)
        {
            if (token is not JObject obj) return null;
            token = obj[key];
        }
        return token is null || token.Type == JTokenType.Null ? null : token;
    }
}
