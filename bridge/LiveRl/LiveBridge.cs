using System.Reflection;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.LiveRl;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>One option of a live decision and what doing it takes in the live game.</summary>
public sealed record LiveChoice(string Label, string Op, LiveCard? Card = null, Held? Held = null, Offer? Offer = null);

/// <summary>
/// A live page as the simulator's decision. Kind is one of EnvServer.DecisionKinds when the policy decides
/// (Decision, Choices: one per option, the live command behind it), or what the driver does without the policy:
/// "pvp" (lay the board out, compute Phi, take the PvP), "fight" (lay out, take the only fight), "auto" (Commands),
/// "wait" (nothing to decide: a fight, a screen in between), "unmapped" (a page the simulator never puts to the
/// policy; Commands hold the fallback).
/// </summary>
public sealed class LiveDecision
{
    public string Kind = "wait";
    public Decision? Decision;
    public readonly List<LiveChoice> Choices = new();
    public readonly List<JObject> Commands = new();
    public string Reason = "";
}

/// <summary>A policy that is never asked: the bridge only builds decisions, it never plays them out.</summary>
internal sealed class NoQuestions : IRunPolicy
{
    public static readonly NoQuestions Instance = new();
    public int Choose(RunSimulator run, Decision decision) => throw new InvalidOperationException($"bridge asked a {decision.Kind}");
}

/// <summary>
/// The live bridge: a live snapshot (plus LiveMemory) loaded into the run's own fields, the decision the run
/// would put to the policy there, built with the run's own option builders (EncounterOptions, ShopOptions,
/// OfferDecision, PedestalEligible...) and encoded by env-server's Encoder; and the automatic moves the run makes
/// (Acquire's placement and selling for room, BeforeFight's Rebalance, Arrange's layout), as plugin commands.
/// </summary>
public sealed partial class RunSimulator
{
    /// <summary>The live card behind each held card the bridge loaded.</summary>
    internal readonly Dictionary<Held, LiveCard> LiveCards = new(ReferenceEqualityComparer.Instance);
    /// <summary>What the load could not map (unknown ids...), for the driver's log.</summary>
    internal readonly List<string> LiveNotes = new();
    /// <summary>The live attribute corrections the load solved per held card (Held.Deltas) and for the hero.</summary>
    internal readonly Dictionary<string, int> LiveHeroAuras = new();

    internal static RunSimulator FromLive(LiveWorld world, LiveSnapshot s, LiveMemory m, bool solve = true)
    {
        // Seeded by the run's seed and the day: the day's target draw and sparring partners are fixed per day.
        var sim = world.NewRun(unchecked(m.Seed * 7919 + Math.Max(1, s.Day) * 104729));
        sim.Policy = NoQuestions.Instance;
        sim.LoadLive(s, m, solve);
        return sim;
    }

    private void LoadLive(LiveSnapshot s, LiveMemory m, bool solve)
    {
        _today = new JObject
        {
            ["day"] = s.Day, ["bought"] = new JArray(), ["gained"] = new JArray(), ["choices"] = new JArray(),
            ["offersSeen"] = 0, ["rerolls"] = 0, ["levelUps"] = 0, ["sold"] = new JArray(), ["lost"] = new JArray(),
        };
        _day = Math.Max(1, s.Day);
        // Live hours count the encounters chosen today (0-5); the run's hour is 1-6 from the hour's first decision.
        // On the Choice page the hour's encounter is not chosen yet; on every page after it the live hour has moved on.
        _hour = s.Page == "Choice" ? s.Hour + 1 : s.Hour;
        (_wins, _losses) = (s.Victories, s.Losses);
        _level = Math.Max(1, s.Attr("Level", 1));
        _xp = s.Attr("Experience");
        _gold = s.Attr("Gold");
        _income = s.Attr("Income");
        _healthMax = s.Attr("HealthMax", _config.StartingHealth);
        _regen = s.Attr("HealthRegen");
        _prestige = s.Attr("Prestige", _data.PrestigeInitial);
        for (var n = 0; n < _counters.Length; n++) _counters[n] = s.Attr($"Custom_{n}");

        Held? Hold(LiveCard c)
        {
            if (!_data.Cards.TryGetValue(c.Template, out var meta))
            {
                LiveNotes.Add($"unknown card {c.Name} {c.Template}");
                return null;
            }
            var held = new Held { Card = meta, Tier = c.Tier, Enchantment = string.IsNullOrEmpty(c.Enchant) ? null : c.Enchant };
            if (meta.Type == "Item" && ((c.Attribute("Tiny") ?? 0) > 0 || (meta.Size is "Medium" or "Large" && c.Cells < meta.Cells)))
                held.Deltas[ECardAttributeType.Tiny] = 1;
            LiveCards[held] = c;
            return held;
        }
        foreach (var c in s.Board.OrderBy(c => m.BoardOrder.IndexOf(c.Id) is var i and >= 0 ? i : int.MaxValue)) if (Hold(c) is { } h) _board.Add(h);
        foreach (var c in s.Stash.OrderBy(c => m.StashOrder.IndexOf(c.Id) is var i and >= 0 ? i : int.MaxValue)) if (Hold(c) is { } h) _stash.Add(h);
        // Skills in the order they came (the encoding keeps the first 12).
        foreach (var c in s.Skills.OrderBy(c => m.Skills.IndexOf(c.Id) is var i and >= 0 ? i : int.MaxValue))
        {
            if (Hold(c) is { } h) _skills.Add(h);
            if (!m.Skills.Contains(c.Id)) m.Skills.Add(c.Id);
        }
        m.Skills.RemoveAll(id => s.Skills.All(c => c.Id != id));
        foreach (var c in s.SocketEffects)
            if (_data.SocketEffects.TryGetValue(c.Template, out var effect) && c.Socket is >= 0 and < SocketBoard.Count)
                _sockets.Sockets[c.Socket.Value] = new SocketBoard.Effect(effect, c.Tier, _data.MusicNotes.TryGetValue(effect.Id, out var note) ? note : null);
            else LiveNotes.Add($"unknown socket effect {c.Name}");

        // Run memory: Fates, Phi, the target board (drawn at the run's start, redrawn each new day as Run() does).
        _fatesUsed = m.FatesUsed || (s.EncounterId is { } enc && enc == _data.FatesEncounter);
        Potential = m.Potential;
        PotentialWins = (m.PotentialWon, m.PotentialFights);
        if (m.Target is null)
        {
            Retarget(initial: true);
            if (_day > 1) Retarget(initial: false);
        }
        else
        {
            _target = m.Target.ToHashSet();
            _targetOrder = m.TargetOrder?.ToList() ?? new List<Guid>();
            if (_day > m.Day) Retarget(initial: false);
        }
        m.Day = Math.Max(m.Day, _day);
        m.Target = _target.ToList();
        m.TargetOrder = _targetOrder.ToList();
        m.FatesUsed = _fatesUsed;
        _merchantPage = s.Page == "Encounter" && s.EncounterId is { } merchantId && _data.MerchantsById.TryGetValue(merchantId, out var merchant) ? merchant : null;
        if (_merchantPage is not null)
            foreach (var held in _board.Concat(_stash).Concat(_skills))
                if (m.BoughtThisVisit.Contains(LiveCards[held].Id)) _boughtThisVisit.Add(held);
        if (m.Placed is { Count: > 0 } savedPlaced)
        {
            var byId = _board.Where(LiveCards.ContainsKey).ToDictionary(h => LiveCards[h].Id, h => h);
            var restored = new List<(Held Held, int Socket)>();
            foreach (var (id, socket) in savedPlaced)
                if (byId.TryGetValue(id, out var h)) restored.Add((h, socket));
            if (restored.Count == _board.Count && restored.Count == savedPlaced.Count) _placed = restored;
        }
        RememberHeldOrder(m);
        if (solve) SolveLive(s);
        // A run joined after day 1 with no PvP seen: Phi as Begin() starts it, the board's strength now (exp-099).
        if (!m.PotentialKnown && _day > 1 && solve)
        {
            InstallTransforms();
            (Potential, PotentialWins) = (Strength(), _strengthWins);
            (m.Potential, m.PotentialWon, m.PotentialFights, m.PotentialKnown) = (Potential, PotentialWins.Won, PotentialWins.Fights, true);
        }
    }

    // ---------- live attributes -> Held.Deltas, hero bases ----------

    /// <summary>Live values that are fight state or a price the run does not keep (RealFight.Runtime and BuyPrice).</summary>
    private static readonly HashSet<string> LiveRuntime = new() { "Ammo", "Cooldown", "Haste", "Slow", "Freeze", "Charge", "Flying", "BuyPrice" };
    private static readonly EPlayerAttributeType[] HeroBases =
        { EPlayerAttributeType.Gold, EPlayerAttributeType.Income, EPlayerAttributeType.Experience, EPlayerAttributeType.Level, EPlayerAttributeType.Prestige };

    /// <summary>
    /// A live card's numbers carry everything: the template at its tier, the run's permanent gains (Held.Deltas)
    /// and the auras of the cards around it. The simulator keeps only the first two and folds the auras itself, so
    /// the gains are solved the way real-fight solves them: fold the auras on the board as it stands live, move the
    /// gain by what is left over, repeat until nothing moves. CooldownMax is the reduced cooldown live, so it solves
    /// for the printed one; prices are compared without their own value auras (the snapshot leaves those out). The
    /// hero's gold, income, experience, level and prestige include its side's auras (Ring King Gauntlets' income),
    /// so the run gets the base that the auras bring to the live value.
    /// </summary>
    private static readonly bool Trace = Environment.GetEnvironmentVariable("LIVE_TRACE") == "1";

    /// <summary>
    /// Attributes a card's own aura computes from what the run does not hold the way live does: its value (Cove: Shield
    /// equal to its value times 2; the run's card carries only its gained value, live the whole) or a count of cards
    /// (Elemental Depth Charge: +Multicast for each other Aquatic item; Shell Necklace). Live numbers there are not
    /// gains; the solve leaves them. (Current ammo, which Shuriken's and Dive Weights' Multicast follow, is set from
    /// the snapshot instead: InspectionSide.)
    /// </summary>
    private static HashSet<ECardAttributeType> Computed(Held held)
    {
        var found = new HashSet<ECardAttributeType>();
        if (!LiveRl.LiveWorld.CardRows.TryGetValue(held.Card.Id, out var row)) return found;
        var auras = ((row["Auras"] as JObject)?.Properties().Select(p => p.Value) ?? Enumerable.Empty<JToken>())
            .Concat(held.Enchantment is { } e && J.At(row, "Enchantments", e, "Auras") is JObject extra ? extra.Properties().Select(p => p.Value) : Enumerable.Empty<JToken>());
        foreach (var aura in auras.OfType<JObject>())
        {
            var action = aura["Action"] as JObject;
            if ((string?)action?["$type"] != "TAuraActionCardModifyAttribute" || (string?)J.At(action, "Target", "$type") != "TTargetCardSelf"
                || !Enum.TryParse<ECardAttributeType>((string?)action!["AttributeType"], out var type)) continue;
            var value = action["Value"] as JObject;
            var kind = (string?)value?["$type"];
            var reads = (string?)value?["AttributeType"];
            if (kind == "TReferenceValueCardCount" || (kind == "TReferenceValueCardAttribute" && reads is "SellPrice" or "BuyPrice"))
                found.Add(type);
        }
        return found;
    }

