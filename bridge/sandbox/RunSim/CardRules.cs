using BazaarGameShared.Domain.Core.Types;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>What run prerequisites read about the simulated player.</summary>
public sealed record RunView(int Day, string Hero, int Level, IReadOnlyList<Held> Board,
                             IReadOnlyList<Held> Skills, SocketBoard Sockets)
{
    /// <summary>The stash: "hand and stash" sections count it with the board.</summary>
    public IReadOnlyList<Held> Stash { get; init; } = Array.Empty<Held>();

    /// <summary>The player's attributes by name (Gold, Level, Custom_N...), for player prerequisites;
    /// null leaves them unjudged (they pass, as before).</summary>
    public Func<string, int>? Player { get; init; }

    /// <summary>The encounter card whose ability is judged, with its own Custom counters as gains (a
    /// prerequisite on TTargetCardSelf: Salvage Yard, "Custom_0 is 0").</summary>
    public Held? Self { get; init; }
}

/// <summary>How long a change the run makes to a card or the player lasts: the rest of the run, or
/// what GameData's TDeterminantDuration calls UntilEndOfDay / UntilEndOfHour.</summary>
public enum Lasting { Run, Day, Hour }

/// <summary>A card the simulated player holds, with what the run has done to it.</summary>
public sealed class Held
{
    public required RunData.CardMeta Card;
    public required string Tier;
    /// <summary>The enchantment the card carries now, a temporary one included (TemporaryEnchantment).</summary>
    public string? Enchantment;
    /// <summary>Permanent attribute changes from events (+damage, +value, ...).</summary>
    public Dictionary<ECardAttributeType, int> Deltas = new();
    /// <summary>"For the rest of the day": the drinks sold (Punch Punch +10 to +80 Damage on your
    /// weapons, Yetarian Cooler 5-10% Cooldown Reduction, Herma's Smoothie, Liquid Courage...) and
    /// Jules' Cafe's Strong Brew and Rejuvenating Blend. Gone at the start of the next day.</summary>
    public Dictionary<ECardAttributeType, int> DayDeltas = new();
    /// <summary>"For the hour": Crypto's value, rolled anew at each hour's start (0 to 5 / 10 / 20 / 40
    /// by tier) and gone at the next one, so it never adds up. Gone at the start of the next hour.</summary>
    public Dictionary<ECardAttributeType, int> HourDeltas = new();
    /// <summary>Mystery Flavor enchants the leftmost unenchanted item "for the rest of the day": while
    /// this is Day (or Hour), Enchantment is that temporary one and EnchantmentBefore what the card goes
    /// back to when it lapses. Run when nothing temporary is on it.</summary>
    public Lasting TemporaryEnchantment;
    public string? EnchantmentBefore;
    /// <summary>Tiny (a run gain like any other: Sizeinator, a Tiny package's item): one size less on the
    /// board and in the stash and in size conditions, everything else (price, value) the printed size's.</summary>
    public bool IsTiny => Gain(ECardAttributeType.Tiny) > 0;
    public string Size => !IsTiny ? Card.Size : Card.Size switch { "Large" => "Medium", "Medium" => "Small", var size => size };
    public int Cells => RunData.CardMeta.CellsOf(Size);

    /// <summary>Tags the run added (Caracal: two random tags when bought).</summary>
    public HashSet<ECardTag> Tags = new();

    /// <summary>What the card carries now: Deltas plus the day's and the hour's. Live, the card face
    /// shows the boosted value and every rule reads it, so fights, sell price, card conditions, the RL
    /// observation and placement all read this, never Deltas alone. Deltas itself while nothing
    /// temporary is on the card (almost always), so those cards read exactly as before.</summary>
    public IReadOnlyDictionary<ECardAttributeType, int> Gains
    {
        get
        {
            if (DayDeltas.Count == 0 && HourDeltas.Count == 0) return Deltas;
            var all = new Dictionary<ECardAttributeType, int>(Deltas);
            foreach (var (type, delta) in DayDeltas.Concat(HourDeltas)) all[type] = all.GetValueOrDefault(type) + delta;
            return all;
        }
    }

    /// <summary>One attribute of Gains.</summary>
    public int Gain(ECardAttributeType type)
        => Deltas.GetValueOrDefault(type) + DayDeltas.GetValueOrDefault(type) + HourDeltas.GetValueOrDefault(type);

