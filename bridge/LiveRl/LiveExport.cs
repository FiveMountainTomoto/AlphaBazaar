using System.Runtime.CompilerServices;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>What a run's own decisions say about the encounter being played, for the export (live-fidelity):
/// the same things the live driver remembers (LiveMemory), kept from the options the run's policy took.</summary>
internal sealed class LiveExportContext
{
    public Guid? Encounter, LevelUp, Monster, Pedestal;
    public readonly List<Guid> Steps = new();
    public Guid? ShopSource;
    public int RerollsDone;
    public bool ShopOpen;
    public int ChoicesSeen = -1, ChoicesDay = -1;
}

/// <summary>
/// The fidelity check's other half: a run's state at a decision written as the live plugin writes a snapshot
/// (tools/bazaar_plugin StateDump: run, state, player, cards), so the bridge can read it back exactly as it reads
/// the game. Card numbers are written the way the live snapshot carries them: the auras of the board folded in,
/// CooldownMax reduced, prices without their own value auras; the hero's gold, income, experience, level and
/// prestige with the side's auras.
/// </summary>
public sealed partial class RunSimulator
{
    private static readonly ConditionalWeakTable<Held, string> ExportIds = new();
    private static int _exportIds;

    private static string ExportId(Held h, string prefix)
        => ExportIds.GetValue(h, _ => $"{prefix}_{Interlocked.Increment(ref _exportIds)}");

