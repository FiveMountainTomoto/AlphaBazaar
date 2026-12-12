using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Run-long gains of a pool's boards, read off the boards themselves.
///
///   pool-gains --ghosts FULL.jsonl --out POOL.jsonl [--dump rows.tsv] [--threads 8] [--limit n] [--leave ID:ATTRIBUTE,...]
///
/// FULL.jsonl is tools/s20/convert_pool.py --live --full: each card's live attributes and tags at combat start and the
/// hero's attributes. Every board is built from templates (tier, enchantment, sockets, socket effects, skills, Tiny,
/// hero attributes), its auras are folded as the snapshot has them, and each attribute's live value is solved for the
/// one number per card that, put under the auras, gives it (Gauss-Seidel, one attribute at a time, the fold's own
/// response measured, so an aura that doubles gets half). What is left over after the auras is the card's gain, so an
/// aura is never in it. Written as "gains" per card (the same map GhostPool.Grow reads for captured boards), "taught"/"taughtHidden"
/// (types the card has beyond its own and its board's auras) and "heroAttrs" (hero attributes less its own auras).
///
/// The snapshot: before the fight's first effect (no Haste, Slow, Freeze, Flying, Burn, Poison, Shield, Tempo or Rage
/// on any board) and without auras that work only in combat, so those are left out of the fold (CombatOnly).
/// Left unfitted, with the reason in the dump: what an own aura that reads the opponent writes (EnemyRead, and the
/// cooldown it moves), what an opponent's aura may have written (EnemyWrite, Detect), the fight's state (FightState),
/// and what --leave names (a card's number that another catalog printed differently: Inspired Rage's Custom_0 in the previous one).
/// </summary>
public static class PoolGains
{
    /// <summary>A fight's state, not the card's (RunSimulator.FightState; Ammo follows AmmoMax, Tiny is the board's).</summary>
    private static readonly HashSet<ECardAttributeType> FightState = new()
    {
        ECardAttributeType.Cooldown, ECardAttributeType.Ammo, ECardAttributeType.Haste, ECardAttributeType.Slow,
        ECardAttributeType.Freeze, ECardAttributeType.Flying, ECardAttributeType.Heated, ECardAttributeType.Chilled,
        ECardAttributeType.CooldownDisabled,
    };

    /// <summary>What was paid for the card, discounts included: no card reads it in a fight (Coupon, the partner skills,
    /// Merchant Club and the tickets read it between fights).</summary>
    private const ECardAttributeType Paid = ECardAttributeType.BuyPrice;

    /// <summary>Hero attributes that are the fight's, or the server's own switch for Tempo (a side that runs none
    /// carries -999999999; the engine asks the cards itself, RunsTempo).</summary>
    private static readonly HashSet<string> HeroSkipped = new()
        { "Health", "HealthMax", "Shield", "Burn", "Poison", "Tempo", "Rage", "Enraged", "EnragedDuration", "Joy" };

    private static readonly HashSet<string> LeftOut = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ECardAttributeType[] Types = Enum.GetValues<ECardAttributeType>();

    private static readonly Regex Opponent = new("\"(TargetMode|TargetSection)\":\"(\\w*Opponent\\w*|All(Boards|Hands)\\w*)\"");
    private static readonly ConcurrentDictionary<TCardAura, bool> Reads = new();
    private static readonly JsonSerializerSettings Json = new()
        { ReferenceLoopHandling = ReferenceLoopHandling.Ignore, Converters = { new StringEnumConverter() } };

    /// <summary>Whether what an own aura gives (its prerequisites, value, or who of its targets) depends on the opponent.</summary>
    private static bool ReadsOpponent(TCardAura aura) => Reads.GetOrAdd(aura, a =>
    {
        var o = JObject.Parse(JsonConvert.SerializeObject(a, Json));
        return Opponent.IsMatch((o["Prerequisites"]?.ToString(Formatting.None) ?? "") + (o["Action"]?["Value"]?.ToString(Formatting.None) ?? "")
                                + (o["Action"]?["Target"]?["Conditions"]?.ToString(Formatting.None) ?? ""));
    });