    /// <summary>An attribute change the run makes, into the layer it lasts for (nothing for 0).</summary>
    public void Add(ECardAttributeType type, int delta, Lasting lasting = Lasting.Run)
    {
        if (delta == 0) return;
        var layer = lasting switch { Lasting.Day => DayDeltas, Lasting.Hour => HourDeltas, _ => Deltas };
        layer[type] = layer.GetValueOrDefault(type) + delta;
    }

    /// <summary>An enchantment the run puts on the card. A temporary one remembers what to go back to
    /// (the first one's, if the card is enchanted for the day twice); a lasting one replaces it for good.</summary>
    public void Enchant(string? enchantment, Lasting lasting = Lasting.Run)
    {
        if (lasting == Lasting.Run)
            TemporaryEnchantment = Lasting.Run;
        else if (TemporaryEnchantment == Lasting.Run)
            (TemporaryEnchantment, EnchantmentBefore) = (lasting, Enchantment);
        else if (lasting == Lasting.Day)
            TemporaryEnchantment = Lasting.Day;
        Enchantment = enchantment;
    }

    /// <summary>The day is over: the day's and the hour's changes lapse.</summary>
    public void EndDay()
    {
        DayDeltas.Clear();
        EndHour();
        if (TemporaryEnchantment != Lasting.Run) (Enchantment, TemporaryEnchantment) = (EnchantmentBefore, Lasting.Run);
    }

    /// <summary>The hour is over: the hour's changes lapse.</summary>
    public void EndHour()
    {
        HourDeltas.Clear();
        if (TemporaryEnchantment == Lasting.Hour) (Enchantment, TemporaryEnchantment) = (EnchantmentBefore, Lasting.Run);
    }

    /// <summary>A transform made it another card: nothing the run did to the old one stays.</summary>
    public void Forget()
    {
        Deltas.Clear();
        DayDeltas.Clear();
        HourDeltas.Clear();
        Tags.Clear();
        TemporaryEnchantment = Lasting.Run;
        EnchantmentBefore = null;
    }

    /// <summary>A copy with its own layers (the bot's what-ifs restore the run from these).</summary>
    public Held Clone() => new()
    {
        Card = Card, Tier = Tier, Enchantment = Enchantment,
        Deltas = new Dictionary<ECardAttributeType, int>(Deltas),
        DayDeltas = new Dictionary<ECardAttributeType, int>(DayDeltas),
        HourDeltas = new Dictionary<ECardAttributeType, int>(HourDeltas),
        TemporaryEnchantment = TemporaryEnchantment, EnchantmentBefore = EnchantmentBefore,
        Tags = new HashSet<ECardTag>(Tags),
    };

    /// <summary>A Duration as GameData writes it on an action (TDeterminantDuration's DurationType).</summary>
    public static Lasting LastingOf(JToken? action) => (string?)J.At(action, "Duration", "DurationType") switch
    {
        "UntilEndOfDay" => Lasting.Day,
        "UntilEndOfHour" => Lasting.Hour,
        _ => Lasting.Run,
    };
}

/// <summary>
/// The out-of-combat half of the card language the run layer needs: card
/// conditionals (target and pedestal criteria), values, per-tier attributes and
/// run prerequisites. Anything not understood is counted, never guessed silently.
/// </summary>
public static class CardRules
{
    public static readonly Dictionary<string, int> Unsupported = new();

    /// <summary>A card's attribute at a tier: tiers only list what changed, so they accumulate.</summary>
    public static int Attribute(RunData.CardMeta card, string tier, string name)
    {
        var value = 0;
        foreach (var t in RunData.TierOrder)
        {
            if (J.At(card.TierData, t, "Attributes", name) is { } v) value = (int)v;
            if (t == tier) break;
        }
        return value;
    }

