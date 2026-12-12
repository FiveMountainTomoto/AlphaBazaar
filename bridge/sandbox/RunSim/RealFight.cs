using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Re-fights fights recorded from the live game (tools/bazaar_plugin) in the sandbox engine.
///
///   real-fight --fights fights.jsonl --out results.jsonl [--seeds 20] [--timelines] [--interactions] [--dummy 25000]
///
/// --timelines adds every seed's action timeline and pools frame by frame; --interactions adds
/// seed 0's causal ledger (who changed what on whom, and by how much).
///
/// --dummy replaces each opponent with an inert dummy that cannot die and runs the player's board
/// alone for that many milliseconds, sandstorm off: the shape of reference averaged timeline
/// without an opponent, which tools/reference_driver/diff.py compares card by card. Its records
/// stay with the socket through transforms, as reference keeps them (see Occupants).
///
/// Each input line holds both boards as the server had them when the fight began: card
/// template, tier, enchantment, socket, and the live attributes. The engine builds cards from
/// template, tier and enchantment the way it always does; the live attributes are only compared
/// against that, so a difference shows where the board carries something the engine cannot
/// derive (permanent gains, aura bonuses already folded in). Crits are random, so each fight is
/// run under several seeds and reported as a spread; the server's fight is one draw of its own.
/// </summary>
public static partial class RealFight
{
    private sealed record Built(Combatant Side, Dictionary<int, string> KeyBySocket, List<object> Differences)
    {
        public List<(CardInstance Card, JObject Live, string? Key, string Name)> Pending { get; init; } = new();
        public List<(string Key, ECardAttributeType Type, int Delta)> Corrections { get; } = new();
        public Dictionary<string, CardInstance> ByKey { get; init; } = new();
        /// <summary>
        /// Hero attributes as the live board shows them, auras included, and what the side's
        /// own auras add on top (Ring King Gauntlets' Income); the hero gets the difference.
        /// </summary>
        public Dictionary<EPlayerAttributeType, int> HeroLive { get; init; } = new();
        public Dictionary<EPlayerAttributeType, int> HeroFromAuras { get; } = new();
        /// <summary>Max Health and regeneration as the live board shows them (own player auras in them, Belt, Regenerative...),
        /// solved for the side's own like the others; what the auras add is taken off the fighting side's.</summary>
        public int LiveMax { get; init; }
        public int LiveRegen { get; init; }
        public (int Max, int Regen) PoolsFromAuras { get; set; }
        /// <summary>Net correction per card and attribute, with the value first derived.</summary>
        public Dictionary<(string Key, string Name, ECardAttributeType Type), (int Real, int Derived, int Delta)> Solved { get; } = new();
    }

    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var seeds = int.TryParse(Arg("--seeds"), out var n) ? n : 20;
        // Live values the engine cannot derive (gains earned during the run) are put on the
        // cards unless --derived-only asks for the pure template build.
        var live = !args.Contains("--derived-only");
        var fightDay = 1;
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => fightDay);
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        var dummyMs = int.TryParse(Arg("--dummy"), out var d) ? d : 0;
        _keepSockets = dummyMs > 0;
        if (dummyMs > 0)
            rules = rules with { MaxCombatMs = dummyMs, SandstormWarningMs = int.MaxValue, SandstormDamageStartMs = int.MaxValue };
        using var output = new StreamWriter(Arg("--out") ?? "real_fight_results.jsonl");
        foreach (var line in File.ReadLines(Arg("--fights")!))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fight = JObject.Parse(line);
            if (dummyMs > 0)
                fight["opponent"] = new JObject
                {
                    ["hero"] = "Common", ["attrs"] = new JObject { ["HealthMax"] = 1_000_000_000 }, ["cards"] = new JArray(),
                };
            var day = (uint?)fight["day"] ?? 1;
            // A monster fight is PVE: triggers and conditions read it (Silver Stake, Atlas,
            // Harmonica only start in one; "when you win a fight against a monster").
            var monster = dummyMs == 0 && (string?)fight["kind"] == "Combat";
            fightDay = (int)day;
            var runs = new List<CombatResult>();
            var endHealth = new List<(int Player, int Opponent)>();
            var questGains = new Dictionary<string, Dictionary<string, double>>();
            Built? player = null, opponent = null;
            var inspectPlayer = Build(repo, (JObject)fight["player"]!, ECombatantId.Player, "player");
            var inspectOpponent = Build(repo, (JObject)fight["opponent"]!, ECombatantId.Opponent, "opponent");
            inspectOpponent.Side.IsMonsterBoard = monster;
            // A live value can be another live value's aura: Baked Potato is Heated, and
            // being Heated is an aura of 2 seconds off its cooldown. Corrected in one
            // pass, the Heated flag and the 2 seconds both went on and the aura took the
            // 2 seconds off again (4000 live, 2000 in the sandbox). So correct the
            // inspected board, fold the auras again, and repeat until nothing moves,
            // the way the replay calibration solves its snapshots.
            var inspection = new CombatEngine(
                new RunContext { Day = day, Player = inspectPlayer.Side, Opponent = inspectOpponent.Side }, rules);
            for (var pass = 0; pass < 16; pass++)
            {
                inspection.FoldAurasForInspection();
                var movedPlayer = Compare(inspectPlayer);
                var movedOpponent = Compare(inspectOpponent);
                movedPlayer |= CompareHero(inspectPlayer);
                movedOpponent |= CompareHero(inspectOpponent);
                if (!movedPlayer && !movedOpponent) break;
            }
            Settle(inspectPlayer);
            Settle(inspectOpponent);
            foreach (var side in new[] { inspectPlayer, inspectOpponent })
                foreach (var (type, value) in side.HeroLive)
                    if (value - side.Side.Extra.GetValueOrDefault(type) is var aura and not 0)
                        side.HeroFromAuras[type] = aura;
            foreach (var side in new[] { inspectPlayer, inspectOpponent })
                side.PoolsFromAuras = (side.LiveMax - side.Side.HealthMax, side.LiveRegen - side.Side.Regen);
            for (var seed = 0; seed < seeds; seed++)
            {
                player = Build(repo, (JObject)fight["player"]!, ECombatantId.Player, "player");
                opponent = Build(repo, (JObject)fight["opponent"]!, ECombatantId.Opponent, "opponent");
                opponent.Side.IsMonsterBoard = monster;
                if (live)
                {
                    Correct(player, inspectPlayer.Corrections);
                    Correct(opponent, inspectOpponent.Corrections);
                    foreach (var (side, inspected) in new[] { (player, inspectPlayer), (opponent, inspectOpponent) })
                        foreach (var (type, aura) in inspected.HeroFromAuras)
                            side.Side.Extra[type] -= aura;
                }
                // Also --derived-only: the live Max Health and regeneration were the side's before the engine folded player auras
                // on them, and they stay what the fight starts with (Health the live full value; the first fold holds it there).
                foreach (var (side, inspected) in new[] { (player, inspectPlayer), (opponent, inspectOpponent) })
                {
                    side.Side.HealthMax = Math.Max(1, side.Side.HealthMax - inspected.PoolsFromAuras.Max);
                    side.Side.Regen = Math.Max(0, side.Side.Regen - inspected.PoolsFromAuras.Regen);
                }
                var run = new RunContext { Day = day, Player = player.Side, Opponent = opponent.Side };
                runs.Add(new CombatEngine(run, rules, 1000 + seed).Run());
                // The trace only samples frames where something moved, so read the sides themselves.
                endHealth.Add((player.Side.Health, opponent.Side.Health));
                // Quest counters a fight moves stay with the run (Cooking Mallet counts uses).
                foreach (var (key, card) in player.ByKey)
                    foreach (var (type, gain) in card.CombatGains)
                        if (gain != 0 && card.IsQuestCounter(type))
                        {
                            var gains = questGains.TryGetValue(key, out var g) ? g : questGains[key] = new();
                            gains[type.ToString()] = gains.GetValueOrDefault(type.ToString()) + gain / (double)seeds;
                        }
            }
            output.WriteLine(JsonConvert.SerializeObject(new
            {
                fight_id = (string?)fight["fight_id"],
                seeds,
                player_win_rate = runs.Count(r => r.Winner == "player") / (double)runs.Count,
                winners = runs.GroupBy(r => r.Winner).ToDictionary(g => g.Key, g => g.Count()),
                end_ms = Spread(runs.Select(r => (double)r.ElapsedMs)),
                // seed 0's causal ledger, [ms, kind, source, target, amount, detail] with cards by
                // their live key, for following one card's numbers through a fight.
                interactions = args.Contains("--interactions")
                    ? Interactions(runs[0], player!, opponent!)
                    : null,
                // Per seed: winner, length and crits landed by each side, to tell an unlucky live
                // draw from a rule gap.
                per_seed = runs.Select(r => new object[] { r.Winner, r.ElapsedMs, r.PlayerCrits, r.OpponentCrits }),
                player_hp = Spread(endHealth.Select(h => (double)h.Player)),
                opponent_hp = Spread(endHealth.Select(h => (double)h.Opponent)),
                cards = CardStats(runs, player!, opponent!),
                // seed 0's health over time, sampled every second, to set against the server's frames.
                hp_series = runs[0].Trace.GroupBy(t => t.Ms / 1000).Select(g => g.Last())
                    .Select(t => new[] { t.Ms, t.Player.Hp, t.Opponent.Hp }),
                // seed 0's actions frame by frame, [frame, source, action, target] with cards by
                // their live key, to line up with the Events of the server's frames.
                timeline = Timeline(runs[0], player!, opponent!),
                timelines = args.Contains("--timelines") ? runs.Select(r => Timeline(r, player!, opponent!)) : null,
                // Each seed's pools on every frame that moved, [frame, hp, shield, burn, poison, regen]
                // for the player then the opponent, to set against the server's Player/OpponentUpdates.
                pools = args.Contains("--timelines")
                    ? runs.Select(r => r.Frames.Select(p => new[] { p.Ms / 50 }.Concat(p.Pools)))
                    : null,
                unsupported = runs.SelectMany(r => r.Coverage.Unsupported_)
                    .GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => Math.Round(g.Sum(kv => kv.Value) / (double)runs.Count, 2)),
                transforms = new
                {
                    player = runs.Average(r => r.Events.Count(e => e.Kind == "transform" && e.Side == 0)),
                    opponent = runs.Average(r => r.Events.Count(e => e.Kind == "transform" && e.Side == 1)),
                },
                skill_actions = runs.Last().EffectExecutions.Where(e => e.SourceKey.Contains("/skill/"))
                    .GroupBy(e => e.SourceKey + " " + e.Action).ToDictionary(g => g.Key, g => g.Count()),
                // Skill counters after the last seed's fight (Custom_* flags such as "first time").
                skill_state = player!.Side.Skills.Concat(opponent!.Side.Skills).Select(s => new
                {
                    name = s.Name,
                    custom = s.KnownAttributes.Where(a => a.ToString().StartsWith("Custom"))
                        .ToDictionary(a => a.ToString(), a => s.GetAttributeValue(a)),
                }),
                attribute_differences = new { player = inspectPlayer.Differences, opponent = inspectOpponent.Differences },
                quest_gains = questGains,
                missing = new { player = Missing(repo, (JObject)fight["player"]!), opponent = Missing(repo, (JObject)fight["opponent"]!) },
            }));
        }
        return 0;
    }

    private static Built Build(CardRepository repo, JObject board, ECombatantId id, string label)
    {
        var attrs = ((JObject?)board["attrs"])?.Properties().ToDictionary(p => p.Name, p => (int)p.Value) ?? new();
        var healthMax = attrs.GetValueOrDefault("HealthMax", attrs.GetValueOrDefault("Health", 1000));
        var side = new Combatant
        {
            CombatantId = id,
            Label = label,
            Hero = Enum.TryParse<EHero>((string?)board["hero"], out var hero) ? hero : EHero.Common,
            HealthMax = healthMax,
            Health = healthMax,
            // Regeneration earned during the run (3 to 24 on Vanessa, 57 on one
            // opponent) is on the hero, not on any card.
            Regen = attrs.GetValueOrDefault("HealthRegen"),
        };
        // Everything else on the hero (Income, Gold, Level, damage reduction, Rage and Tempo
        // thresholds...) is read by cards: Ring King Gauntlets deals its Income in damage.
        // Health and regeneration have fields of their own; the pools start empty.
        var heroLive = new Dictionary<EPlayerAttributeType, int>();
        foreach (var (name, value) in attrs)
            if (Enum.TryParse<EPlayerAttributeType>(name, out var type) && !CombatPools.Contains(type))
                side.Extra[type] = heroLive[type] = value;
        var keys = new Dictionary<int, string>();
        var differences = new List<object>();
        var pending = new List<(CardInstance, JObject, string?, string)>();
        var byKey = new Dictionary<string, CardInstance>();
        var skillSlot = 0;
        foreach (var card in (JArray)board["cards"]!)
        {
            var template = Guid.Parse((string)card["id"]!);
            var tier = Enum.TryParse<ETier>((string?)card["tier"], out var t) ? t : ETier.Bronze;
            var enchant = Enum.TryParse<EEnchantmentType>((string?)card["ench"], out var e) ? (EEnchantmentType?)e : null;
            if ((string?)card["type"] == "Skill")
            {
                if (!repo.Skills.TryGetValue(template, out var skill)) continue;
                // The engine names skills 100 + their index in interactions and effect logs.
                keys[100 + side.Skills.Count] = (string?)card["key"] ?? "";
                side.Skills.Add(new CardInstance(skill, tier, null, (EContainerSocketId)Math.Min(skillSlot++, 9)) { Owner = side });
                continue;
            }
            if ((string?)card["type"] == "SocketEffect")
            {
                // Cooler, Stove, the Notes: bound to their socket, not to the item on it. The
                // engine names them 300 + socket.
                if (!repo.SocketEffects.TryGetValue(template, out var effect)) continue;
                var at = (EContainerSocketId)Math.Clamp((int?)card["pos"] ?? 0, 0, 9);
                var bound = new CardInstance(effect, tier, null, at);
                side.AddSocketEffect(bound, at);
                keys[300 + (int)at] = (string?)card["key"] ?? "";
                byKey[(string?)card["key"] ?? ""] = bound;
                if (card["attributes"] is JObject effectLive)
                    pending.Add((bound, effectLive, (string?)card["key"], effect.InternalName));
                continue;
            }
            if ((int?)card["zone"] != 0 || !repo.Items.TryGetValue(template, out var item)) continue;
            var socket = (EContainerSocketId)Math.Clamp((int?)card["pos"] ?? 0, 0, 9);
            var instance = new CardInstance(item, tier, enchant, socket) { Owner = side };
            side.HandInventory.AddItem(instance, socket, true);
            keys[(int)socket] = (string?)card["key"] ?? "";
            byKey[(string?)card["key"] ?? ""] = instance;
            if (card["attributes"] is JObject live)
                pending.Add((instance, live, (string?)card["key"], item.InternalName));
        }
        return new Built(side, keys, differences) { Pending = pending, ByKey = byKey, HeroLive = heroLive, LiveMax = side.HealthMax, LiveRegen = side.Regen };
    }

    private static readonly HashSet<EPlayerAttributeType> CombatPools = new()
    {
        EPlayerAttributeType.Health, EPlayerAttributeType.HealthMax, EPlayerAttributeType.HealthRegen,
        EPlayerAttributeType.Shield, EPlayerAttributeType.Burn, EPlayerAttributeType.Poison, EPlayerAttributeType.Tempo,
        EPlayerAttributeType.Rage, EPlayerAttributeType.Enraged, EPlayerAttributeType.EnragedDuration,
    };

    // Live values that are fight state, not board state.
    private static readonly HashSet<string> Runtime = new()
        { "Ammo", "Cooldown", "Haste", "Slow", "Freeze", "Charge", "Flying" };

    // Value the run built up on a card (Abacus 16, Heirlooms 14, where the template has none).
    // Cards read it in a fight: Abacus hands its value to its neighbours, Heirlooms shields for
    // its value, Hammock gains Max Health equal to its neighbours' value. The board snapshot
    // gives it before the card's own value auras (Abacus is 16 there and 31 from frame 0, its
    // +15 aura on top), so it is matched against the value derived without auras, and it is not
    // listed as a difference: every card has one.
    private static readonly HashSet<ECardAttributeType> Prices = new()
        { ECardAttributeType.BuyPrice, ECardAttributeType.SellPrice };

    /// <summary>
    /// One pass of live attributes against what the engine derives once auras are
    /// folded. Each difference is corrected on the inspected card and added to the
    /// side's net correction; returns whether anything moved.
    /// </summary>
    private static bool Compare(Built side)
    {
        var moved = false;
        void Move(string? key, string name, ECardAttributeType type, int real, int derived, int delta)
        {
            var id = (key ?? "", name, type);
            var (_, first, total) = side.Solved.TryGetValue(id, out var seen) ? seen : (real, derived, 0);
            side.Solved[id] = (real, first, total + delta);
            moved = true;
        }
        foreach (var (instance, live, key, name) in side.Pending)
        {
            foreach (var property in live.Properties())
            {
                if (Runtime.Contains(property.Name) || property.Name == "CooldownMax"
                    || !Enum.TryParse<ECardAttributeType>(property.Name, out var type)) continue;
                var real = (int)property.Value;
                var derived = (instance.GetAttributeValue(type) ?? 0)
                              - (Prices.Contains(type) ? instance.AuraAttributes.GetValueOrDefault(type) : 0);
                if (real == derived) continue;
                // A card without Multicast uses once; the live board spells that 1.
                if (type == ECardAttributeType.Multicast && Math.Max(1, real) == Math.Max(1, derived)) continue;
                instance.Override(type, instance.BaseAttributes.GetValueOrDefault(type) + real - derived);
                Move(key, name, type, real, derived, real - derived);
            }
            // The live CooldownMax is the cooldown the card runs on, flat and percent reduction
            // already taken off (Fang: 3000 printed, 25% off, 2250 live), while the engine keeps
            // the printed value and reduces it as it runs. Correcting the printed value by the
            // live difference took the reduction off twice. Solve for the printed value whose
            // reduced cooldown is the live one instead. The server reduces in floating point and
            // lands 1 ms low (6000 at 5% is 5699), which is not a difference.
            if (live["CooldownMax"] is not { } liveCooldown || (int)liveCooldown <= 0) continue;
            var wanted = (int)liveCooldown;
            var resolved = CombatEngine.EffectiveCooldown(instance, 50);
            if (Math.Abs(wanted - resolved) <= 1) continue;
            var total = 0;
            for (var pass = 0; pass < 16; pass++)
            {
                var step = wanted - CombatEngine.EffectiveCooldown(instance, 50);
                if (step == 0) break;
                instance.Override(ECardAttributeType.CooldownMax,
                    instance.BaseAttributes.GetValueOrDefault(ECardAttributeType.CooldownMax) + step);
                total += step;
            }
            if (total != 0) Move(key, name, ECardAttributeType.CooldownMax, wanted, resolved, total);
        }
        return moved;
    }

    /// <summary>
    /// The hero's live attributes include its own side's auras. Solved like the cards: move the
    /// base until base and auras give the live value. Taking off what the auras add to the live
    /// value is enough for an aura that adds (Ring King Gauntlets' +1 Income), not for one that
    /// multiplies: Karst halves EnragedDurationMax, a monster carrying it shows 2500 and enrages
    /// for 2500 ms live; 2500 less the 1250 it takes off 2500 enraged it for 1875.
    /// </summary>
    private static bool CompareHero(Built side)
    {
        var moved = false;
        foreach (var (type, value) in side.HeroLive)
        {
            var derived = side.Side.Extra.GetValueOrDefault(type) + side.Side.AuraExtra.GetValueOrDefault(type);
            if (derived == value) continue;
            side.Side.Extra[type] = side.Side.Extra.GetValueOrDefault(type) + value - derived;
            moved = true;
        }
        return side.Side.MoveBasesToward(side.LiveMax, side.LiveRegen) | moved;
    }

    /// <summary>The net corrections, and what the engine first derived for each.</summary>
    private static void Settle(Built side)
    {
        foreach (var ((key, name, type), (real, derived, delta)) in side.Solved)
        {
            if (delta == 0) continue;
            if (!Prices.Contains(type))
                side.Differences.Add(new { key, name, attribute = type.ToString(), real, derived });
            side.Corrections.Add((key, type, delta));
        }
    }

    private static void Correct(Built side, List<(string Key, ECardAttributeType Type, int Delta)> corrections)
    {
        foreach (var (key, type, delta) in corrections)
            if (side.ByKey.TryGetValue(key, out var card))
                card.Override(type, card.BaseAttributes.GetValueOrDefault(type) + delta);
    }

    /// <summary>
    /// Which card a record from a socket belongs to. Endpoints are by socket, and a transform
    /// puts a new card in the old one's socket, so from the frame after a spawn the socket's
    /// records are the new card's. Spawned cards are keyed by side and name
    /// ("spawn:player:Virus"): the server gives each a fresh id the sandbox cannot know, so
    /// fight_check sums the server's side by the same key.
    ///
    /// reference averaged timeline does not split them: it reports what a transformed card
    /// did under the instance it replaced (a Recycling Bin turns each small Potion into another
    /// on use, and every Potion socket shows 9 uses there, not 1). So --dummy, which is only
    /// for diff.py, keeps every record with its socket.
    /// </summary>
    private static bool _keepSockets;

    private sealed class Occupants(CombatResult run, Built player, Built opponent)
    {
        private readonly ILookup<(int Side, int Slot), SpawnSample> _spawns =
            run.Spawns.Where(_ => !_keepSockets).ToLookup(s => (s.Side, s.Slot));

        public bool TryGet(int side, int slot, int frame, out string key)
        {
            var spawn = _spawns[(side, slot)].LastOrDefault(s => s.Frame < frame);
            if (spawn is not null)
            {
                key = $"spawn:{(side == 0 ? "player" : "opponent")}:{spawn.Name}";
                return true;
            }
            return (side == 0 ? player.KeyBySocket : opponent.KeyBySocket).TryGetValue(slot, out key!);
        }

        /// <summary>An engine endpoint, "side/kind/slot", or the endpoint itself when it is not a card.</summary>
        public string Key(string endpoint, int frame)
        {
            var parts = endpoint.Split('/');
            return parts.Length == 3 && int.TryParse(parts[0], out var side) && int.TryParse(parts[2], out var slot)
                   && TryGet(side, slot, frame, out var key)
                ? key
                : endpoint;
        }
    }

    private static object CardStats(List<CombatResult> runs, Built player, Built opponent)
    {
        var totals = new Dictionary<string, Dictionary<string, double>>();
        Dictionary<string, double> Stats(string key)
        {
            if (!totals.TryGetValue(key, out var stats)) totals[key] = stats = new();
            return stats;
        }
        foreach (var run in runs)
        {
            var at = new Occupants(run, player, opponent);
            foreach (var it in run.Interactions)
            {
                // Timed statuses by the card that received them, to set against the
                // server's per-frame Haste, Slow and Freeze on each card.
                if (it is { Kind: "card-attribute", Amount: > 0, Detail: "Haste" or "Slow" or "Freeze" }
                    && at.TryGet(it.Target.Side, it.Target.Slot, it.Ms / 50, out var receiver))
                {
                    var received = Stats(receiver);
                    received[it.Detail + "Received"] = received.GetValueOrDefault(it.Detail + "Received") + it.Amount;
                }
                if (it.Source.Slot < 0 || !at.TryGet(it.Source.Side, it.Source.Slot, it.Ms / 50, out var key)) continue;
                // What a card handed out: player statuses it applied (BurnApplied, PoisonApplied,
                // HealthRegenApplied), charge, and card attributes it gave (HasteGiven, SlowGiven...).
                var name = it.Kind == "damage" ? "DamageDone" : it.Kind == "heal" ? "HealAdded"
                    : it.Kind == "shield" ? "ShieldAdded"
                    : it.Kind == "player-attribute" && it.Amount > 0 && it.Detail != "Health" && it.Detail != "Shield" ? it.Detail + "Applied"
                    : it.Kind == "charge" ? "ChargeGiven"
                    : it.Kind == "card-attribute" && it.Amount > 0 ? it.Detail + "Given" : null;
                if (name == null) continue;
                var stats = Stats(key);
                stats[name] = stats.GetValueOrDefault(name) + it.Amount;
            }
            // A skill never "fires". The server counts each run of one of its abilities instead,
            // targets or not, leaving out Immediate abilities (the "first time" counters such as
            // Quick Freeze's Custom_0; Hardly Workin' bumps its counter at Medium and that one
            // counts) and frame 0, where fight-start abilities run (Lash Out poisons, 0 uses).
            // Over the recordings this matches every skill whose abilities all reached something.
            foreach (var execution in run.AbilityExecutions)
            {
                var parts = execution.SourceKey.Split('/');
                if (execution.Frame == 0 || execution.Priority == EEffectPriority.Immediate
                    || parts.Length != 3 || parts[1] != "skill"
                    || !at.TryGet(int.Parse(parts[0]), int.Parse(parts[2]), execution.Frame, out var key)) continue;
                var stats = Stats(key);
                stats["UseCount"] = stats.GetValueOrDefault("UseCount") + 1;
            }
            foreach (var ev in run.Events.Where(e => e.Kind == "activate" && e.Slot >= 0 && e.Slot < 100))
            {
                if (!at.TryGet(ev.Side, ev.Slot, ev.Ms / 50, out var key)) continue;
                var stats = Stats(key);
                stats["Activations"] = stats.GetValueOrDefault("Activations") + 1;
            }
            var firstUse = new HashSet<string>();
            foreach (var ev in run.Events.Where(e => e.Kind == "use" && e.Slot < 100))
            {
                if (ev.Slot < 0 || !at.TryGet(ev.Side, ev.Slot, ev.Ms / 50, out var key)) continue;
                var stats = Stats(key);
                stats["UseCount"] = stats.GetValueOrDefault("UseCount") + 1;
                // Summed over the runs that used it; divided by those runs below.
                if (firstUse.Add(key))
                {
                    stats["FirstUseMs"] = stats.GetValueOrDefault("FirstUseMs") + ev.Ms;
                    stats["FirstUseRuns"] = stats.GetValueOrDefault("FirstUseRuns") + 1;
                }
            }
        }
        return totals.ToDictionary(k => k.Key, k => k.Value.Where(s => s.Key != "FirstUseRuns").ToDictionary(s => s.Key,
            s => s.Key == "FirstUseMs" ? Math.Round(s.Value / k.Value["FirstUseRuns"]) : Math.Round(s.Value / runs.Count, 2)));
    }

    private static IEnumerable<object[]> Timeline(CombatResult run, Built player, Built opponent)
    {
        // Effect endpoints are "side/kind/slot" for cards and "player"/"opponent" for heroes;
        // a socket's records after a transform are the spawned card's.
        var at = new Occupants(run, player, opponent);
        var uses = run.Events.Where(e => e.Kind == "use" && e.Slot >= 0)
            .Select(e => (Frame: e.Ms / 50, Source: at.Key($"{e.Side}/item/{e.Slot}", e.Ms / 50), Action: "Use", Target: ""));
        // Transforms are not effect executions; the target is the card that was replaced (the
        // replacement keeps the socket).
        var transforms = run.Events.Where(e => e.Kind == "transform" && e.Slot >= 0)
            .Select(e => (Frame: e.Ms / 50, Source: "", Action: "CardTransform", Target: at.Key($"{e.Side}/item/{e.Slot}", e.Ms / 50)));
        return run.EffectExecutions.Select(e => (e.Frame, Source: at.Key(e.SourceKey, e.Frame), e.Action, Target: at.Key(e.TargetKey, e.Frame)))
            .Concat(uses).Concat(transforms).OrderBy(e => e.Frame)
            .Select(e => new object[] { e.Frame, e.Source, e.Action, e.Target });
    }

    private static IEnumerable<object[]> Interactions(CombatResult run, Built player, Built opponent)
    {
        var at = new Occupants(run, player, opponent);
        string Key(InteractionEndpoint e, int ms) =>
            e.Kind == "pool" ? (e.Side == 0 ? "player" : "opponent")
            : at.TryGet(e.Side, e.Slot, ms / 50, out var key) ? key : $"{e.Side}/{e.Kind}/{e.Slot}";
        return run.Interactions.Select(i => new object[]
            { i.Ms, i.Kind, Key(i.Source, i.Ms), Key(i.Target, i.Ms), i.Amount, i.Detail });
    }

    private static List<string> Missing(CardRepository repo, JObject board) =>
        ((JArray)board["cards"]!).Where(c => !((string?)c["type"] switch
            {
                "Skill" => repo.Skills.ContainsKey(Guid.Parse((string)c["id"]!)),
                "SocketEffect" => repo.SocketEffects.ContainsKey(Guid.Parse((string)c["id"]!)),
                _ => repo.Items.ContainsKey(Guid.Parse((string)c["id"]!)),
            }))
            .Select(c => (string?)c["key"] ?? "").ToList();

    private static object Spread(IEnumerable<double> values)
    {
        var list = values.OrderBy(v => v).ToList();
        return new { mean = Math.Round(list.Average(), 1), min = list.First(), max = list.Last() };
    }
}