    private sealed class Fit
    {
        public required CardInstance Card;
        public required JObject Row;
        public int Zone, Place;
        public Dictionary<ECardAttributeType, int> Live = new();
        public Dictionary<ECardAttributeType, int> Bare = new();   // the engine's value before any gain
        public Dictionary<ECardAttributeType, string> Left = new(); // not fitted: reason
        public Dictionary<ECardAttributeType, int> Gains = new();
    }

    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        if (args.Contains("--mirror")) return Mirror(repo, Arg);
        if (Arg("--trace") is { } keys) return Trace(repo, Arg("--ghosts")!, keys.Split(',').ToHashSet());
        var lines = File.ReadLines(Arg("--ghosts")!).Where(l => !string.IsNullOrWhiteSpace(l)).Take(int.TryParse(Arg("--limit"), out var limit) ? limit : int.MaxValue).ToList();
        var threads = new ParallelOptions { MaxDegreeOfParallelism = int.TryParse(Arg("--threads"), out var t) ? t : 8 };
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => 1);
        foreach (var name in Arg("--leave")?.Split(',') ?? Array.Empty<string>()) LeftOut.Add(name);
        var enemies = lines.Select(l => GhostPool.Parse(JObject.Parse(l))).ToList();
        var output = new string[lines.Count];
        var dumps = new string[lines.Count];
        Parallel.For(0, lines.Count, threads, i => (output[i], dumps[i]) = Board(repo, i, lines[i], Enumerable.Range(1, 4).Select(k => enemies[(i + k * enemies.Count / 5) % enemies.Count]).ToList()));
        File.WriteAllLines(Arg("--out")!, output);
        if (Arg("--dump") is { } dump)
            File.WriteAllText(dump, "board\tday\tzone\tplace\tcard\tattr\tlive\tbare\tgain\tafter\tleft\n" + string.Concat(dumps));
        Console.WriteLine($"pool-gains: {lines.Count} boards -> {Arg("--out")}");
        return 0;
    }

    private static (string Line, string Dump) Board(CardRepository repo, int index, string line, List<GhostPool.Board> enemies)
    {
        var row = JObject.Parse(line);
        var board = GhostPool.Parse(row);
        var side = GhostPool.Build(repo, board, ECombatantId.Player, "player");
        // Not the dummy's Health 1000: the check's old dummy answered "the enemy has more Health".
        var other = new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = side.HealthMax, Health = side.HealthMax };
        var heroLive = (row["hero_live"] as JObject)?.Properties().ToDictionary(p => p.Name, p => (int)p.Value) ?? new();
        var hero = new Dictionary<EPlayerAttributeType, int>();
        foreach (var (name, value) in heroLive)
            if (!HeroSkipped.Contains(name) && Math.Abs((long)value) < 100_000_000 && Enum.TryParse<EPlayerAttributeType>(name, out var type))
                if (type == EPlayerAttributeType.HealthRegen) side.Regen = value;
                else side.Extra[type] = hero[type] = value;
        // Max Health and regeneration as the snapshot shows them, own player auras included (Belt, Large Appetites,
        // Regenerative, Soul Ring...): solved for the hero's own below (Hero), as the other hero attributes are, and
        // written so (heroAttrs); GhostPool.Build gives them to the ghost and its auras fold on top.
        var (liveMax, liveRegen) = (heroLive.TryGetValue(nameof(EPlayerAttributeType.HealthMax), out var max) ? max : board.HealthMax,
                                    heroLive.GetValueOrDefault(nameof(EPlayerAttributeType.HealthRegen)));
        var engine = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = side, Opponent = other },
            new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true }, 1);
        engine.AuraFilter = (_, aura) => aura.WorksIn != EEffectWorksIn.CombatOnly;
        Fold(engine, side);

        // The engine card of each row: Build keeps the rows' order within items, skills and socket effects.
        var rows = ((JArray)row["cards"]!).OfType<JObject>().ToList();
        var fits = new List<Fit>();
        var (item, skill) = (0, 0);
        foreach (var (card, place) in rows.Select((c, n) => (c, n)))
        {
            card["gains"] = new JObject();
            var id = Guid.Parse((string)card["id"]!);
            var (zone, type) = ((int?)card["zone"] ?? 0, (string?)card["type"] ?? "Item");
            CardInstance? instance = zone == 0 && type == "Item" && repo.Items.ContainsKey(id) ? side.HandInventory.Cards[item++]
                : zone == 1 && type == "Skill" && repo.Skills.ContainsKey(id) ? side.Skills[skill++]
                : zone == 3 && type == "SocketEffect" ? side.SocketEffects.FirstOrDefault(e => (int)e.LeftSocketId!.Value == (int)card["pos"]!) : null;
            if (instance is null || card["live"] is not JObject live) continue;
            if (instance.TemplateId != id) throw new InvalidOperationException($"board {index} card {place}: {id} is not {instance.TemplateId}");
            var fit = new Fit { Card = instance, Row = card, Zone = zone, Place = place };
            foreach (var (name, value) in live)
                if (Enum.TryParse<ECardAttributeType>(name, out var attribute)) fit.Live[attribute] = (int)value!;
            fits.Add(fit);
        }

        // Types: the live card's beyond what the engine has once auras are folded. Quest counters first (what a
        // completed quest gives is the card's own data).
        foreach (var fit in fits)
            foreach (var (type, value) in fit.Live)
                if (fit.Card.IsQuestCounter(type)) Move(fit, type, value - (fit.Card.GetAttributeValue(type) ?? 0));
        Fold(engine, side);
        var tagNotes = new List<string>();
        for (var pass = 0; pass < 4; pass++)
        {
            var moved = false;
            foreach (var fit in fits)
            {
                foreach (var tag in Read<ECardTag>(fit.Row["tags"]).Where(tag => !fit.Card.Tags.Contains(tag)))
                    moved |= fit.Card.BaseTags.Add(tag) && Taught(fit.Row, "taught", tag.ToString());
                foreach (var tag in Read<EHiddenTag>(fit.Row["htags"]).Where(tag => !fit.Card.HiddenTags.Contains(tag)))
                    moved |= fit.Card.BaseHiddenTags.Add(tag) && Taught(fit.Row, "taughtHidden", tag.ToString());
            }
            if (!moved) break;
            Fold(engine, side);
        }
        foreach (var fit in fits.Where(f => f.Zone != 3 && f.Row["tags"] is JArray))
        {
            foreach (var tag in fit.Card.Tags.Except(Read<ECardTag>(fit.Row["tags"])))
                tagNotes.Add($"{index}\t{board.Day}\t{fit.Zone}\t{fit.Place}\t{fit.Card.Name}\tTAG:{tag}\t0\t1\t0\t1\tengine only");
            foreach (var tag in fit.Card.HiddenTags.Except(Read<EHiddenTag>(fit.Row["htags"])))
                tagNotes.Add($"{index}\t{board.Day}\t{fit.Zone}\t{fit.Place}\t{fit.Card.Name}\tHTAG:{tag}\t0\t1\t0\t1\tengine only");
            foreach (var key in new[] { "taught", "taughtHidden" })
                foreach (var tag in fit.Row[key] as JArray ?? new JArray())
                    tagNotes.Add($"{index}\t{board.Day}\t{fit.Zone}\t{fit.Place}\t{fit.Card.Name}\t{(key == "taught" ? "TAG" : "HTAG")}:{tag}\t1\t0\t1\t1\t");
        }

        // Hero attributes less what its own auras add; as the fit moves, so may they.
        bool Hero()
        {
            var moved = false;
            for (var pass = 0; pass < 8; pass++)
            {
                var now = false;
                foreach (var (type, value) in hero)
                    if (side.GetAttributeValue(type) is var have && have != value)
                    {
                        side.Extra[type] += value - (have ?? 0);
                        now = moved = true;
                    }
                if (side.MoveBasesToward(liveMax, liveRegen)) now = moved = true;
                if (!now) break;
                Fold(engine, side);
            }
            return moved;
        }
        Hero();
        foreach (var fit in fits)
            foreach (var type in Types)
                if (fit.Card.GetAttributeValue(type) is { } bare) fit.Bare[type] = bare - (fit.Card.IsQuestCounter(type) ? fit.Gains.GetValueOrDefault(type) : 0);

        foreach (var fit in fits)
        {
            foreach (var type in FightState) fit.Left[type] = "FightState";
            fit.Left[Paid] = "Paid";
            foreach (var type in Types)
                if (LeftOut.Contains($"{fit.Card.TemplateId}:{type}")) fit.Left[type] = "Catalog";
        }
        EnemyRead(repo, board, side, fits, enemies);
        // EnemyRead folded the side against its dummy opponents (a billion Health last): fold it again as the snapshot has it,
        // so nothing the solve reads first (and no hero aura) is that fold's.
        Fold(engine, side);
        EnemyWrite(fits);

        // Solve.
        int Value(Fit fit, ECardAttributeType type) => fit.Card.GetAttributeValue(type) ?? 0;
        bool Wrong(Fit fit, ECardAttributeType type)
        {
            if (fit.Left.ContainsKey(type)) return false;
            var (want, have) = (fit.Live.GetValueOrDefault(type), Value(fit, type));
            return want != have && !(type == ECardAttributeType.Multicast && Math.Max(1, want) == Math.Max(1, have));
        }
        var stuck = new HashSet<(Fit, ECardAttributeType)>();
        for (var pass = 0; pass < 12; pass++)
        {
            var moved = false;
            foreach (var type in SolveOrder)
                foreach (var fit in fits)
                {
                    // The live CooldownMax is the reduced one: what percent and flat reduction explain is theirs.
                    if (type == ECardAttributeType.CooldownMax && Math.Abs(fit.Live.GetValueOrDefault(type) - Value(fit, type)) <= 1) continue;
                    if (!Wrong(fit, type) || stuck.Contains((fit, type))) continue;
                    var before = Value(fit, type);
                    var want = fit.Live.GetValueOrDefault(type);
                    var step = want - before;
                    Move(fit, type, step);
                    Fold(engine, side);
                    var after = Value(fit, type);
                    // An aura multiplies it (or a floor holds it): scale by the response.
                    for (var k = 0; k < 6 && after != want && after != before; k++)
                    {
                        var scaled = (int)Math.Round((double)step * (want - before) / (after - before));
                        if (scaled == step) break;
                        var previous = step;
                        Move(fit, type, scaled - step);
                        step = scaled;
                        Fold(engine, side);
                        var next = Value(fit, type);
                        if (Math.Abs(next - want) >= Math.Abs(after - want) && next != want)
                        {
                            // Not nearer: back to the step that gave after (it used to keep the worse one, and after wrongly said it was the better).
                            Move(fit, type, previous - step);
                            step = previous;
                            Fold(engine, side);
                            break;
                        }
                        after = next;
                    }
                    if (Math.Abs(after - want) >= Math.Abs(before - want))
                    {
                        // No value of its own gives it (a floor, a multiplier's odd product): leave it as it was.
                        Move(fit, type, -step);
                        Fold(engine, side);
                        stuck.Add((fit, type));
                        continue;
                    }
                    moved = true;
                }
            if (Hero()) moved = true;
            if (!moved) break;
            stuck.Clear();
        }

        // Written: gains per card, taught types, hero attributes.
        var dump = new System.Text.StringBuilder();
        foreach (var fit in fits)
        {
            var gains = new JObject(fit.Gains.Where(g => g.Value != 0 || Held(fit, g.Key)).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal)
                                        .Select(g => new JProperty(g.Key.ToString(), g.Value)));
            if (fit.Live.GetValueOrDefault(ECardAttributeType.Tiny) > 0) gains[nameof(ECardAttributeType.Tiny)] = 1;
            fit.Row["gains"] = gains;
            foreach (var type in Types)
            {
                var (live, bare, after, gain) = (fit.Live.GetValueOrDefault(type), fit.Bare.GetValueOrDefault(type), Value(fit, type), fit.Gains.GetValueOrDefault(type));
                if (type == ECardAttributeType.Multicast && live == 1 && bare == 0) bare = after == 0 ? 1 : 0;
                if (type == ECardAttributeType.Multicast && live == 1 && after == 0) after = 1;
                if (live != bare || live != after || gain != 0)
                    dump.Append($"{index}\t{board.Day}\t{fit.Zone}\t{fit.Place}\t{fit.Card.Name}\t{type}\t{live}\t{bare}\t{gain}\t{after}\t{fit.Left.GetValueOrDefault(type)}\n");
            }
        }
        foreach (var note in tagNotes) dump.Append(note).Append('\n');
        foreach (var (type, value) in hero)
            if (side.GetAttributeValue(type) != value || side.Extra[type] != value)
                dump.Append($"{index}\t{board.Day}\t9\t0\t{board.Hero}\tHERO:{type}\t{value}\t{side.Extra[type]}\t0\t{side.GetAttributeValue(type)}\t\n");
        // live, own (written), with the auras (must be live): a row for every board whose own auras move them.
        if (side.HealthMax != liveMax || side.EffectiveHealthMax != liveMax)
            dump.Append($"{index}\t{board.Day}\t9\t0\t{board.Hero}\tHERO:HealthMax\t{liveMax}\t{side.HealthMax}\t0\t{side.EffectiveHealthMax}\t\n");
        if (side.Regen != liveRegen || side.EffectiveRegen != liveRegen)
            dump.Append($"{index}\t{board.Day}\t9\t0\t{board.Hero}\tHERO:HealthRegen\t{liveRegen}\t{side.Regen}\t0\t{side.EffectiveRegen}\t\n");
        var heroAttrs = new JObject(hero.Keys.OrderBy(k => k.ToString(), StringComparer.Ordinal).Select(k => new JProperty(k.ToString(), side.Extra[k])));
        heroAttrs[nameof(EPlayerAttributeType.HealthMax)] = side.HealthMax;
        if (side.Regen != 0) heroAttrs[nameof(EPlayerAttributeType.HealthRegen)] = side.Regen;
        row["heroAttrs"] = heroAttrs;
        row.Remove("hero_live");
        foreach (var card in rows) { card.Remove("tags"); card.Remove("htags"); }
        return (row.ToString(Formatting.None), dump.ToString());
    }

    /// <summary>Value and counters first (much is written from them), the cooldown and the Tempo cost after the reductions that move them.</summary>
    private static readonly ECardAttributeType[] SolveOrder = Types
        .OrderBy(t => t is ECardAttributeType.SellPrice or ECardAttributeType.BuyPrice ? 0
                      : t.ToString().StartsWith("Custom_", StringComparison.Ordinal) ? 1
                      : t is ECardAttributeType.CooldownMax or ECardAttributeType.TempoCost ? 3 : 2).ToArray();

    /// <summary>The auras, every card loaded as a fight starts it (CombatEngine.Run; live Ammo is AmmoMax on 5,933 of 5,933):
    /// Dive Weights' and Shuriken's shots and Nesting Doll's amounts are written from the Ammo.</summary>
    internal static void Fold(CombatEngine engine, Combatant side)
    {
        for (var pass = 0; pass < 4; pass++)
        {
            engine.FoldAurasForInspection();
            var moved = false;
            foreach (var card in side.HandInventory.Cards)
                if (card.HasAmmoAttribute && card.GetAttributeValue(ECardAttributeType.AmmoMax) is { } full && card.Ammo != full)
                {
                    card.Ammo = full;
                    moved = true;
                }
            if (!moved) return;
        }
    }

    private static void Move(Fit fit, ECardAttributeType type, int delta)
    {
        if (delta == 0) return;
        fit.Gains[type] = fit.Gains.GetValueOrDefault(type) + delta;
        fit.Card.Nudge(type, delta);
    }

    /// <summary>An amount of 0 that auras write to because the card has it (CardInstance.Holds).</summary>
    private static bool Held(Fit fit, ECardAttributeType type)
        => !fit.Card.BaseAttributes.ContainsKey(type) && fit.Card.AuraAttributes.GetValueOrDefault(type) != 0;

    private static bool Taught(JObject row, string key, string tag)
    {
        if (row[key] is not JArray list) row[key] = list = new JArray();
        list.Add(tag);
        return true;
    }

    private static IEnumerable<T> Read<T>(JToken? tags) where T : struct, Enum
        => (tags as JArray ?? new JArray()).Select(x => Enum.TryParse<T>((string?)x, out var tag) ? (T?)tag : null).Where(x => x is not null).Select(x => x!.Value);

    /// <summary>What an own aura gives may depend on the opponent, who is not recorded (Berserker's "the enemy has more
    /// Health", counts of enemy items): an attribute that differs between opponents at a fight's start (1 and a billion
    /// Health, no board; four boards of the pool at both) is left to the fight. The opponent's own auras are out of it.</summary>
    private static void EnemyRead(CardRepository repo, GhostPool.Board board, Combatant side, List<Fit> fits, List<GhostPool.Board> enemies)
    {
        if (!side.HandInventory.Cards.Concat(side.Skills).Concat(side.SocketEffects).Any(c => c.GetActiveAuras().Any(ReadsOpponent))) return;
        List<Dictionary<ECardAttributeType, int>>? first = null;
        foreach (var enemy in enemies.Cast<GhostPool.Board?>().Prepend(null))
        foreach (var health in new[] { 1, 1_000_000_000 })
        {
            var other = enemy is null ? new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody" }
                                      : GhostPool.Build(repo, enemy, ECombatantId.Opponent, "enemy");
            (other.Health, other.HealthMax) = (health, health);
            var engine = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = side, Opponent = other },
                new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true }, 1)
                { AuraFilter = (source, aura) => aura.WorksIn != EEffectWorksIn.CombatOnly && ReferenceEquals(source.Owner, side) };
            Fold(engine, side);
            var values = fits.Select(f => Types.ToDictionary(t => t, t => f.Card.GetAttributeValue(t) ?? 0)).ToList();
            first ??= values;
            for (var i = 0; i < fits.Count; i++)
                foreach (var type in Types)
                    if (values[i][type] != first[i][type]) fits[i].Left[type] = "EnemyRead";
        }
    }

    /// <summary>
    /// What an opponent's aura wrote into the snapshot. The data's auras on the other side's cards: cooldowns longer by a
    /// flat amount (Lethargy, Fort, Chronobarrier, Bonk), Charge / Haste / Slow / Freeze cut (Annexian Sabotage, Rate Limiter),
    /// Crit Chance off (Deadly Stopwatch, Iceberg, Foul Mushroom) or on (Crow's Nest, Deadly Trojan), weapons' Damage doubled (Glass Cannon).
    /// No run takes these down (the one run-phase cut is Optimization Protocol's flat second on a Core), so a value below the engine's
    /// is the opponent's and leaves the attribute out on the whole board; twice the Damage on every weapon of two or more is too.
    /// Crit Chance added by Crow's Nest or Trojan cannot be told from a gain.
    /// </summary>
    private static void EnemyWrite(List<Fit> fits)
    {
        int Diff(Fit f, ECardAttributeType type) => f.Left.ContainsKey(type) ? 0 : f.Live.GetValueOrDefault(type) - f.Bare.GetValueOrDefault(type);
        void Leave(params ECardAttributeType[] types)
        {
            foreach (var f in fits)
                foreach (var type in types) f.Left.TryAdd(type, "EnemyWrite");
        }
        var items = fits.Where(f => f.Zone == 0).ToList();
        if (items.Any(f => Diff(f, ECardAttributeType.FlatCooldownReduction) < 0 && !f.Card.Tags.Contains(ECardTag.Core))
            || items.Count(f => Diff(f, ECardAttributeType.FlatCooldownReduction) < 0) > 1)
            Leave(ECardAttributeType.FlatCooldownReduction, ECardAttributeType.CooldownMax);
        // Percent cooldown taken off by the opponent's Toxic Fuel or Harmonica (their auras on OpponentHand): no run and no own
        // card lowers it but One Shot, One Kill, an own aura the bare value has. It was fitted as a negative percent gain.
        if (items.Any(f => Diff(f, ECardAttributeType.PercentCooldownReduction) < 0))
            Leave(ECardAttributeType.PercentCooldownReduction, ECardAttributeType.CooldownMax);
        foreach (var type in new[] { ECardAttributeType.ChargeAmount, ECardAttributeType.HasteAmount, ECardAttributeType.SlowAmount, ECardAttributeType.FreezeAmount })
            if (fits.Any(f => f.Zone != 3 && Diff(f, type) < 0)) Leave(type);
        if (items.Any(f => Diff(f, ECardAttributeType.CritChance) < 0))
        {
            Leave(ECardAttributeType.CritChance);
            // Damage written from the lowered Crit Chance (Bread Knife) goes with it.
            foreach (var f in items.Where(f => Diff(f, ECardAttributeType.DamageAmount) < 0)) f.Left.TryAdd(ECardAttributeType.DamageAmount, "EnemyWrite");
        }
        var weapons = items.Where(f => f.Card.Tags.Contains(ECardTag.Weapon) && f.Bare.GetValueOrDefault(ECardAttributeType.DamageAmount) > 0).ToList();
        if (weapons.Count > 1 && weapons.All(f => f.Live.GetValueOrDefault(ECardAttributeType.DamageAmount) == 2 * f.Bare[ECardAttributeType.DamageAmount]))
            Leave(ECardAttributeType.DamageAmount);
    }

    /// <summary>
    /// --mirror --ghosts POOL.jsonl [--per-day 200] [--seeds 2] [--seed 1] [--threads 8] --out fights.tsv: each sampled board
    /// with its gains against itself with parts of them taken off, and against other same-day boards, each in both seats on fixed
    /// fight seeds. "full" all, "cards" gains and taught types without heroAttrs, "bare" neither (Tiny stays: it is the board's).
    /// Rows: day, pairing, share won by the first-named, fights.
    /// </summary>
    private static int Mirror(CardRepository repo, Func<string, string?> arg)
    {
        int Int(string key, int fallback) => int.TryParse(arg(key), out var v) ? v : fallback;
        var pool = GhostPool.Load(arg("--ghosts")!);
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => 1);
        var rules = new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        var rng = new Random(Int("--seed", 1));
        GhostPool.Board Strip(GhostPool.Board b, string what) => what == "full" ? b : b with
        {
            HeroAttributes = null,
            Cards = what == "cards" ? b.Cards : b.Cards.Select(c => c with
            {
                Tags = null, HiddenTags = null,
                Gains = c.Gains?.GetValueOrDefault(nameof(ECardAttributeType.Tiny)) > 0 ? new Dictionary<string, int> { ["Tiny"] = 1 } : null,
            }).ToList(),
        };
        var jobs = new List<(string Name, GhostPool.Board A, GhostPool.Board B, int Seed)>();
        foreach (var day in pool.Boards.GroupBy(b => b.Day).OrderBy(g => g.Key))
        {
            var boards = day.OrderBy(_ => rng.Next()).Take(Int("--per-day", 200)).ToList();
            for (var i = 0; i < boards.Count; i++)
            {
                var (own, other) = (boards[i], boards[(i + 1) % boards.Count]);
                for (var s = 0; s < Int("--seeds", 2); s++)
                    foreach (var (name, a, aw, b, bw) in new[]
                             {
                                 ("self full:bare", own, "full", own, "bare"), ("self full:cards", own, "full", own, "cards"),
                                 ("self cards:bare", own, "cards", own, "bare"), ("self bare:bare", own, "bare", own, "bare"),
                                 ("other full:bare", own, "full", other, "bare"), ("other bare:bare", own, "bare", other, "bare"),
                                 ("other full:full", own, "full", other, "full"),
                             })
                        jobs.Add((name, Strip(a, aw), Strip(b, bw), 10_000 + i * 31 + s));
            }
        }
        var won = new double[jobs.Count];
        Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", 8) }, k =>
        {
            var (_, a, b, seed) = jobs[k];
            bool Fight(GhostPool.Board x, GhostPool.Board y) => new CombatEngine(new RunContext
            {
                Day = (uint)a.Day, Player = GhostPool.Build(repo, x, ECombatantId.Player, "player"), Opponent = GhostPool.Build(repo, y, ECombatantId.Opponent, "ghost"),
            }, rules, seed).Run().Winner == "player";
            won[k] = ((Fight(a, b) ? 1 : 0) + (Fight(b, a) ? 0 : 1)) / 2.0;
        });
        using var output = new StreamWriter(arg("--out")!);
        output.WriteLine("day\tpairing\twon\tfights");
        foreach (var g in jobs.Select((j, k) => (j.A.Day, j.Name, Won: won[k])).GroupBy(x => (x.Day, x.Name)))
            output.WriteLine($"{g.Key.Day}\t{g.Key.Name}\t{g.Average(x => x.Won):F4}\t{2 * g.Count()}");
        foreach (var g in jobs.Select((j, k) => (j.Name, Won: won[k])).GroupBy(x => x.Name))
            Console.WriteLine($"{g.Key}: {g.Average(x => x.Won):F4} of {2 * g.Count()} fights");
        return 0;
    }

    /// <summary>--trace key,key --ghosts POOL.jsonl: per card and attribute that has a gain, printed + gain + auras = value, the auras that
    /// write it, and the live value of the row.</summary>
    private static int Trace(CardRepository repo, string path, HashSet<string> keys)
    {
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => 1);
        foreach (var row in File.ReadLines(path).Select(JObject.Parse).Where(r => keys.Contains((string)r["key"]!)))
        {
            var board = GhostPool.Parse(row);
            var side = GhostPool.Build(repo, board, ECombatantId.Player, "player");
            var other = new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = side.HealthMax, Health = side.HealthMax };
            var engine = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = side, Opponent = other },
                new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true }, 1);
            Fold(engine, side);
            Console.WriteLine($"board {board.Key} {board.Hero} day {board.Day}");
            var all = side.HandInventory.Cards.Concat(side.Skills).Concat(side.SocketEffects).ToList();
            var writes = all.SelectMany(s => s.GetActiveAuras().SelectMany(a => engine.AuraWrites(s, a).Select(w => (w.Card, w.Type, Source: s, Aura: a)))).ToLookup(w => (w.Card, w.Type));
            foreach (var (card, gains, live) in side.HandInventory.Cards.Zip(board.Items).Select(p => (p.First, p.Second.Gains, Live(row, 0, p.Second)))
                         .Concat(side.Skills.Zip(board.Skills).Select(p => (p.First, p.Second.Gains, Live(row, 1, p.Second)))))
                foreach (var (name, gain) in gains ?? new Dictionary<string, int>())
                    if (Enum.TryParse<ECardAttributeType>(name, out var type))
                        Console.WriteLine($"  {card.Name} {card.Tier} {card.Enchantment} {name}: printed {card.BaseAttributes.GetValueOrDefault(type)} + gain {gain} + auras {card.AuraAttributes.GetValueOrDefault(type)} = "
                            + $"{card.GetAttributeValue(type)}, live {live?[name] ?? 0} | " + string.Join("; ", writes[(card, type)].Select(w => $"{w.Source.Name} {(w.Aura.Action as TAuraActionCardModifyAttribute)?.Operation}")));
        }
        return 0;
    }

    private static JObject? Live(JObject row, int zone, GhostPool.Card card)
        => ((JArray)row["cards"]!).OfType<JObject>().FirstOrDefault(c => (int)c["zone"]! == zone && (int)c["pos"]! == card.Position && Guid.Parse((string)c["id"]!) == card.Id)?["live"] as JObject;
}