    /// <summary>The snapshot for this decision, or a reason why live never shows it.</summary>
    internal (JObject? State, string? Skip) ExportLive(Decision decision, LiveExportContext ctx)
    {
        string page;
        Guid? encounter = null;
        switch (decision.Kind)
        {
            case "encounter" or "monster" or "pvp": page = "Choice"; break;
            case "shop": page = "Encounter"; encounter = decision.Source; break;
            case "event_step" or "event_offer":
                (page, encounter) = ctx.LevelUp is not null ? ("LevelUp", (Guid?)null) : ("Encounter", ctx.Encounter);
                break;
            case "levelup": page = "LevelUp"; break;
            case "loot": page = "Loot"; encounter = ctx.Monster; break;
            case "target" when ctx.Pedestal is { } pedestal: page = "Pedestal"; encounter = pedestal; break;
            case "target": return (null, "event target: live, the game picks the X-most item itself");
            default: return (null, $"kind {decision.Kind}");
        }

        var cards = new JArray();
        var selection = new JArray();
        var offers = 0;
        JObject Offer(string type, Guid template, string? tier, string? enchant, JObject attributes, string? size = null)
        {
            var id = $"{(type is "Item" ? "itm" : type is "Skill" ? "skl" : "enc")}_o{++offers}";
            var card = new JObject
            {
                ["id"] = id, ["template"] = template.ToString(), ["name"] = Name(template), ["type"] = type, ["size"] = size ?? "Medium",
                ["tier"] = tier ?? "Bronze", ["owner"] = null, ["section"] = null, ["socket"] = null, ["state"] = "Alive",
                ["enchant"] = enchant, ["tags"] = new JArray(), ["attributes"] = attributes,
            };
            cards.Add(card);
            selection.Add(id);
            return card;
        }
        JObject Priced(int price) => new() { ["BuyPrice"] = price };
        string EncounterType(Guid id) => _data.EncounterRows.TryGetValue(id, out var row) ? (string?)row["$type"] switch
        {
            "TCardEncounterPedestal" => "PedestalEncounter",
            "TCardEncounterStep" => "EncounterStep",
            "TCardEncounterCombat" => "CombatEncounter",
            _ => "EventEncounter",
        } : "EventEncounter";
        void Offered(Guid card, string tier, int price, string? enchantment, bool tiny = false)
        {
            if (!_data.Cards.TryGetValue(card, out var meta)) return;
            var attrs = Priced(price);
            var size = meta.Size;
            if (tiny && size is "Large" or "Medium")
            {
                attrs["Tiny"] = 1;
                size = size == "Large" ? "Medium" : "Small";
            }
            Offer(meta.Type, card, tier, enchantment, attrs, size);
        }

        switch (decision.Kind)
        {
            case "encounter":
                foreach (var o in decision.Options.Where(o => o.Kind is "merchant" or "event" or "pedestal"))
                    Offer(o.Kind == "pedestal" ? "PedestalEncounter" : "EventEncounter", o.Encounter!.Value, null, null, new JObject());
                break;
            case "monster":
                foreach (var o in decision.Options) Offer("CombatEncounter", o.Encounter!.Value, o.Tier, null, new JObject());
                break;
            case "pvp":
                Offer("PvpEncounter", Guid.Empty, null, null, new JObject());
                break;
            case "shop":
                foreach (var o in decision.Options.Where(o => o.Kind == "buy")) Offered(o.Card!.Value, o.Tier!, o.Price, o.Enchantment);
                foreach (var w in _window ?? new List<Offer>()) Offered(w.Card.Id, w.Tier, w.Price, w.Enchantment, w.Tiny);
                break;
            case "event_step":
                foreach (var o in decision.Options) Offer("EncounterStep", o.Encounter!.Value, null, null, new JObject());
                foreach (var o in PlayShut ?? new List<DecisionOption>()) Offer("EncounterStep", o.Encounter!.Value, null, null, new JObject());
                break;
            case "event_offer" or "loot":
                // A free card shows its usual price live (Bronze item (Level Up): 2 gold, taken for nothing).
                foreach (var o in decision.Options.Where(o => o.Kind == "take"))
                    Offered(o.Card!.Value, o.Tier!, o.Price > 0 ? o.Price : _data.Cards.TryGetValue(o.Card.Value, out var meta) ? _data.BuyPrice(meta, o.Tier!) : 0, o.Enchantment);
                foreach (var o in PlayShut ?? new List<DecisionOption>()) Offered(o.Card!.Value, o.Tier!, o.Price, o.Enchantment);
                break;
            case "levelup":
                foreach (var o in decision.Options) Offer(EncounterType(o.Encounter!.Value), o.Encounter!.Value, null, null, new JObject());
                break;
        }

        // Held cards where the run has them: the board as Arrange() lays it out, the stash packed from socket 0.
        var boardAt = Arrange().ToDictionary(p => p.Held, p => p.Socket);
        var stashAt = new Dictionary<Held, int>(ReferenceEqualityComparer.Instance);
        var next = 0;
        foreach (var h in _stash)
        {
            stashAt[h] = next;
            next += h.Cells;
        }
        var (side, built) = InspectionSide(boardAt, stashAt);
        var numbers = built.ToDictionary(p => p.Held, p => p.Card);
        JObject Attributes(Held h)
        {
            var attributes = new JObject();
            if (!numbers.TryGetValue(h, out var card)) return attributes;
            foreach (var type in card.KnownAttributes.Concat(card.AuraAttributes.Keys).Distinct().OrderBy(t => (int)t))
            {
                if (type == ECardAttributeType.CooldownMax)
                {
                    attributes["CooldownMax"] = CombatEngine.EffectiveCooldown(card, 50);
                    continue;
                }
                if (card.GetAttributeValue(type) is not { } value) continue;
                attributes[type.ToString()] = value;
            }
            attributes["SellPrice"] = SellValue(h);  // what selling it pays the run
            return attributes;
        }
        JObject HeldCard(Held h, string type, string? section, int? socket) => new()
        {
            ["id"] = ExportId(h, type == "Skill" ? "skl" : "itm"), ["template"] = h.Card.Id.ToString(), ["name"] = h.Card.Name,
            ["type"] = type, ["size"] = h.Size, ["tier"] = h.Tier, ["owner"] = "player", ["section"] = section,
            ["socket"] = socket is null ? null : $"Socket_{socket}", ["state"] = "Alive", ["enchant"] = h.Enchantment,
            ["tags"] = new JArray(h.Card.Tags.Concat(h.Tags.Select(t => t.ToString())).Distinct()), ["attributes"] = Attributes(h),
        };
        foreach (var h in _board)
            cards.Add(HeldCard(h, "Item", "Hand", boardAt.TryGetValue(h, out var s) ? s : null));
        foreach (var h in _stash) cards.Add(HeldCard(h, "Item", "Stash", stashAt[h]));
        foreach (var h in _skills) cards.Add(HeldCard(h, "Skill", null, null));
        foreach (var (socket, effect) in _sockets.All)
            cards.Add(new JObject
            {
                ["id"] = $"sfx_{socket}", ["template"] = effect.Card.Id.ToString(), ["name"] = effect.Card.Name, ["type"] = "SocketEffect",
                ["size"] = "Small", ["tier"] = effect.Tier, ["owner"] = "player", ["section"] = "Hand", ["socket"] = $"Socket_{socket}",
                ["state"] = "Alive", ["enchant"] = null, ["tags"] = new JArray(), ["attributes"] = new JObject(),
            });

        var player = new JObject();
        int Hero(EPlayerAttributeType type, int value) => value + side.AuraExtra.GetValueOrDefault(type);
        player["Gold"] = Hero(EPlayerAttributeType.Gold, _gold);
        player["Income"] = Hero(EPlayerAttributeType.Income, _income);
        player["Experience"] = Hero(EPlayerAttributeType.Experience, _xp);
        player["Level"] = Hero(EPlayerAttributeType.Level, _level);
        player["Prestige"] = Hero(EPlayerAttributeType.Prestige, _prestige);
        player["HealthMax"] = HealthMaxNow;
        player["Health"] = HealthMaxNow;
        player["HealthRegen"] = _regen;
        for (var n = 0; n < _counters.Length; n++) player[$"Custom_{n}"] = _counters[n];

        var state = new JObject
        {
            ["t"] = 0, ["seq"] = 0, ["source"] = "export", ["app_state"] = page + "State",
            ["run"] = new JObject
            {
                ["day"] = _day, ["hour"] = page == "Choice" ? _hour - 1 : _hour, ["victories"] = _wins, ["losses"] = _losses,
                ["play_mode"] = "Unranked", ["game_mode_id"] = null,
            },
            ["state"] = new JObject
            {
                ["name"] = page, ["encounter_id"] = encounter?.ToString(),
                ["reroll_cost"] = decision.Kind == "shop" && decision.Source is { } m && _data.MerchantsById.TryGetValue(m, out var merchant)
                    ? RerollPrice(merchant.RerollCost + ctx.RerollsDone * merchant.RerollIncrease) : null,
                ["rerolls_remaining"] = decision.Kind == "shop" && decision.Source is { } m2 && _data.MerchantsById.TryGetValue(m2, out var merchant2)
                    ? merchant2.RerollsAllowed - ctx.RerollsDone : null,
                ["selection"] = selection,
            },
            ["player"] = new JObject { ["hero"] = _config.Hero, ["attributes"] = player },
            ["opponent"] = new JObject { ["hero"] = "Common", ["attributes"] = new JObject() },
            ["cards"] = cards,
        };
        return (state, null);
    }