    public static bool Matches(JToken? condition, Held held)
    {
        if (condition is not JObject c) return true;
        var negate = (bool?)c["IsNot"] ?? false;
        bool result;
        switch ((string?)c["$type"])
        {
            case "TCardConditionalAnd":
                result = Conditions(c).All(x => Matches(x, held));
                break;
            case "TCardConditionalOr":
                result = Conditions(c).Any(x => Matches(x, held));
                break;
            case "TCardConditionalTag":
                result = TagMatch(Strings(c["Tags"]), held.Tags.Count == 0 ? held.Card.Tags : held.Card.Tags.Concat(held.Tags.Select(t => t.ToString())).ToArray(),
                                  (string?)c["Operator"]);
                break;
            case "TCardConditionalHiddenTag":
                result = TagMatch(Strings(c["Tags"]), held.Card.HiddenTags, (string?)c["Operator"]);
                break;
            case "TCardConditionalTier":
                result = Strings(c["Tiers"]).Contains(held.Tier);
                break;
            case "TCardConditionalSize":
                result = Strings(c["Sizes"]).Contains(held.Size);
                break;
            case "TCardConditionalHero":
                // Shipped IsSatisfiedBy: Any, All or None of the named heroes are the card's.
                result = TagMatch(Strings(c["Heroes"]), held.Card.Heroes, (string?)c["Operator"]);
                break;
            case "TCardConditionalType":
                result = (string?)c["CardType"] == held.Card.Type;
                break;
            case "TCardConditionalId":
                result = string.Equals((string?)c["Id"], held.Card.Id.ToString(), StringComparison.OrdinalIgnoreCase);
                break;
            case "TCardConditionalCanCrit":
                result = held.Card.CanCrit(held.Tier, held.Enchantment);
                break;
            case "TCardConditionalEnchantmentEligible":
                var wanted = (string?)c["Enchantment"];
                result = wanted is null ? held.Card.EnchantmentEligible : held.Card.Enchantments.Contains(wanted);
                break;
            case "TCardConditionalHasEnchantment":
                result = held.Enchantment is not null
                         && ((string?)c["Enchantment"] is not { } e || e == held.Enchantment);
                break;
            case "TCardConditionalAttribute":
                var attribute = (string?)c["Attribute"] ?? "";
                var have = Attribute(held.Card, held.Tier, attribute)
                           + (Enum.TryParse<ECardAttributeType>(attribute, out var type)
                               ? held.Gain(type) : 0);
                result = Compare(have, (string?)c["ComparisonOperator"], Value(c["ComparisonValue"], null));
                break;
            default:
                Count((string?)c["$type"] ?? "?");
                result = true;
                break;
        }
        return result != negate;
    }

    /// <summary>A fixed or ranged value; references to run state resolve through lookup or count as unsupported.</summary>
    public static int Value(JToken? token, Random? rng, Func<string, int>? playerAttribute = null)
    {
        if (token is not JObject v) return 0;
        switch ((string?)v["$type"])
        {
            case "TFixedValue":
                return (int)Math.Round((double)v["Value"]!);
            case "TRangeValue":
                var min = (double?)v["MinValue"] ?? 0;
                var max = (double?)v["MaxValue"] ?? min;
                // The shipped TRangeValue draws from [min, max + 1) and the attribute keeps the whole part:
                // every whole value from min to max is equally likely (0..100 reaches 80 in 21 of 101).
                return rng is null ? (int)Math.Round((min + max) / 2) : (int)Math.Floor(min + rng.NextDouble() * (max + 1 - min));
            case "TReferenceValuePlayerAttribute" or "TReferenceValuePlayerAttributeUnscaled"
                when playerAttribute is not null:
                var raw = playerAttribute((string?)v["AttributeType"] ?? "");
                var modifier = v["Modifier"] as JObject;
                var scale = (double?)J.At(modifier, "Value", "Value") ?? 1;
                return (string?)J.At(modifier, "ModifyMode") == "Multiply" ? (int)Math.Round(raw * scale) : raw;
            default:
                Count((string?)v["$type"] ?? "?");
                return (int)Math.Round((double?)v["DefaultValue"] ?? 0);
        }
    }