    private void SolveLive(LiveSnapshot s)
    {
        var boardAt = _board.ToDictionary(h => h, h => LiveCards[h].Socket ?? 0);
        var stashAt = _stash.ToDictionary(h => h, h => LiveCards[h].Socket ?? 0);
        // Prices first, folds aside: the run sells a card for its listed price plus what the run added (SellValue),
        // and auras read that value (Cove: Shield equal to its value).
        foreach (var held in _board.Concat(_stash).Concat(_skills))
            if (LiveCards.TryGetValue(held, out var live) && live.Attribute("SellPrice") is { } sell
                && sell - _data.SellPrice(held.Card, held.Tier) - MerchantPremium(held) is var gain and not 0)
                held.Deltas[ECardAttributeType.SellPrice] = gain;
        // Secant steps: a gain under a multiplying aura (Obsidian doubles damage) moves the live value by more than
        // itself, and a plain step would swing between two answers for ever.
        var last = new Dictionary<(Held, ECardAttributeType), (int Delta, int Derived)>();
        int Step(Held held, ECardAttributeType type, int real, int derived)
        {
            var delta = held.Deltas.GetValueOrDefault(type);
            var step = real - derived;
            if (last.TryGetValue((held, type), out var prev) && prev.Delta != delta)
            {
                var slope = (derived - prev.Derived) / (double)(delta - prev.Delta);
                if (slope > 0.05) step = (int)Math.Round((real - derived) / slope);
                if (step == 0) step = Math.Sign(real - derived);
            }
            last[(held, type)] = (delta, derived);
            return step;
        }
        for (var pass = 0; pass < 32; pass++)
        {
            var (side, cards) = InspectionSide(boardAt, stashAt);
            var moved = false;
            foreach (var (card, held) in cards)
            {
                if (!LiveCards.TryGetValue(held, out var live)) continue;
                if (pass == 0)
                    foreach (var tag in live.Tags)
                        if (Enum.TryParse<ECardTag>(tag, out var t) && !card.BaseTags.Contains(t)) held.Tags.Add(t);
                var computed = Computed(held);
                foreach (var property in live.Attributes.Properties())
                {
                    if (LiveRuntime.Contains(property.Name) || property.Name is "CooldownMax" or "SellPrice" || property.Value.Type != JTokenType.Integer
                        || !Enum.TryParse<ECardAttributeType>(property.Name, out var type) || computed.Contains(type)) continue;
                    var real = (int)property.Value;
                    var derived = card.GetAttributeValue(type) ?? 0;
                    if (real == derived) continue;
                    if (type == ECardAttributeType.Multicast && Math.Max(1, real) == Math.Max(1, derived)) continue;
                    held.Deltas[type] = held.Deltas.GetValueOrDefault(type) + Step(held, type, real, derived);
                    if (Trace) Console.Error.WriteLine($"pass {pass}: {held.Card.Name} {type} live {real} derived {derived} -> delta {held.Deltas[type]}");
                    moved = true;
                }
            }
            foreach (var type in HeroBases)
            {
                if (!s.Player.TryGetValue(type.ToString(), out var real)) continue;
                var aura = side.AuraExtra.GetValueOrDefault(type);
                var derived = side.Extra.GetValueOrDefault(type) + aura;
                LiveHeroAuras[type.ToString()] = aura;
                if (derived == real) continue;
                var base_ = real - aura;
                switch (type)
                {
                    case EPlayerAttributeType.Gold: _gold = base_; break;
                    case EPlayerAttributeType.Income: _income = base_; break;
                    case EPlayerAttributeType.Experience: _xp = base_; break;
                    case EPlayerAttributeType.Level: _level = Math.Max(1, base_); break;
                    case EPlayerAttributeType.Prestige: _prestige = base_; break;
                }
                moved = true;
            }
            if (moved) continue;
            // The cooldown last, once the reductions it is reduced by have settled.
            foreach (var (card, held) in cards)
                if (LiveCards.TryGetValue(held, out var live) && live.Attribute("CooldownMax") is { } wanted && wanted > 0)
                {
                    var resolved = CombatEngine.EffectiveCooldown(card, 50);
                    if (Math.Abs(wanted - resolved) <= 1) continue;  // the server reduces in floating point and lands 1 ms low
                    held.Deltas[ECardAttributeType.CooldownMax] = held.Deltas.GetValueOrDefault(ECardAttributeType.CooldownMax)
                                                                  + Step(held, ECardAttributeType.CooldownMax, wanted, resolved);
                    moved = true;
                }
            if (!moved) break;
        }
        foreach (var held in _board.Concat(_stash).Concat(_skills))
            foreach (var key in held.Deltas.Where(p => p.Value == 0).Select(p => p.Key).ToList()) held.Deltas.Remove(key);
    }

    /// <summary>Debugging the solve: fold the auras with the given Deltas (live card id -> attribute -> delta).</summary>
    internal JObject LiveFold(JObject deltas)
    {
        foreach (var (held, live) in LiveCards)
            if (deltas[live.Id] is JObject d)
            {
                held.Deltas.Clear();
                foreach (var p in d.Properties()) held.Deltas[Enum.Parse<ECardAttributeType>(p.Name)] = (int)p.Value;
            }
        var (_, cards) = InspectionSide(_board.ToDictionary(h => h, h => LiveCards[h].Socket ?? 0), _stash.ToDictionary(h => h, h => LiveCards[h].Socket ?? 0));
        var result = new JObject();
        foreach (var (card, held) in cards)
            result[LiveCards[held].Id] = new JObject(card.KnownAttributes.Concat(card.AuraAttributes.Keys).Distinct().OrderBy(t => (int)t)
                .Select(t => new JProperty(t.ToString(), card.GetAttributeValue(t))));
        return result;
    }