    private string Name(Guid id) => _data.Cards.TryGetValue(id, out var meta) ? meta.Name
        : _data.EncounterRows.TryGetValue(id, out var row) ? (string?)row["InternalName"] ?? "?"
        : _data.MerchantsById.TryGetValue(id, out var merchant) ? merchant.Name : "?";

    /// <summary>The live memory for an exported decision: the run's own target, Phi, Fates and skill order, and the
    /// encounter context the export kept.</summary>
    internal LiveMemory ExportMemory(LiveExportContext ctx) => new()
    {
        Seed = 1, Day = _day, Target = _target.ToList(), TargetOrder = _targetOrder.ToList(),
        Potential = Potential, PotentialKnown = true, PotentialWon = PotentialWins.Won, PotentialFights = PotentialWins.Fights, FatesUsed = _fatesUsed,
        Skills = _skills.Select(h => ExportId(h, "skl")).ToList(),
        BoardOrder = _board.Select(h => ExportId(h, "itm")).ToList(),
        StashOrder = _stash.Select(h => ExportId(h, "itm")).ToList(),
        Placed = PlacedLayout() is { } pl ? pl.Select(p => (ExportId(p.Held, "itm"), p.Socket)).ToList() : null,
        BoughtThisVisit = _boughtThisVisit.Select(h => ExportId(h, h.Card.Type == "Skill" ? "skl" : "itm")).ToList(),
        Encounter = ctx.Encounter, LevelUp = ctx.LevelUp, Monster = ctx.Monster, Steps = ctx.Steps.ToList(),
    };

    /// <summary>For the Phi check: which boards of the sparring pool this day's Strength() fought.</summary>
    internal List<int>? SparringIndices(int day)
        => _sparringDay == day && SparringPool is { } pool ? _sparring.Select(b => pool.Boards.IndexOf(b)).ToList() : null;

    internal int SparringDay => _sparringDay;
    internal List<GhostPool.Board> SparringBoards => _sparring;
    internal JObject ExportToday => _today;
    internal int ExportDay => _day;
    internal IReadOnlyList<Held> ExportBoard => _board;
}