    /// <summary>Spawn-group and step prerequisites the run layer can judge (day, hero, cards held,
    /// skills, socket effects, room for a Note).</summary>
    public static bool Prerequisites(JToken? prerequisites, RunView run)
    {
        if (prerequisites is not JArray list) return true;
        foreach (var p in list.OfType<JObject>())
        {
            switch ((string?)p["$type"])
            {
                case "TPrerequisiteRun":
                    if (!RunCondition(p["Conditions"], run)) return false;
                    break;
                case "TPrerequisiteCardCount":
                    var subject = p["Subject"] as JObject;
                    // The subject's section picks what is counted: Inspired by Jules asks for a
                    // HeatedReference item on the board and for its own skill not yet learned. Hand and
                    // stash counts both (live: Nautica's Package in the stash, Farai dealt Ask for Help).
                    var section = (string?)J.At(subject, "TargetSection") ?? "";
                    IEnumerable<Held> pool = (string?)subject?["$type"] == "TTargetCardSelf"
                        ? run.Self is { } self ? new[] { self } : Array.Empty<Held>()
                        : section.Contains("Skills") ? run.Skills
                        : section.Contains("SocketEffects") ? run.Sockets.All.Select(e => new Held { Card = e.Effect.Card, Tier = e.Effect.Tier })
                        // SelfBoard is hand, stash and skills (shipped TargetSystem.GetPlayerBoard): Inspired by Karnok
                        // and Jules count a card in the stash or a skill (real: 1,019 of 1,030 offers stash-only).
                        : section.Contains("Board") ? run.Board.Concat(run.Stash).Concat(run.Skills)
                        : section.Contains("HandAndStash") ? run.Board.Concat(run.Stash)
                        : section.Contains("Stash") ? run.Stash
                        : run.Board;
                    var count = pool.Count(h => Matches(J.At(subject, "Conditions"), h));
                    if (!Compare(count, (string?)p["Comparison"], (int?)p["Amount"] ?? 1)) return false;
                    break;
                case "TPrerequisitePlayer" when run.Player is not null:
                    // Only [Bex] 3rd Quarter's results use one in a spawn query (Custom_0 against Custom_1, the bet).
                    if (!PlayerCondition(J.At(p, "Subject", "Conditions"), run.Player)) return false;
                    break;
                default:
                    Count((string?)p["$type"] ?? "?");
                    break;
            }
        }
        return true;
    }

    private static bool PlayerCondition(JToken? condition, Func<string, int> player)
    {
        if (condition is not JObject c) return true;
        var negate = (bool?)c["IsNot"] ?? false;
        bool result;
        switch ((string?)c["$type"])
        {
            case "TPlayerConditionalAttribute":
                result = Compare(player((string?)c["Attribute"] ?? ""), (string?)c["ComparisonOperator"],
                                 Value(c["ComparisonValue"], null, player));
                break;
            default:
                Count((string?)c["$type"] ?? "?");
                result = true;
                break;
        }
        return result != negate;
    }

    private static bool RunCondition(JToken? condition, RunView run)
    {
        if (condition is not JObject c) return true;
        var negate = (bool?)c["IsNot"] ?? false;
        bool result;
        switch ((string?)c["$type"])
        {
            case "TRunConditionalCurrentDay":
                result = Compare(run.Day, (string?)c["ComparisonOperator"], (int?)c["CurrentDay"] ?? 0);
                break;
            case "TRunConditionalPlayerHero":
                // Operator "None": the hero is not one of these (live: Dooley/Jules/Hero8 options hidden from Vanessa).
                result = Strings(c["Heroes"]).Contains(run.Hero) != ((string?)c["Operator"] == "None");
                break;
            case "TRunConditionalMusicNoteHasValidSocket":
                // The shipped check: SocketedContainer.CanPlaceMusicNote (see SocketBoard). With no
                // Note down that is "some free socket", which is what Inspired by Jules asks of
                // the other heroes.
                result = Enum.TryParse<EMusicNote>((string?)c["MusicNote"], out var note)
                         && run.Sockets.CanPlaceNote((int)note, run.Level);
                break;
            case "TRunConditionalAnd":
                result = Conditions(c).All(x => RunCondition(x, run));
                break;
            case "TRunConditionalOr":
                result = Conditions(c).Any(x => RunCondition(x, run));
                break;
            default:
                Count((string?)c["$type"] ?? "?");
                result = true;
                break;
        }
        return result != negate;
    }

    public static bool Compare(int have, string? op, int value) => op switch
    {
        "Equal" => have == value,
        "NotEqual" => have != value,
        "GreaterThan" => have > value,
        "GreaterThanOrEqual" => have >= value,
        "LessThan" => have < value,
        "LessThanOrEqual" => have <= value,
        _ => true,
    };

    private static bool TagMatch(string[] wanted, string[] have, string? op)
        => op == "All" ? wanted.All(have.Contains) : op == "None" ? !wanted.Any(have.Contains) : wanted.Any(have.Contains);

    private static IEnumerable<JToken> Conditions(JObject c)
        => (c["Conditions"] as JArray) ?? Enumerable.Empty<JToken>();

    private static string[] Strings(JToken? token)
        => token is JArray array ? array.Select(t => (string)t!).ToArray() : Array.Empty<string>();

    public static void Count(string type)
    {
        lock (Unsupported) Unsupported[type] = Unsupported.GetValueOrDefault(type) + 1;
    }
}