    /// <summary>RunSide() with the board and stash where they are (live, or as the export put them), auras folded.</summary>
    internal (Combatant Side, List<(CardInstance Card, Held Held)> Cards) InspectionSide(
        IReadOnlyDictionary<Held, int> boardAt, IReadOnlyDictionary<Held, int> stashAt)
    {
        var side = new Combatant
        {
            CombatantId = ECombatantId.Player, Label = "player",
            Hero = Enum.TryParse<EHero>(_config.Hero, out var hero) ? hero : EHero.Common,
            HealthMax = _healthMax, Health = _healthMax, Regen = _regen,
        };
        side.Extra[EPlayerAttributeType.Gold] = _gold;
        side.Extra[EPlayerAttributeType.Income] = _income;
        side.Extra[EPlayerAttributeType.Experience] = _xp;
        side.Extra[EPlayerAttributeType.Level] = _level;
        side.Extra[EPlayerAttributeType.Prestige] = _prestige;
        SetCounters(side);
        var cards = new List<(CardInstance, Held)>();
        // Left to right: the fold is not quite independent of the order cards are added in (a reference to another
        // attribute reads what the auras folded so far), and live only shows where cards are, not how they came.
        // Live, a card's ammo between fights is what the last fight left (Shuriken spends it all); auras that read it
        // (Multicast equal to ammo) show that. Fights start full either way.
        CardInstance? WithAmmo(CardInstance? card, Held held)
        {
            if (card is not null && card.HasAmmoAttribute && LiveCards.TryGetValue(held, out var live) && live.Attribute("Ammo") is { } ammo)
                card.Ammo = ammo;
            return card;
        }
        foreach (var held in _board.Where(boardAt.ContainsKey).OrderBy(h => boardAt[h]))
            if (boardAt.TryGetValue(held, out var socket) && WithAmmo(Instance(held, socket, side, EInventorySection.Hand), held) is { } card)
            {
                side.HandInventory.AddItem(card, (EContainerSocketId)socket, true);
                cards.Add((card, held));
            }
        foreach (var held in _stash.Where(stashAt.ContainsKey).OrderBy(h => stashAt[h]))
            if (stashAt.TryGetValue(held, out var socket) && WithAmmo(Instance(held, socket, side, EInventorySection.Stash), held) is { } card)
            {
                side.StashInventory.AddItem(card, (EContainerSocketId)socket, true);
                cards.Add((card, held));
            }
        foreach (var (socket, effect) in _sockets.All)
            if (_repo.SocketEffects.TryGetValue(effect.Card.Id, out var template))
                side.AddSocketEffect(new CardInstance(template, RunData.ToTier(effect.Tier), null, (EContainerSocketId)socket),
                                     (EContainerSocketId)socket);
        var slot = 0;
        foreach (var held in _skills)
            if (Instance(held, Math.Min(slot++, 9), side, EInventorySection.Hand) is { } card)
            {
                side.Skills.Add(card);
                cards.Add((card, held));
            }
        var nobody = new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = 1, Health = 1 };
        // The run phase's fold (as Fire() runs it): stash cards fold too, each aura where its ActiveIn lets it work. Live
        // shows a stash Shell Necklace's "Shield for each Aquatic item" (HandAndStash) though it is not fighting.
        var engine = new CombatEngine(new RunContext { Day = (uint)_day, Player = side, Opponent = nobody }, _rules with { RunPhase = true });
        engine.FoldAurasForInspection();
        return (side, cards);
    }

    /// <summary>What the load made of the snapshot (for checking against the plugin's raw values and for the log).</summary>
    internal JObject LiveDerived()
    {
        var at = Placement().ToDictionary(p => p.Held, p => p.Socket);
        JObject Card(Held h) => new()
        {
            ["id"] = LiveCards.TryGetValue(h, out var live) ? live.Id : null, ["name"] = h.Card.Name, ["tier"] = h.Tier,
            ["enchantment"] = h.Enchantment, ["live_socket"] = live?.Socket, ["socket"] = at.TryGetValue(h, out var s) ? s : null,
            ["deltas"] = new JObject(h.Deltas.OrderBy(p => (int)p.Key).Select(p => new JProperty(p.Key.ToString(), p.Value))),
            ["tags"] = new JArray(h.Tags.Select(t => t.ToString())),
            // The rule's own valuation (Score: real boards' holding rate around the day, the target board, tier) and the
            // listed sell price without the run's gains, for checking what the policy sells.
            ["score"] = Math.Round(Score(h), 4), ["table_sell"] = _data.SellPrice(h.Card, h.Tier), ["sell"] = SellValue(h),
            ["in_target"] = _target.Contains(h.Card.Id),
        };
        return new JObject
        {
            ["day"] = _day, ["hour"] = _hour, ["gold"] = _gold, ["level"] = _level, ["xp"] = _xp, ["income"] = _income,
            ["health_max"] = _healthMax, ["regen"] = _regen, ["prestige"] = _prestige, ["wins"] = _wins, ["losses"] = _losses,
            ["potential"] = Potential, ["fates_used"] = _fatesUsed, ["cells"] = _board.Sum(h => h.Cells),
            ["capacity"] = _config.BoardCellsAt(_level), ["hero_auras"] = JObject.FromObject(LiveHeroAuras),
            ["board"] = new JArray(_board.Select(Card)), ["stash"] = new JArray(_stash.Select(Card)), ["skills"] = new JArray(_skills.Select(Card)),
            ["target"] = new JArray(_targetOrder.Select(id => _data.Cards.TryGetValue(id, out var m) ? m.Name : id.ToString())),
        };
    }

    // ---------- the decision ----------

    private static HashSet<Guid>? _levelUpIds;

    private HashSet<Guid> LevelUpIds => _levelUpIds ??= _data.LevelUpRewards.Values
        .SelectMany(q => q.SelectTokens("Groups[*].Filters[*].Ids[*]").Select(t => Guid.TryParse((string?)t, out var g) ? g : Guid.Empty))
        .Where(g => g != Guid.Empty).ToHashSet();

    internal LiveDecision LiveDecide(LiveSnapshot s, LiveMemory m)
    {
        var d = new LiveDecision();
        var sel = s.Selection;
        bool Is(LiveCard c, params string[] types) => types.Contains(c.Type);
        JObject Cmd(string op, string? id = null) => id is null ? new JObject { ["op"] = op } : new JObject { ["op"] = op, ["id"] = id };
        void Auto(string reason, params JObject[] commands)
        {
            d.Kind = "auto";
            d.Reason = reason;
            d.Commands.AddRange(commands);
        }
        switch (s.Page)
        {
            case "Choice" when sel.Any(c => Is(c, "PvpEncounter")):
                d.Kind = "pvp";
                d.Commands.Add(Cmd("select_encounter", sel.First(c => Is(c, "PvpEncounter")).Id));
                return d;
            case "Choice" when sel.Any(c => Is(c, "CombatEncounter")):
                return Monster(d, sel.Where(c => Is(c, "CombatEncounter")).ToList());
            case "Choice" when sel.Count > 0:
                return EncounterChoice(d, sel.Where(c => Is(c, "EventEncounter", "PedestalEncounter", "EncounterStep")).ToList());
            case "Encounter" when s.EncounterId is { } merchantId && _data.MerchantsById.TryGetValue(merchantId, out var merchant)
                                  && sel.All(c => Is(c, "Item", "Skill")):
                return Shop(d, s, m, merchant, sel);
            case "Encounter" or "LevelUp" or "Loot" when sel.Count == 0:
                Auto("nothing on offer", Cmd("exit"));
                return d;
            // The level-up offers (a reward's own pages show its steps or cards; a second level-up shows offers again).
            case "LevelUp" when sel.Any(c => LevelUpIds.Contains(c.Template)) && sel.All(c => Is(c, "EventEncounter", "EncounterStep", "PedestalEncounter")):
                d.Kind = "levelup";
                d.Decision = new Decision("levelup", sel.Select(c => new DecisionOption("levelup", Encounter: c.Template)).ToList());
                d.Choices.AddRange(sel.Select(c => new LiveChoice($"levelup {c.Name}", "select_encounter", c)));
                return d;
            // Mixed Item/Skill + a single "Nevermind" back-step (e.g. [Likit] Test New Treats): offer the cards so the
            // policy can buy one when affordable, and map `pass` to clicking Nevermind (returning to the parent event
            // menu instead of exiting the encounter empty-handed).
            case "Encounter" or "LevelUp" when sel.Any(c => Is(c, "Item", "Skill"))
                                               && sel.Count(c => Is(c, "EncounterStep")) == 1
                                               && sel.First(c => Is(c, "EncounterStep")).Name.Contains("Nevermind", StringComparison.OrdinalIgnoreCase):
                return Offers(d, s, m, "event_offer", sel.Where(c => Is(c, "Item", "Skill")).ToList(),
                              backStep: sel.First(c => Is(c, "EncounterStep")));
            case "Encounter" or "LevelUp" when sel.Any(c => Is(c, "EncounterStep")):
                return EventSteps(d, s, m, sel.Where(c => Is(c, "EncounterStep")).ToList());
            case "Encounter" or "LevelUp" when sel.Any(c => Is(c, "Item", "Skill")):
                return Offers(d, s, m, "event_offer", sel.Where(c => Is(c, "Item", "Skill")).ToList());
            case "Loot" when sel.Any(c => Is(c, "Item", "Skill")):
                return Offers(d, s, m, "loot", sel.Where(c => Is(c, "Item", "Skill")).ToList());
            case "Encounter" or "Loot" when sel.Count == 1 && Is(sel[0], "CombatEncounter"):
                d.Kind = "fight";
                d.Reason = $"the only option is a fight ({sel[0].Name})";
                d.Commands.Add(Cmd("select_encounter", sel[0].Id));
                return d;
            case "Encounter" when sel.All(c => Is(c, "CombatEncounter")):
                return Monster(d, sel);
            case "Loot" when sel.Count == 1:
                Auto($"loot step {sel[0].Name}", Cmd("select_encounter", sel[0].Id));
                return d;
            case "Pedestal" when s.EncounterId is { } pedestal && _data.EncounterRows.TryGetValue(pedestal, out var row):
                var left = PedestalEligible(row).OrderByDescending(h => Score(h)).ToList();
                if (left.Count == 0) Auto("no eligible item", Cmd("exit"));
                else if (left.Count == 1) Auto($"one eligible item ({left[0].Card.Name})", Cmd("pedestal", LiveCards[left[0]].Id));
                else
                {
                    d.Kind = "target";
                    d.Decision = new Decision("target", left.Select(h => new DecisionOption("target", h.Card.Id, h.Tier)).ToList());
                    d.Choices.AddRange(left.Select(h => new LiveChoice($"target {h.Card.Name} {h.Tier}", "pedestal", Held: h)));
                }
                return d;
            case "Encounter" or "LevelUp" when sel.Count > 0:
                // Encounters the simulator's events never deal (Fate's Crossroads' pedestals, Aerodrome's Form): take the first.
                d.Kind = "unmapped";
                d.Reason = $"{s.Page} offering {string.Join(", ", sel.Select(c => $"{c.Type} {c.Name}"))}";
                d.Commands.Add(Cmd("select_encounter", sel[0].Id));
                return d;
        }
        d.Reason = $"page {s.Page}";
        return d;
    }

    private LiveDecision Monster(LiveDecision d, List<LiveCard> combats)
    {
        d.Kind = "monster";
        var options = new List<DecisionOption>();
        foreach (var c in combats)
        {
            if (_data.CombatsById.TryGetValue(c.Template, out var combat))
                options.Add(new DecisionOption("monster", Tier: combat.Tier, Price: combat.Gold, Encounter: combat.Id));
            else
            {
                LiveNotes.Add($"unknown monster {c.Name} {c.Template}");
                options.Add(new DecisionOption("monster", Tier: c.Tier, Encounter: c.Template));
            }
            d.Choices.Add(new LiveChoice($"monster {c.Name} {c.Tier}", "select_encounter", c));
        }
        d.Decision = new Decision("monster", options);
        return d;
    }

    private LiveDecision EncounterChoice(LiveDecision d, List<LiveCard> encounters)
    {
        var options = new List<Option>();
        var cards = new List<LiveCard>();
        foreach (var c in encounters)
        {
            if (_data.MerchantsById.TryGetValue(c.Template, out var merchant)) options.Add(new Option(c.Template, "merchant", merchant, null));
            else if (_data.EncounterRows.TryGetValue(c.Template, out var row))
            {
                var meta = RunData.MetaOf(row);
                options.Add(new Option(c.Template, meta.Type == "Pedestal" ? "pedestal" : "event", null, meta));
            }
            else
            {
                LiveNotes.Add($"unknown encounter {c.Name} {c.Template}");
                continue;
            }
            cards.Add(c);
        }
        d.Kind = "encounter";
        d.Decision = new Decision("encounter", EncounterOptions(options));
        d.Choices.AddRange(options.Select((o, i) => new LiveChoice($"{o.Kind} {cards[i].Name}", "select_encounter", cards[i])));
        d.Choices.AddRange(_board.Concat(_stash).Select(h => new LiveChoice($"sell {h.Card.Name} {h.Tier}", "sell", Held: h)));
        return d;
    }

    private (List<Offer> Offers, List<LiveCard> Cards) LiveOffers(List<LiveCard> cards, LiveMemory m)
    {
        var offers = new List<Offer>();
        var shown = new List<LiveCard>();
        foreach (var c in cards)
        {
            if (m.Refused.Contains(c.Id)) continue;
            if (!_data.Cards.TryGetValue(c.Template, out var meta))
            {
                LiveNotes.Add($"unknown offer {c.Name} {c.Template}");
                continue;
            }
            var isTiny = meta.Type == "Item" && ((c.Attribute("Tiny") ?? 0) > 0 || (meta.Size is "Medium" or "Large" && c.Cells < meta.Cells));
            offers.Add(new Offer(meta, c.Tier, c.Attribute("BuyPrice") ?? _data.BuyPrice(meta, c.Tier),
                                 string.IsNullOrEmpty(c.Enchant) ? null : c.Enchant) { Tiny = isTiny });
            shown.Add(c);
        }
        return (offers, shown);
    }

    private LiveChoice Take(string verb, Offer offer, LiveCard card)
        => new($"{verb} {offer.Card.Name} {offer.Tier}{(offer.Enchantment is null ? "" : " " + offer.Enchantment)} {offer.Price}g",
               offer.Card.Type == "Skill" ? "select_skill" : "acquire", card, Offer: offer);

    private LiveDecision Shop(LiveDecision d, LiveSnapshot s, LiveMemory m, RunData.Merchant merchant, List<LiveCard> shelf)
    {
        var (offers, cards) = LiveOffers(shelf, m);
        var options = ShopOptions(offers, s.RerollsRemaining ?? 0, s.RerollCost ?? int.MaxValue, out _);
        _window = offers.Where(o => o.Price > _gold || !Fits(o.Card, o.Tier, o.Cells)).ToList();  // the shelf the gold does not reach (RunObservation.Window)
        d.Kind = "shop";
        d.Decision = new Decision("shop", options, merchant.Id);
        for (var i = 0; i < offers.Count; i++)
            if (offers[i].Price <= _gold && Fits(offers[i].Card, offers[i].Tier, offers[i].Cells)) d.Choices.Add(Take("buy", offers[i], cards[i]));
        foreach (var o in options.Skip(d.Choices.Count))
            if (o.Kind == "reroll") d.Choices.Add(new LiveChoice($"reroll {o.Price}g", "reroll"));
        d.Choices.AddRange(_board.Concat(_stash).Select(h => new LiveChoice($"sell {h.Card.Name} {h.Tier}", "sell", Held: h)));
        d.Choices.Add(new LiveChoice("leave", "exit"));
        return d;
    }

    /// <summary>
    /// Whether the cards or steps on the page are free and how many can be taken: the rules of what dealt them, as
    /// EventChoice reads them. That is the most recent chosen step that deals (its TActionGameDealCards'
    /// SelectionContextRules, free unless it says otherwise) or leads on (NextEncounterOnSelection), else the level-up
    /// reward being played, else the encounter the page shows.
    /// </summary>
    internal (bool Free, bool Multiple) LiveDealer(LiveSnapshot s, LiveMemory m)
    {
        static JObject? Deal(JObject? action) => action is null ? null
            : (string?)action["$type"] == "TActionGameDealCards" ? action
            : (string?)action["$type"] == "TActionAnd" ? ((action["Actions"] as JArray) ?? new JArray()).OfType<JObject>().Select(Deal).FirstOrDefault(a => a is not null)
            : null;
        static (bool, bool) Rules(JObject row)
            => ((bool?)J.At(row, "SelectionContext", "Rules", "SelectionIsFree") ?? false,
                (bool?)J.At(row, "SelectionContext", "Rules", "CanSelectMultiple") ?? false);
        var chain = m.Steps.AsEnumerable().Reverse().ToList();
        if (s.Page == "LevelUp" && m.LevelUp is { } reward) chain.Add(reward);
        foreach (var id in chain)
        {
            if (!_data.EncounterRows.TryGetValue(id, out var row)) continue;
            if (Abilities(row).Select(a => Deal(a["Action"] as JObject)).FirstOrDefault(a => a is not null) is { } deal)
                return ((bool?)J.At(deal, "SelectionContextRules", "SelectionIsFree") ?? true,
                        (bool?)J.At(deal, "SelectionContextRules", "CanSelectMultiple") ?? false);
            if (Guid.TryParse((string?)row["NextEncounterOnSelection"], out var next) && _data.EncounterRows.TryGetValue(next, out var nextRow))
                return Rules(nextRow);
            if (J.At(row, "SelectionContext", "SpawnContext") is JObject) return Rules(row);
        }
        var page = s.Page == "LevelUp" ? m.LevelUp : s.EncounterId ?? m.Encounter;
        return page is { } p && _data.EncounterRows.TryGetValue(p, out var shown) ? Rules(shown) : (false, false);
    }

    private LiveDecision EventSteps(LiveDecision d, LiveSnapshot s, LiveMemory m, List<LiveCard> steps)
    {
        var (free, _) = LiveDealer(s, m);
        var rows = steps.Select(c => (Card: c, Row: _data.EncounterRows.GetValueOrDefault(c.Template))).ToList();
        foreach (var (c, _) in rows.Where(r => r.Row is null)) LiveNotes.Add($"unknown step {c.Name} {c.Template}");
        var affordable = rows.Where(r => r.Row is not null && (free || StepCost(r.Row) <= _gold)).ToList();
        if (affordable.Count == 0)
        {
            d.Kind = "auto";
            d.Reason = "no step affordable";
            d.Commands.Add(new JObject { ["op"] = "exit" });
            return d;
        }
        d.Kind = "event_step";
        d.Decision = new Decision("event_step", affordable.Select(r => new DecisionOption(
            "step", Encounter: Guid.TryParse((string?)r.Row!["Id"], out var id) ? id : null, Price: free ? 0 : StepCost(r.Row))).ToList());
        d.Choices.AddRange(affordable.Select(r => new LiveChoice($"step {r.Card.Name}{(free ? "" : $" {StepCost(r.Row!)}g")}", "select_encounter", r.Card)));
        return d;
    }

    private LiveDecision Offers(LiveDecision d, LiveSnapshot s, LiveMemory m, string kind, List<LiveCard> shown, LiveCard? backStep = null)
    {
        var (offers, cards) = LiveOffers(shown, m);
        var free = kind == "loot" || LiveDealer(s, m).Free;
        var takeable = offers.Select((o, i) => (Offer: o, Card: cards[i])).Where(x => (free || x.Offer.Price <= _gold) && Fits(x.Offer.Card, x.Offer.Tier, x.Offer.Cells)).ToList();
        d.Kind = kind;
        d.Decision = OfferDecision(kind, takeable.Select(x => x.Offer).ToList(), free);
        d.Choices.AddRange(takeable.Select(x => Take("take", x.Offer with { Price = free ? 0 : x.Offer.Price }, x.Card)));
        d.Choices.Add(backStep is not null
            ? new LiveChoice($"pass ({backStep.Name})", "select_encounter", backStep)
            : new LiveChoice("pass", "exit"));
        return d;
    }

    private static readonly MethodInfo? SoldEntityMethod =
        typeof(EnvServer.Encoder).GetMethod("SoldEntity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? TargetEntitiesMethod =
        typeof(EnvServer.Encoder).GetMethod("TargetEntities", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? SoldLeftmostTargetMethod =
        typeof(RunSimulator).GetMethod("SoldLeftmostTarget", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? DecisionSoldProp = typeof(Decision).GetProperty("Sold");
    private static readonly PropertyInfo? DecisionTargetsProp = typeof(Decision).GetProperty("Targets");

    /// <summary>The record env-server would write for this decision (reward 0, not done), plus optional S=1 / OE=1 trailers.</summary>
    internal byte[] LiveRecord(EnvServer.Encoder encoder, Decision? decision, bool sellTargets = false, bool optEnt = false)
    {
        var obs = Observe();
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            encoder.Write(writer, obs, decision, 0, false, placement: Placement());
            if (sellTargets)
            {
                var sold = SoldEntityMethod is not null ? (int)SoldEntityMethod.Invoke(encoder, new object?[] { obs, decision })! : -1;
                for (var i = 0; i < EnvServer.E; i++) writer.Write((byte)(i == sold ? 1 : 0));
                var isSellRow = decision is not null && DecisionSoldProp?.GetValue(decision) is not null;
                writer.Write((byte)(isSellRow ? 1 : 0));
            }
            if (optEnt)
            {
                var map = TargetEntitiesMethod is not null
                    ? (sbyte[])TargetEntitiesMethod.Invoke(encoder, new object?[] { obs, decision })!
                    : Enumerable.Repeat((sbyte)-1, EnvServer.O).ToArray();
                for (var i = 0; i < EnvServer.O; i++) writer.Write(map[i]);
            }
        }
        return buffer.ToArray();
    }

    private (Held Sold, List<Held> Candidates, List<(Held Held, int Socket)> Placed)? LiveSellTargetCandidates(string soldId)
    {
        if (SoldLeftmostTargetMethod is null) return null;
        var sold = LiveCards.FirstOrDefault(kv => kv.Value.Id == soldId).Key;
        if (sold is null) return null;
        if (SoldLeftmostTargetMethod.Invoke(this, new object[] { sold }) is not JObject target) return null;
        var excludeSelf = (bool?)target["ExcludeSelf"] ?? false;
        // Order candidates by the live board's current left-to-right socket order (falling back to Arrange() if unset).
        var placed = _board.Where(LiveCards.ContainsKey)
            .Select(h => (Held: h, Socket: LiveCards[h].Socket ?? -1))
            .ToList();
        if (placed.Any(p => p.Socket < 0))
            placed = Arrange().OrderBy(p => p.Socket).ToList();
        else
            placed = placed.OrderBy(p => p.Socket).ToList();
        var candidates = placed.Select(p => p.Held)
            .Where(h => _repo.Items.ContainsKey(h.Card.Id) && !(excludeSelf && h == sold) && CardRules.Matches(target["Conditions"], h))
            .ToList();
        return candidates.Count >= 2 ? (sold, candidates, placed) : null;
    }

    /// <summary>When selling a card with a "leftmost item" on-sell buff (e.g. Cinders, Sharpening Stone, Extract),
    /// build the exact `--sell-targets` decision matching RunSimulator.AskSellTarget (option 0 = current leftmost).</summary>
    internal LiveDecision? LiveSellTargetDecide(string soldId)
    {
        if (LiveSellTargetCandidates(soldId) is not { } info) return null;
        var (sold, candidates, _) = info;
        var decision = new Decision("target", candidates.Select(h => new DecisionOption("target", h.Card.Id, h.Tier)).ToList());
        DecisionSoldProp?.SetValue(decision, sold);
        DecisionTargetsProp?.SetValue(decision, candidates);
        var d = new LiveDecision { Kind = "sell_target", Decision = decision };
        d.Choices.AddRange(candidates.Select((h, i) =>
            new LiveChoice($"sell_target {h.Card.Name} {h.Tier}{(i == 0 ? " (leftmost)" : "")}", "sell_target", Held: h)));
        return d;
    }

    /// <summary>Commands to move the chosen sell-target candidate to the leftmost occupied board socket (same shift
    /// semantics as RunSimulator.ArrangeForSale), then sell `soldId`.</summary>
    internal List<JObject> LiveSellTargetChoose(LiveMemory m, string soldId, int index)
    {
        var commands = new List<JObject>();
        if (index > 0 && LiveSellTargetCandidates(soldId) is { } info && index < info.Candidates.Count)
        {
            var (sold, candidates, placed) = info;
            var chosen = candidates[index];
            var start = placed.Min(p => p.Socket);
            var from = placed.First(p => p.Held == chosen).Socket;
            if (from > start)
            {
                var saleLayout = placed.ToDictionary(
                    p => p.Held,
                    p => p.Held == chosen ? start : p.Socket < from ? p.Socket + chosen.Cells : p.Socket);
                var plan = Plan(new List<Held>(), saleLayout, null);
                if (plan.Commands.Count > 0)
                {
                    commands.AddRange(plan.Commands);
                    LiveNotes.Add($"sell_target moved {chosen.Card.Name} {chosen.Tier} to socket {start} before selling {sold.Card.Name}");
                }
                else
                {
                    LiveNotes.Add($"sell_target could not move {chosen.Card.Name} (board locked); selling {sold.Card.Name} in place");
                }
            }
        }
        commands.Add(Command("sell", soldId));
        RememberHeldOrder(m);
        return commands;
    }

    // ---------- choosing: the live commands and the automatic moves ----------

    internal void LiveRemember(LiveSnapshot s, LiveMemory m, string op, string? id, LiveSnapshot after)
    {
        var card = s.Cards.FirstOrDefault(c => c.Id == id);
        var decision = LiveDecide(s, m);
        if (op == "select_encounter" && card is not null)
        {
            switch (decision.Kind)
            {
                case "encounter": m.StartEncounter(card.Template); break;
                case "monster": case "fight": m.StartEncounter(null, monster: card.Template); break;
                case "levelup": m.StartEncounter(null, levelup: card.Template); break;
                case "event_step" or "event_offer": m.Steps.Add(card.Template); break;
                case "pvp":
                    InstallTransforms();
                    (Potential, PotentialWins) = (Strength(), _strengthWins);
                    (m.Potential, m.PotentialWon, m.PotentialFights, m.PotentialKnown) =
                        (Potential, PotentialWins.Won, PotentialWins.Fights, true);
                    break;
            }
        }
        if (op is "acquire" or "select_skill" && card is not null && _merchantPage is not null)
        {
            // A merge keeps the old instance. Use the actual survivor in the post-response snapshot.
            var survivor = after.Cards.FirstOrDefault(c => c.Id == id && c.Owner == "player")
                ?? after.Cards.FirstOrDefault(c => c.Owner == "player" && c.Template == card.Template
                    && s.Cards.Any(old => old.Id == c.Id && old.Tier != c.Tier));
            if (survivor is not null && !m.BoughtThisVisit.Contains(survivor.Id)) m.BoughtThisVisit.Add(survivor.Id);
        }
    }

    private static JObject Command(string op, string? id = null, string? section = null, IEnumerable<int>? sockets = null)
    {
        var c = new JObject { ["op"] = op };
        if (id is not null) c["id"] = id;
        if (section is not null) c["section"] = section;
        if (sockets is not null) c["sockets"] = new JArray(sockets);
        return c;
    }

    /// <summary>What taking option `index` of the decision takes live, with the run's automatic moves; updates the memory.</summary>
    internal List<JObject> LiveChoose(LiveSnapshot s, LiveMemory m, LiveDecision d, int index)
    {
        var choice = d.Choices[index];
        var commands = new List<JObject>();
        switch (choice.Op)
        {
            case "select_encounter":
                var template = choice.Card!.Template;
                switch (d.Kind)
                {
                    case "encounter": m.StartEncounter(template); break;
                    case "monster":
                        commands.AddRange(LivePrefight(m, pvp: false));
                        m.StartEncounter(null, monster: template);
                        break;
                    case "levelup": m.StartEncounter(null, levelup: template); break;
                    case "event_step" or "event_offer": m.Steps.Add(template); break;
                }
                commands.Add(Command("select_encounter", choice.Card.Id));
                break;
            case "sell":
                commands.Add(Command("sell", LiveCards[choice.Held!].Id));
                break;
            case "select_skill":
                if (_merchantPage is not null)
                {
                    var existingSkill = _skills.FirstOrDefault(h => h.Card.Id == choice.Card!.Template);
                    var acquiredId = existingSkill is not null && LiveCards.TryGetValue(existingSkill, out var oldSkill)
                        ? oldSkill.Id : choice.Card!.Id;
                    if (!m.BoughtThisVisit.Contains(acquiredId)) m.BoughtThisVisit.Add(acquiredId);
                }
                if (!m.Skills.Contains(choice.Card!.Id)) m.Skills.Add(choice.Card.Id);
                commands.Add(Command("select_skill", choice.Card.Id));
                break;
            case "acquire":
                commands.AddRange(LiveAcquire(m, choice.Card!, choice.Offer!));
                break;
            case "pedestal":
                commands.Add(Command("pedestal", LiveCards[choice.Held!].Id));
                break;
            default:
                commands.Add(Command(choice.Op));
                break;
        }
        RememberHeldOrder(m);
        return commands;
    }

    private void RememberHeldOrder(LiveMemory m)
    {
        m.BoardOrder = _board.Where(LiveCards.ContainsKey).Select(h => LiveCards[h].Id).ToList();
        m.StashOrder = _stash.Where(LiveCards.ContainsKey).Select(h => LiveCards[h].Id).ToList();
        m.Placed = PlacedLayout() is { } pl && pl.All(p => LiveCards.ContainsKey(p.Held))
            ? pl.Select(p => (LiveCards[p.Held].Id, p.Socket)).ToList()
            : null;
    }

    /// <summary>Acquire as a policy's purchase does it (force: sell the weakest stash cards for room), as commands:
    /// the sales, then the card into the section and sockets the run puts it (a merge into its held copy needs no
    /// room of its own), the board laid out as Arrange() lays it.</summary>
    private List<JObject> LiveAcquire(LiveMemory m, LiveCard card, Offer offer)
    {
        var before = _board.Concat(_stash).ToList();
        _lastAcquired = null;
        if (!Acquire(offer.Card, offer.Tier, enchantment: offer.Enchantment, tiny: offer.Tiny))
        {
            m.Refused.Add(card.Id);
            LiveNotes.Add($"the run would not take {offer.Card.Name} {offer.Tier}");
            return new List<JObject>();
        }
        var sold = before.Where(h => !_board.Contains(h) && !_stash.Contains(h)).ToList();
        var added = _lastAcquired;
        if (_merchantPage is not null && added is not null)
        {
            var acquiredId = LiveCards.TryGetValue(added, out var existing) ? existing.Id : card.Id;
            if (!m.BoughtThisVisit.Contains(acquiredId)) m.BoughtThisVisit.Add(acquiredId);
        }
        if (added is null || before.Contains(added))
        {
            // A merge: the game merges a bought copy into the held one wherever it is dropped.
            var plan = Plan(sold, new Dictionary<Held, int>(ReferenceEqualityComparer.Instance), null);
            var cells = offer.Cells;
            var spot = plan.FreeRange("Hand", cells) ?? plan.FreeRange("Stash", cells);
            var copy = added is not null && LiveCards.TryGetValue(added, out var held) ? held : null;
            var (section, sockets) = spot ?? (copy?.Section ?? "Hand", Enumerable.Range(copy?.Socket ?? 0, cells).ToList());
            plan.Commands.Add(Command("select_item", card.Id, section, sockets));
            return plan.Commands;
        }
        LiveCards[added] = card with { Section = null, Socket = null };
        var layout = _board.Contains(added) ? Arrange().ToDictionary(p => p.Held, p => p.Socket)
                                            : new Dictionary<Held, int>(ReferenceEqualityComparer.Instance);
        return Plan(sold, layout, added).Commands;
    }

    /// <summary>BeforeFight's rule: Rebalance (the strongest cards that fit fight, the rest wait in the stash, what has
    /// no room is sold) and Arrange's layout, as commands; before a PvP also Phi, Strength() on that board against
    /// the day's sparring partners, into the memory.</summary>
    internal List<JObject> LivePrefight(LiveMemory m, bool pvp, bool rebalance = true)
    {
        var before = _board.Concat(_stash).ToList();
        if (rebalance) BeforeFight(pvp);
        var sold = before.Where(h => !_board.Contains(h) && !_stash.Contains(h)).ToList();
        var layout = Arrange().ToDictionary(p => p.Held, p => p.Socket);
        var commands = Plan(sold, layout, null).Commands;
        if (pvp)
        {
            InstallTransforms();
            if (m.Sparring is { } fixedPartners)
            {
                _sparringDay = _day;
                _sparring = fixedPartners.Select(i => SparringPool!.Boards[i]).ToList();
            }
            (Potential, PotentialWins) = (Strength(), _strengthWins);
            (m.Potential, m.PotentialWon, m.PotentialFights, m.PotentialKnown) = (Potential, PotentialWins.Won, PotentialWins.Fights, true);
        }
        RememberHeldOrder(m);
        return commands;
    }

    /// <summary>The board as Arrange() lays it out (stash items stay put), as move commands.</summary>
    internal List<JObject> LiveLayout()
        => Plan(new List<Held>(), Arrange().ToDictionary(p => p.Held, p => p.Socket), null).Commands;

    /// <summary>Live cells and the commands that move cards between them.</summary>
    internal sealed class LivePlan
    {
        public readonly string?[] Hand = new string?[SocketBoard.Count], Stash = new string?[StashCells];
        public readonly List<JObject> Commands = new();
        public readonly List<string> Notes = new();
        public int Low, High;

        public string?[] Cells(string section) => section == "Stash" ? Stash : Hand;

        public bool Free(string section, int start, int cells, string? self = null)
        {
            var row = Cells(section);
            var (lo, hi) = section == "Stash" ? (0, StashCells - 1) : (Low, High);
            for (var i = start; i < start + cells; i++)
                if (i < lo || i > hi || (row[i] is { } who && who != self)) return false;
            return true;
        }

        public (string Section, List<int> Sockets)? FreeRange(string section, int cells, Func<int, bool>? avoid = null)
        {
            var (lo, hi) = section == "Stash" ? (0, StashCells - 1) : (Low, High);
            for (var s = lo; s + cells - 1 <= hi; s++)
                if (Free(section, s, cells) && (avoid is null || !Enumerable.Range(s, cells).Any(avoid)))
                    return (section, Enumerable.Range(s, cells).ToList());
            return null;
        }

        public void Put(string id, string section, int start, int cells)
        {
            foreach (var row in new[] { Hand, Stash })
                for (var i = 0; i < row.Length; i++)
                    if (row[i] == id) row[i] = null;
            for (var i = start; i < start + cells; i++) Cells(section)[i] = id;
        }
    }

    /// <summary>
    /// Commands from the live layout to the run's: the sold cards sold, then every board card onto its socket in
    /// `board` (the incoming card bought there) and every stash card into the stash (where it is, or any free cells).
    /// Tries a direct greedy plan plus left-to-right and right-to-left sliding plans (1D bubble/shift using free cells
    /// in stash/hand and self-overlapping slides), verifies every candidate from scratch before accepting, and picks
    /// the shortest valid command list. On a genuinely impossible rearrangement (e.g. 20/20 cells full), rolls back
    /// all move commands atomically so no card is ever stranded in the stash.
    /// </summary>
    private LivePlan Plan(List<Held> sold, Dictionary<Held, int> board, Held? incoming)
    {
        var (low, high) = SocketBoard.UnlockedRange(_level);
        var soldSet = new HashSet<Held>(sold, ReferenceEqualityComparer.Instance);
        var boardSet = new HashSet<Held>(_board, ReferenceEqualityComparer.Instance);
        var stashSet = new HashSet<Held>(_stash, ReferenceEqualityComparer.Instance);

        var init = new PlanState(low, high);
        foreach (var (held, live) in LiveCards)
        {
            if (soldSet.Contains(held) || ReferenceEquals(held, incoming)) continue;
            if (live.Section is "Hand" or "Stash" && live.Socket is { } at)
                init.Init(held, live.Id, live.Section, at);
        }
        if (incoming is not null && LiveCards.TryGetValue(incoming, out var incLive))
            init.Ids[incoming] = incLive.Id;

        var immovable = new HashSet<Held>(ReferenceEqualityComparer.Instance);
        foreach (var held in init.Pos.Keys)
        {
            if (stashSet.Contains(held)) continue;
            if (boardSet.Contains(held) && board.ContainsKey(held)) continue;
            immovable.Add(held);
        }

        var mustStash = new HashSet<Held>(ReferenceEqualityComparer.Instance);
        foreach (var held in _stash)
            if (!soldSet.Contains(held) && LiveCards.ContainsKey(held))
                mustStash.Add(held);

        PlanState? best = SolveLayout(init, board, mustStash, immovable, incoming);
        string? note = null;

        if (best is null && board.Count > 0)
        {
            // Full reorder is unreachable with the available free cells (e.g. swapping two Large cards with <3 free
            // cells). If board membership changed or we are buying a card, try preserving the current relative order
            // of staying Hand cards so stronger/incoming cards still enter the board cleanly.
            var stayingOnHand = board.Keys
                .Where(h => !ReferenceEquals(h, incoming) && init.Pos.TryGetValue(h, out var p) && p.Section == "Hand")
                .OrderBy(h => init.Pos[h].Socket)
                .ToList();
            var membershipDiffers = stayingOnHand.Count != board.Count
                || init.Pos.Keys.Any(h => !immovable.Contains(h) && init.Pos[h].Section == "Hand" && !board.ContainsKey(h));
            if (membershipDiffers && TryBuildOrderPreservingBoard(init, board, stayingOnHand, immovable, incoming, out var fallbackBoard))
            {
                best = SolveLayout(init, fallbackBoard, mustStash, immovable, incoming);
                if (best is not null)
                    note = "layout: kept current relative order (not enough free cells for full reorder)";
            }
        }

        if (best is null && incoming is not null)
        {
            // Last resort for a purchase: never drop the buy or strand an existing Hand card in Stash; pack a row and
            // drop the incoming card on any contiguous free cells (preferring its intended section).
            best = TryPlaceIncomingOnly(init, mustStash, immovable, incoming, boardSet.Contains(incoming));
            if (best is not null)
                note = "layout: placed purchased card without full reorder (not enough free cells)";
        }

        var plan = new LivePlan { Low = low, High = high };
        foreach (var held in sold) plan.Commands.Add(Command("sell", LiveCards[held].Id));

        if (best is not null)
        {
            plan.Commands.AddRange(best.Commands);
            foreach (var (held, pos) in best.Pos)
            {
                plan.Put(best.Ids[held], pos.Section, pos.Socket, held.Cells);
                if (LiveCards.TryGetValue(held, out var live))
                    LiveCards[held] = live with { Section = pos.Section, Socket = pos.Socket };
            }
            if (note is not null) plan.Notes.Add(note);
        }
        else
        {
            // Atomic rollback: zero move commands emitted and LiveCards stays untouched.
            foreach (var (held, pos) in init.Pos)
                plan.Put(init.Ids[held], pos.Section, pos.Socket, held.Cells);
            plan.Notes.Add("layout: no free cells to move through; the board stays as it is");
        }

        LiveNotes.AddRange(plan.Notes);
        return plan;
    }

    private sealed class PlanState
    {
        public const int MaxMoves = 160;
        public readonly int Low, High;
        public readonly string?[] Hand = new string?[SocketBoard.Count];
        public readonly string?[] Stash = new string?[StashCells];
        public readonly Dictionary<Held, (string Section, int Socket)> Pos = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<Held, string> Ids = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<string, Held> ById = new();
        public readonly List<JObject> Commands = new();
        public bool IncomingPlaced;

        public PlanState(int low, int high) { Low = low; High = high; }

        public PlanState Clone()
        {
            var c = new PlanState(Low, High) { IncomingPlaced = IncomingPlaced };
            Array.Copy(Hand, c.Hand, Hand.Length);
            Array.Copy(Stash, c.Stash, Stash.Length);
            foreach (var kv in Pos) c.Pos[kv.Key] = kv.Value;
            foreach (var kv in Ids) c.Ids[kv.Key] = kv.Value;
            foreach (var kv in ById) c.ById[kv.Key] = kv.Value;
            return c;
        }

        public void Init(Held held, string id, string section, int start)
        {
            Ids[held] = id;
            ById[id] = held;
            Pos[held] = (section, start);
            PutCells(id, section, start, held.Cells);
        }

        public string?[] Row(string section) => section == "Stash" ? Stash : Hand;
        public (int Lo, int Hi) Bounds(string section) => section == "Stash" ? (0, StashCells - 1) : (Low, High);

        public bool Free(string section, int start, int cells, string? self = null)
        {
            var row = Row(section);
            var (lo, hi) = Bounds(section);
            if (start < lo || start + cells - 1 > hi) return false;
            for (var i = start; i < start + cells; i++)
                if (row[i] is { } who && who != self) return false;
            return true;
        }

        public int? FindFree(string section, int lo, int hi, int cells, string? self = null, Func<int, bool>? avoid = null, bool fromRight = false)
        {
            var (bLo, bHi) = Bounds(section);
            lo = Math.Max(lo, bLo);
            hi = Math.Min(hi, bHi);
            if (fromRight)
            {
                for (var s = hi - cells + 1; s >= lo; s--)
                    if (Free(section, s, cells, self) && (avoid is null || !AnyMatch(s, cells, avoid)))
                        return s;
            }
            else
            {
                for (var s = lo; s + cells - 1 <= hi; s++)
                    if (Free(section, s, cells, self) && (avoid is null || !AnyMatch(s, cells, avoid)))
                        return s;
            }
            return null;
        }

        private static bool AnyMatch(int start, int cells, Func<int, bool> pred)
        {
            for (var i = start; i < start + cells; i++)
                if (pred(i)) return true;
            return false;
        }

        public int MaxContiguousFree(string section, int lo, int hi)
        {
            var row = Row(section);
            var (bLo, bHi) = Bounds(section);
            lo = Math.Max(lo, bLo);
            hi = Math.Min(hi, bHi);
            int best = 0, run = 0;
            for (var i = lo; i <= hi; i++)
            {
                if (row[i] is null) { run++; if (run > best) best = run; }
                else run = 0;
            }
            return best;
        }

        public void PutCells(string id, string section, int start, int cells)
        {
            for (var i = 0; i < Hand.Length; i++) if (Hand[i] == id) Hand[i] = null;
            for (var i = 0; i < Stash.Length; i++) if (Stash[i] == id) Stash[i] = null;
            var row = Row(section);
            for (var i = start; i < start + cells; i++) row[i] = id;
        }

        public bool Move(Held held, string section, int start)
        {
            if (!Pos.TryGetValue(held, out var cur)) return false;
            if (cur.Section == section && cur.Socket == start) return true;
            if (Commands.Count >= MaxMoves) return false;
            var id = Ids[held];
            if (!Free(section, start, held.Cells, id)) return false;
            PutCells(id, section, start, held.Cells);
            Pos[held] = (section, start);
            Commands.Add(Command("move", id, section, Enumerable.Range(start, held.Cells)));
            return true;
        }

        public bool PlaceIncoming(Held incoming, string section, int start)
        {
            if (IncomingPlaced || Commands.Count >= MaxMoves) return false;
            var id = Ids[incoming];
            if (!Free(section, start, incoming.Cells, null)) return false;
            ById[id] = incoming;
            PutCells(id, section, start, incoming.Cells);
            Pos[incoming] = (section, start);
            IncomingPlaced = true;
            Commands.Add(Command("select_item", id, section, Enumerable.Range(start, incoming.Cells)));
            return true;
        }

        public bool PackRow(string section, int lo, int hi, bool toRight, HashSet<Held> pinned)
        {
            var moved = false;
            var items = Pos
                .Where(kv => kv.Value.Section == section && kv.Value.Socket >= lo && kv.Value.Socket + kv.Key.Cells - 1 <= hi && !pinned.Contains(kv.Key))
                .OrderBy(kv => toRight ? -kv.Value.Socket : kv.Value.Socket)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var h in items)
            {
                var cur = Pos[h].Socket;
                var id = Ids[h];
                var best = cur;
                if (toRight)
                {
                    while (best + h.Cells <= hi && Free(section, best + 1, h.Cells, id)) best++;
                }
                else
                {
                    while (best > lo && Free(section, best - 1, h.Cells, id)) best--;
                }
                if (best != cur)
                {
                    if (!Move(h, section, best)) return moved;
                    moved = true;
                }
            }
            return moved;
        }

        public int StashMoveCount()
        {
            var count = 0;
            foreach (var cmd in Commands)
                if ((string?)cmd["section"] == "Stash") count++;
            return count;
        }
    }

    private static PlanState? SolveLayout(
        PlanState init,
        Dictionary<Held, int> board,
        HashSet<Held> mustStash,
        HashSet<Held> immovable,
        Held? incoming)
    {
        var candidates = new List<PlanState?>();
        candidates.Add(TryGreedyPlan(init, board, mustStash, immovable, incoming));
        candidates.Add(TrySlidePlan(init, board, mustStash, immovable, incoming, reverse: false));
        candidates.Add(TrySlidePlan(init, board, mustStash, immovable, incoming, reverse: true));

        PlanState? best = null;
        foreach (var cand in candidates)
        {
            if (cand is null) continue;
            var compacted = CompactCommands(init, cand.Commands, incoming);
            var verified = VerifyPlan(init, compacted, board, mustStash, immovable, incoming);
            if (verified is null) continue;
            if (best is null
                || verified.Commands.Count < best.Commands.Count
                || (verified.Commands.Count == best.Commands.Count && verified.StashMoveCount() < best.StashMoveCount()))
            {
                best = verified;
            }
        }
        return best;
    }

    private static PlanState? TryGreedyPlan(
        PlanState init,
        Dictionary<Held, int> board,
        HashSet<Held> mustStash,
        HashSet<Held> immovable,
        Held? incoming)
    {
        var st = init.Clone();
        var pending = new List<(Held Held, string Section, int? Start)>();
        foreach (var (held, start) in board)
        {
            var isNew = ReferenceEquals(held, incoming);
            if (isNew || !st.Pos.TryGetValue(held, out var p) || p.Section != "Hand" || p.Socket != start)
                pending.Add((held, "Hand", start));
        }
        foreach (var held in mustStash)
        {
            var isNew = ReferenceEquals(held, incoming);
            if (isNew || !st.Pos.TryGetValue(held, out var p) || p.Section != "Stash")
                pending.Add((held, "Stash", null));
        }

        for (var guard = 0; pending.Count > 0 && guard < 96; guard++)
        {
            var progress = false;
            // Place already-held items before incoming so incoming's future cells stay free as workspace.
            foreach (var p in pending.OrderBy(q => ReferenceEquals(q.Held, incoming) ? 1 : 0).ToList())
            {
                var isNew = ReferenceEquals(p.Held, incoming);
                var self = isNew ? null : st.Ids[p.Held];
                int? start;
                if (p.Start is { } exact)
                {
                    start = st.Free(p.Section, exact, p.Held.Cells, self) ? exact : null;
                }
                else
                {
                    start = st.FindFree(p.Section, 0, StashCells - 1, p.Held.Cells, self);
                }
                if (start is null) continue;
                var ok = isNew ? st.PlaceIncoming(p.Held, p.Section, start.Value) : st.Move(p.Held, p.Section, start.Value);
                if (!ok) return null;
                pending.Remove(p);
                progress = true;
            }
            if (progress || pending.Count == 0) continue;

            // Compact Stash first whenever stuck so fragmented free cells merge into a contiguous parking slot.
            if (st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable)) continue;

            var needed = pending.Where(p => p.Start is not null)
                .SelectMany(p => Enumerable.Range(p.Start!.Value, p.Held.Cells))
                .ToHashSet();

            // Try all blocking Hand cards that actually have a free aside spot: Stash-bound first, then smallest.
            var blockers = st.Pos
                .Where(kv => kv.Value.Section == "Hand" && !immovable.Contains(kv.Key)
                    && Enumerable.Range(kv.Value.Socket, kv.Key.Cells).Any(needed.Contains))
                .Select(kv => kv.Key)
                .OrderBy(h => mustStash.Contains(h) ? 0 : 1)
                .ThenBy(h => h.Cells)
                .ThenBy(h => pending.Any(p => ReferenceEquals(p.Held, h)) ? 0 : 1)
                .ToList();

            Held? chosen = null;
            (string Section, int Socket)? aside = null;
            foreach (var b in blockers)
            {
                var self = st.Ids[b];
                if (mustStash.Contains(b))
                {
                    if (st.FindFree("Stash", 0, StashCells - 1, b.Cells, self) is { } ss) { chosen = b; aside = ("Stash", ss); break; }
                    if (st.FindFree("Hand", st.Low, st.High, b.Cells, self, needed.Contains) is { } hs) { chosen = b; aside = ("Hand", hs); break; }
                }
                else
                {
                    if (st.FindFree("Hand", st.Low, st.High, b.Cells, self, needed.Contains) is { } hs) { chosen = b; aside = ("Hand", hs); break; }
                    if (st.FindFree("Stash", 0, StashCells - 1, b.Cells, self) is { } ss) { chosen = b; aside = ("Stash", ss); break; }
                }
            }
            if (chosen is null || aside is null) return null;
            if (!st.Move(chosen, aside.Value.Section, aside.Value.Socket)) return null;
            if (pending.All(p => !ReferenceEquals(p.Held, chosen)))
                pending.Add((chosen, board.ContainsKey(chosen) ? "Hand" : "Stash", board.TryGetValue(chosen, out var ts) ? ts : null));
        }

        return pending.Count == 0 ? st : null;
    }

    /// <summary>
    /// Constructive 1D Huarong-Dao solver: locks already-held target board cards left-to-right (or right-to-left)
    /// packed tight against one edge using Stash parking, self-overlapping slides, and subset/relay free-space
    /// consolidation; evicts temporary Stash cards; expands target cards to their exact sockets; places `incoming`
    /// last so its future cells remain usable workspace throughout.
    /// </summary>
    private static PlanState? TrySlidePlan(
        PlanState init,
        Dictionary<Held, int> board,
        HashSet<Held> mustStash,
        HashSet<Held> immovable,
        Held? incoming,
        bool reverse)
    {
        var st = init.Clone();

        // Empty board dict: merge or stash-only buy. Keep Hand items untouched; move any Stash-bound items off Hand.
        if (board.Count == 0)
        {
            st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
            foreach (var h in mustStash.Where(h => !ReferenceEquals(h, incoming) && st.Pos.TryGetValue(h, out var p) && p.Section == "Hand").ToList())
            {
                st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                var s = st.FindFree("Stash", 0, StashCells - 1, h.Cells);
                if (s is null || !st.Move(h, "Stash", s.Value)) return null;
            }
            if (incoming is not null)
            {
                st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                var s = st.FindFree("Stash", 0, StashCells - 1, incoming.Cells);
                if (s is null || !st.PlaceIncoming(incoming, "Stash", s.Value)) return null;
            }
            return st;
        }

        // If an unhandled immovable card sits on Hand, let greedy/rollback handle it.
        if (immovable.Any(h => st.Pos.TryGetValue(h, out var p) && p.Section == "Hand")) return null;

        var pinned = new HashSet<Held>(immovable, ReferenceEqualityComparer.Instance);
        var heldTargets = board.Keys
            .Where(h => !ReferenceEquals(h, incoming))
            .OrderBy(h => reverse ? -board[h] : board[h])
            .ToList();

        var winLo = st.Low;
        var winHi = st.High;

        foreach (var t in heldTargets)
        {
            if (!st.Pos.ContainsKey(t)) return null;
            var targetPos = reverse ? winHi - t.Cells + 1 : winLo;

            if (st.Pos[t].Section == "Stash")
            {
                if (!EnsureHandFree(st, t.Cells, winLo, winHi, freeAtLeft: !reverse, pinned, immovable, mustStash, forbidFromHand: null, forbidFromStash: t))
                    return null;
                st.PackRow("Hand", winLo, winHi, toRight: !reverse, pinned);
                if (!st.Move(t, "Hand", targetPos)) return null;
            }
            else if (st.Pos[t].Socket != targetPos)
            {
                // First pack toward targetPos: if everything between targetPos and t is empty, t slides straight in.
                st.PackRow("Hand", winLo, winHi, toRight: reverse, pinned);
                if (st.Pos[t].Socket != targetPos)
                {
                    // Fast path: park t itself in Stash, pack unlocked Hand to the far side, drop t at targetPos.
                    if (EnsureStashFree(st, t.Cells, winLo, winHi, freeHandAtFarSide: !reverse, pinned, immovable, board, forbidFromHand: t, forbidFromStash: null)
                        && st.Pos[t].Section == "Hand"
                        && st.FindFree("Stash", 0, StashCells - 1, t.Cells) is { } parkSpot)
                    {
                        if (!st.Move(t, "Stash", parkSpot)) return null;
                        st.PackRow("Hand", winLo, winHi, toRight: !reverse, pinned);
                        if (!st.Move(t, "Hand", targetPos)) return null;
                    }
                    else if (st.Pos[t].Section == "Stash")
                    {
                        if (!EnsureHandFree(st, t.Cells, winLo, winHi, freeAtLeft: !reverse, pinned, immovable, mustStash, forbidFromHand: null, forbidFromStash: t))
                            return null;
                        st.PackRow("Hand", winLo, winHi, toRight: !reverse, pinned);
                        if (!st.Move(t, "Hand", targetPos)) return null;
                    }
                    else
                    {
                        // Slide path (when t is larger than available free stash buffer, e.g. 3-cell Lighthouse with 1-2 free cells):
                        // repeatedly park adjacent blocking card(s) in Stash, slide t across them, and restore Hand-bound ones on t's far side.
                        for (var step = 0; st.Pos[t].Socket != targetPos; step++)
                        {
                            if (step >= 24) return null;
                            SlideTowardEdge(st, t, winLo, winHi, toRight: reverse);
                            if (st.Pos[t].Socket == targetPos) break;

                            var adjCell = reverse ? st.Pos[t].Socket + t.Cells : st.Pos[t].Socket - 1;
                            if (adjCell < winLo || adjCell > winHi || st.Hand[adjCell] is not { } uId) return null;
                            var u = st.ById[uId];
                            if (pinned.Contains(u)) return null;

                            if (!EnsureStashFree(st, u.Cells, winLo, winHi, freeHandAtFarSide: !reverse, pinned, immovable, board, forbidFromHand: t, forbidFromStash: null))
                                return null;

                            // Re-check in case relay already moved u into Stash!
                            if (st.Pos[u].Section == "Stash") continue;

                            // Collect u plus any consecutive adjacent unpinned cards that fit immediately in free Stash cells.
                            st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                            var batch = new List<Held>();
                            var cursor = adjCell;
                            var avail = st.MaxContiguousFree("Stash", 0, StashCells - 1);
                            while (cursor >= winLo && cursor <= winHi && st.Hand[cursor] is { } bId)
                            {
                                var b = st.ById[bId];
                                if (pinned.Contains(b) || ReferenceEquals(b, t) || b.Cells > avail) break;
                                batch.Add(b);
                                avail -= b.Cells;
                                cursor = reverse ? st.Pos[b].Socket + b.Cells : st.Pos[b].Socket - 1;
                            }
                            if (batch.Count == 0) return null;

                            var parked = new List<Held>();
                            foreach (var b in batch)
                            {
                                var sSpot = st.FindFree("Stash", 0, StashCells - 1, b.Cells);
                                if (sSpot is null)
                                {
                                    st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                                    sSpot = st.FindFree("Stash", 0, StashCells - 1, b.Cells);
                                }
                                if (sSpot is null) break;
                                if (!st.Move(b, "Stash", sSpot.Value)) return null;
                                parked.Add(b);
                            }
                            if (parked.Count == 0) return null;

                            var oldSock = st.Pos[t].Socket;
                            SlideTowardEdge(st, t, winLo, winHi, toRight: reverse);
                            if (st.Pos[t].Socket == oldSock) return null;

                            // Put Hand-bound parked cards right back into the gap opened on t's far side;
                            // leave Stash-bound cards in Stash to permanently free more room on Hand.
                            foreach (var b in parked)
                            {
                                if (mustStash.Contains(b)) continue;
                                var farLo = reverse ? winLo : st.Pos[t].Socket + t.Cells;
                                var farHi = reverse ? st.Pos[t].Socket - 1 : winHi;
                                var hSpot = st.FindFree("Hand", farLo, farHi, b.Cells, fromRight: reverse);
                                if (hSpot is not null)
                                {
                                    if (!st.Move(b, "Hand", hSpot.Value)) return null;
                                }
                            }
                        }
                    }
                }
            }

            pinned.Add(t);
            if (reverse) winHi -= t.Cells;
            else winLo += t.Cells;
        }

        // Evict every remaining unpinned card on Hand into Stash.
        var leftovers = st.Pos
            .Where(kv => kv.Value.Section == "Hand" && !pinned.Contains(kv.Key))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var h in leftovers)
        {
            st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
            var sSpot = st.FindFree("Stash", 0, StashCells - 1, h.Cells);
            if (sSpot is null || !st.Move(h, "Stash", sSpot.Value)) return null;
        }

        // Expand held target cards in reverse order to their exact sockets (guaranteed monotonic & collision-free).
        for (var i = heldTargets.Count - 1; i >= 0; i--)
        {
            var h = heldTargets[i];
            if (!st.Move(h, "Hand", board[h])) return null;
        }

        // Place incoming card last.
        if (incoming is not null)
        {
            if (board.TryGetValue(incoming, out var inSock))
            {
                if (!st.PlaceIncoming(incoming, "Hand", inSock)) return null;
            }
            else
            {
                st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                var sSpot = st.FindFree("Stash", 0, StashCells - 1, incoming.Cells);
                if (sSpot is null || !st.PlaceIncoming(incoming, "Stash", sSpot.Value)) return null;
            }
        }

        return st;
    }

    private static void SlideTowardEdge(PlanState st, Held card, int lo, int hi, bool toRight)
    {
        var id = st.Ids[card];
        var cur = st.Pos[card].Socket;
        var dst = cur;
        if (toRight)
        {
            while (dst + card.Cells <= hi && st.Free("Hand", dst + 1, card.Cells, id)) dst++;
        }
        else
        {
            while (dst > lo && st.Free("Hand", dst - 1, card.Cells, id)) dst--;
        }
        if (dst != cur) st.Move(card, "Hand", dst);
    }

    private static bool EnsureStashFree(
        PlanState st,
        int need,
        int winLo,
        int winHi,
        bool freeHandAtFarSide,
        HashSet<Held> pinned,
        HashSet<Held> immovable,
        Dictionary<Held, int> board,
        Held? forbidFromHand,
        Held? forbidFromStash)
    {
        for (var round = 0; round < 3; round++)
        {
            st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
            var curS = st.MaxContiguousFree("Stash", 0, StashCells - 1);
            if (curS >= need) return true;

            // Pack unlocked Hand away from the far side so any borrowed Stash card lands on the far side of active slides.
            st.PackRow("Hand", winLo, winHi, toRight: !freeHandAtFarSide, pinned);
            var curH = st.MaxContiguousFree("Hand", winLo, winHi);
            var deficit = need - curS;

            var movableStash = st.Pos
                .Where(kv => kv.Value.Section == "Stash" && !immovable.Contains(kv.Key) && !ReferenceEquals(kv.Key, forbidFromStash))
                .Select(kv => kv.Key)
                .OrderBy(h => board.ContainsKey(h) ? 0 : 1)
                .ThenBy(h => h.Cells)
                .ToList();

            // 1. Direct transfer Stash -> Hand.
            if (curH > 0 && PickSubset(movableStash, deficit, curH) is { } direct)
            {
                foreach (var s in direct)
                {
                    var hSpot = st.FindFree("Hand", winLo, winHi, s.Cells, fromRight: freeHandAtFarSide);
                    if (hSpot is null || !st.Move(s, "Hand", hSpot.Value)) return false;
                }
                continue;
            }

            // 2. Relay swap: push small Hand card(s) to Stash to enlarge Hand's gap, then pull a larger Stash card to Hand.
            if (curS <= 0) return false;
            var movableHand = st.Pos
                .Where(kv => kv.Value.Section == "Hand" && kv.Value.Socket >= winLo && kv.Value.Socket + kv.Key.Cells - 1 <= winHi
                    && !pinned.Contains(kv.Key) && !ReferenceEquals(kv.Key, forbidFromHand))
                .Select(kv => kv.Key)
                .OrderBy(h => board.ContainsKey(h) ? 1 : 0)
                .ThenBy(h => h.Cells)
                .ToList();

            var progressed = false;
            foreach (var big in movableStash.Where(s => s.Cells > curH && s.Cells <= curH + curS).OrderByDescending(s => s.Cells))
            {
                var pushMin = big.Cells - curH;
                var pushMax = Math.Min(curS, big.Cells - 1); // must strictly increase free stash cells
                if (pushMin > pushMax) continue;
                var push = PickSubset(movableHand, pushMin, pushMax);
                if (push is null) continue;
                foreach (var h in push)
                {
                    var sSpot = st.FindFree("Stash", 0, StashCells - 1, h.Cells);
                    if (sSpot is null || !st.Move(h, "Stash", sSpot.Value)) return false;
                }
                st.PackRow("Hand", winLo, winHi, toRight: !freeHandAtFarSide, pinned);
                var hDst = st.FindFree("Hand", winLo, winHi, big.Cells, fromRight: freeHandAtFarSide);
                if (hDst is null || !st.Move(big, "Hand", hDst.Value)) return false;
                progressed = true;
                break;
            }
            if (!progressed) return false;
        }
        st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
        return st.MaxContiguousFree("Stash", 0, StashCells - 1) >= need;
    }

    private static bool EnsureHandFree(
        PlanState st,
        int need,
        int winLo,
        int winHi,
        bool freeAtLeft,
        HashSet<Held> pinned,
        HashSet<Held> immovable,
        HashSet<Held> mustStash,
        Held? forbidFromHand,
        Held? forbidFromStash)
    {
        for (var round = 0; round < 3; round++)
        {
            st.PackRow("Hand", winLo, winHi, toRight: freeAtLeft, pinned);
            var curH = st.MaxContiguousFree("Hand", winLo, winHi);
            if (curH >= need) return true;

            st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
            var curS = st.MaxContiguousFree("Stash", 0, StashCells - 1);
            var deficit = need - curH;

            var movableHand = st.Pos
                .Where(kv => kv.Value.Section == "Hand" && kv.Value.Socket >= winLo && kv.Value.Socket + kv.Key.Cells - 1 <= winHi
                    && !pinned.Contains(kv.Key) && !ReferenceEquals(kv.Key, forbidFromHand))
                .Select(kv => kv.Key)
                .OrderBy(h => mustStash.Contains(h) ? 0 : 1)
                .ThenBy(h => h.Cells)
                .ToList();

            // 1. Direct transfer Hand -> Stash.
            if (curS > 0 && PickSubset(movableHand, deficit, curS) is { } direct)
            {
                foreach (var h in direct)
                {
                    var sSpot = st.FindFree("Stash", 0, StashCells - 1, h.Cells);
                    if (sSpot is null || !st.Move(h, "Stash", sSpot.Value)) return false;
                }
                continue;
            }

            // 2. Relay swap: push small Stash card(s) to Hand to enlarge Stash's gap, then pull a larger Hand card to Stash.
            if (curH <= 0) return false;
            var movableStash = st.Pos
                .Where(kv => kv.Value.Section == "Stash" && !immovable.Contains(kv.Key) && !ReferenceEquals(kv.Key, forbidFromStash))
                .Select(kv => kv.Key)
                .OrderBy(h => mustStash.Contains(h) ? 1 : 0)
                .ThenBy(h => h.Cells)
                .ToList();

            var progressed = false;
            foreach (var big in movableHand.Where(h => h.Cells > curS && h.Cells <= curS + curH).OrderByDescending(h => h.Cells))
            {
                var pushMin = big.Cells - curS;
                var pushMax = Math.Min(curH, big.Cells - 1);
                if (pushMin > pushMax) continue;
                var push = PickSubset(movableStash, pushMin, pushMax);
                if (push is null) continue;
                foreach (var s in push)
                {
                    var hSpot = st.FindFree("Hand", winLo, winHi, s.Cells, fromRight: !freeAtLeft);
                    if (hSpot is null || !st.Move(s, "Hand", hSpot.Value)) return false;
                }
                st.PackRow("Stash", 0, StashCells - 1, toRight: false, immovable);
                var sDst = st.FindFree("Stash", 0, StashCells - 1, big.Cells);
                if (sDst is null || !st.Move(big, "Stash", sDst.Value)) return false;
                progressed = true;
                break;
            }
            if (!progressed) return false;
        }
        st.PackRow("Hand", winLo, winHi, toRight: freeAtLeft, pinned);
        return st.MaxContiguousFree("Hand", winLo, winHi) >= need;
    }

    /// <summary>Finds a small-sum subset of `items` (at most 10 items, sizes 1-3) with `minSum &lt;= sum &lt;= maxSum`.</summary>
    private static List<Held>? PickSubset(List<Held> items, int minSum, int maxSum)
    {
        if (minSum > maxSum || items.Count == 0) return null;
        List<Held>? best = null;
        int bestSum = int.MaxValue;
        var cur = new List<Held>();

        void Dfs(int idx, int sum)
        {
            if (sum >= minSum)
            {
                if (sum < bestSum || (sum == bestSum && cur.Count < (best?.Count ?? int.MaxValue)))
                {
                    bestSum = sum;
                    best = new List<Held>(cur);
                }
                return;
            }
            if (idx >= items.Count || bestSum == minSum && best?.Count == 1) return;
            var h = items[idx];
            if (sum + h.Cells <= maxSum)
            {
                cur.Add(h);
                Dfs(idx + 1, sum + h.Cells);
                cur.RemoveAt(cur.Count - 1);
            }
            Dfs(idx + 1, sum);
        }

        Dfs(0, 0);
        return best;
    }

    private static bool TryBuildOrderPreservingBoard(
        PlanState init,
        Dictionary<Held, int> targetBoard,
        List<Held> stayingOnHand,
        HashSet<Held> immovable,
        Held? incoming,
        out Dictionary<Held, int> fallback)
    {
        fallback = new Dictionary<Held, int>(ReferenceEqualityComparer.Instance);
        if (immovable.Any(h => init.Pos.TryGetValue(h, out var p) && p.Section == "Hand")) return false;
        var extras = targetBoard.Keys
            .Where(h => !stayingOnHand.Contains(h, ReferenceEqualityComparer.Instance))
            .OrderBy(h => ReferenceEquals(h, incoming) ? 1 : 0)
            .ThenBy(h => targetBoard[h])
            .ToList();
        var cursor = init.Low;
        foreach (var h in stayingOnHand.Concat(extras))
        {
            if (cursor + h.Cells - 1 > init.High) return false;
            fallback[h] = cursor;
            cursor += h.Cells;
        }
        return true;
    }

    private static PlanState? TryPlaceIncomingOnly(
        PlanState init,
        HashSet<Held> mustStash,
        HashSet<Held> immovable,
        Held incoming,
        bool preferHand)
    {
        var order = preferHand ? new[] { "Hand", "Stash" } : new[] { "Stash", "Hand" };
        foreach (var sec in order)
        {
            var st = init.Clone();
            var (lo, hi) = st.Bounds(sec);
            var spot = st.FindFree(sec, lo, hi, incoming.Cells);
            if (spot is null)
            {
                st.PackRow(sec, lo, hi, toRight: false, immovable);
                spot = st.FindFree(sec, lo, hi, incoming.Cells);
            }
            if (spot is not null && st.PlaceIncoming(incoming, sec, spot.Value))
            {
                // Verify no card overlap or bounds violation and incoming is placed.
                var keepHand = new HashSet<Held>(init.Pos.Where(kv => kv.Value.Section == "Hand" && !mustStash.Contains(kv.Key)).Select(kv => kv.Key), ReferenceEqualityComparer.Instance);
                if (keepHand.All(h => st.Pos.TryGetValue(h, out var p) && p.Section == "Hand") && st.IncomingPlaced)
                    return st;
            }
        }
        return null;
    }

    /// <summary>Peephole pass: drop no-op moves and collapse adjacent moves of the same card when legally free.</summary>
    private static List<JObject> CompactCommands(PlanState init, List<JObject> raw, Held? incoming)
    {
        var list = raw.ToList();
        var changed = true;
        while (changed)
        {
            changed = false;
            var st = init.Clone();
            for (var i = 0; i < list.Count; i++)
            {
                var c = list[i];
                var op = (string?)c["op"];
                var id = (string?)c["id"] ?? "";
                var sec = (string?)c["section"] ?? "";
                var start = (int)(c["sockets"]![0]!);

                if (op == "move" && st.ById.TryGetValue(id, out var h))
                {
                    var cur = st.Pos[h];
                    if (cur.Section == sec && cur.Socket == start)
                    {
                        list.RemoveAt(i);
                        changed = true;
                        break;
                    }
                    if (i + 1 < list.Count && (string?)list[i + 1]["op"] == "move" && (string?)list[i + 1]["id"] == id)
                    {
                        var sec2 = (string?)list[i + 1]["section"] ?? "";
                        var start2 = (int)(list[i + 1]["sockets"]![0]!);
                        if (st.Free(sec2, start2, h.Cells, id))
                        {
                            list.RemoveAt(i);
                            changed = true;
                            break;
                        }
                    }
                    st.Move(h, sec, start);
                }
                else if (op == "select_item" && incoming is not null)
                {
                    st.PlaceIncoming(incoming, sec, start);
                }
            }
        }
        return list;
    }

    /// <summary>Independently replays `commands` from `init` and asserts every constraint and exact goal.</summary>
    private static PlanState? VerifyPlan(
        PlanState init,
        List<JObject> commands,
        Dictionary<Held, int> board,
        HashSet<Held> mustStash,
        HashSet<Held> immovable,
        Held? incoming)
    {
        var st = init.Clone();
        foreach (var c in commands)
        {
            var op = (string?)c["op"];
            var id = (string?)c["id"] ?? "";
            var sec = (string?)c["section"] ?? "";
            var sockets = c["sockets"]?.Select(t => (int)t).ToList();
            if (sockets is null || sockets.Count == 0 || sec is not ("Hand" or "Stash")) return null;
            var start = sockets[0];
            for (var i = 0; i < sockets.Count; i++)
                if (sockets[i] != start + i) return null;

            if (op == "move")
            {
                if (!st.ById.TryGetValue(id, out var h) || sockets.Count != h.Cells || immovable.Contains(h)) return null;
                if (!st.Move(h, sec, start)) return null;
            }
            else if (op == "select_item")
            {
                if (incoming is null || !st.Ids.TryGetValue(incoming, out var incId) || id != incId || sockets.Count != incoming.Cells)
                    return null;
                if (!st.PlaceIncoming(incoming, sec, start)) return null;
            }
            else return null;
        }

        if (incoming is not null && !st.IncomingPlaced) return null;
        foreach (var (h, targetStart) in board)
            if (!st.Pos.TryGetValue(h, out var p) || p.Section != "Hand" || p.Socket != targetStart) return null;
        foreach (var h in mustStash)
            if (!st.Pos.TryGetValue(h, out var p) || p.Section != "Stash") return null;
        foreach (var h in immovable)
            if (!st.Pos.TryGetValue(h, out var p) || p != init.Pos[h]) return null;
        return st;
    }
}
