using System.Collections.Concurrent;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Checks the combat engine on a pool of real boards that record their cards' live attributes
/// ("live" and "size" per card, tools/s20/convert_pool.py --live).
///
///   pool-check --ghosts pool.jsonl [--pairs 200] [--boards 2000] [--threads 8] [--seed 1] [--out report.json]
///              [--dump differences.tsv]
///   pool-check --ghosts pool.jsonl --prior   (the bot's prior read from the pool)
///
/// 1. Fights: --pairs random pairs of same-day boards, each fought in both orders; every
///    Coverage.Unsupported entry with its count and the cards that met it, and any exception.
/// 2. Start of fight: --boards boards built from templates (tier, enchantment, sockets, the board's
///    own player attributes, no gains), auras folded; each card's attributes against the live ones.
///    A live value is not only the card: it also carries what the run gave it. A difference some
///    copies of the card show and others do not is a gain; one every copy shows is the engine's
///    (or a gain every run gives), so the per-card table lists how many copies agree.
/// </summary>
public static class PoolCheck
{
    private sealed class Tally
    {
        public int Seen, Equal, EngineHigher;
        public readonly Dictionary<int, int> Deltas = new();
    }

    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int Int(string key, int fallback) => int.TryParse(Arg(key), out var n) ? n : fallback;
        var path = Arg("--ghosts")!;
        var threads = new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", 8) };
        GhostPool.GainsTable = null;
        var pool = GhostPool.Load(path);
        if (args.Contains("--prior"))
        {
            // --prior: what the bot's prior reads of the pool (hero boards, late targets, the day's most held cards' shares).
            foreach (var hero in pool.Boards.Select(b => b.Hero).Distinct().Order())
            {
                var prior = new Prior(pool, hero);
                Console.WriteLine($"prior {hero}: {prior.Boards.Count} boards, {prior.LateBoards.Count} late targets");
                foreach (var day in prior.Boards.Select(b => b.Day).Distinct().Order())
                    Console.WriteLine($"prior {hero} day {day}: " + string.Join(", ", repo.Items.Keys.Concat(repo.Skills.Keys)
                        .Select(id => (id, Share: prior.Share(id, day))).OrderByDescending(x => x.Share).Take(5).Select(x => $"{x.id} {x.Share:F4}")));
            }
            return 0;
        }
        var raw = File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => 1);
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        var rng = new Random(Int("--seed", 1));

        // ---- fights ----
        var pairs = new List<(int A, int B)>();
        foreach (var day in pool.Boards.Select((b, i) => (b, i)).GroupBy(p => p.b.Day).OrderBy(g => g.Key))
        {
            var indices = day.Select(p => p.i).ToArray();
            for (var k = 0; k < Int("--pairs", 200) && indices.Length > 1; k++)
            {
                var a = indices[rng.Next(indices.Length)];
                var b = indices[rng.Next(indices.Length)];
                if (a != b) pairs.Add((a, b));
            }
        }
        var coverage = new Coverage();
        var errors = new ConcurrentDictionary<string, int>();
        long fights = 0, firstSeat = 0, timeouts = 0, unclean = 0;
        Parallel.ForEach(pairs.SelectMany((p, k) => new[] { (p.A, p.B, k), (p.B, p.A, k) }), threads, f =>
        {
            try
            {
                var player = GhostPool.Build(repo, pool.Boards[f.Item1], ECombatantId.Player, "player");
                var opponent = GhostPool.Build(repo, pool.Boards[f.Item2], ECombatantId.Opponent, "ghost");
                var result = new CombatEngine(new RunContext { Day = (uint)pool.Boards[f.Item1].Day, Player = player, Opponent = opponent },
                                              rules, 1000 + f.k).Run();
                lock (coverage)
                {
                    coverage.MergeFrom(result.Coverage);
                    fights++;
                    if (result.Winner == "player") firstSeat++;
                    if (result.EndReason == EEndReason.Timeout) timeouts++;
                    if (!result.Coverage.IsClean) unclean++;
                }
            }
            catch (Exception e)
            {
                errors.AddOrUpdate(e.GetType().Name + " at " + (e.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "?"), 1, (_, n) => n + 1);
            }
        });
        Console.WriteLine($"fights {fights} ({pairs.Count} same-day pairs, both orders): player seat won {firstSeat}, "
                          + $"timeouts {timeouts}, fights with an unsupported entry {unclean}, exceptions {errors.Values.Sum()}");
        foreach (var (error, n) in errors.OrderByDescending(e => e.Value)) Console.WriteLine($"  EXCEPTION x{n} {error}");
        foreach (var (kind, n) in coverage.Unsupported_.OrderByDescending(k => k.Value))
            Console.WriteLine($"  UNSUPPORTED {kind} x{n}: "
                + string.Join(", ", coverage.UnsupportedCards.Where(c => c.Key.Kind == kind).OrderByDescending(c => c.Value)
                                            .Take(12).Select(c => $"{c.Key.Card} x{c.Value}")));

        // ---- start-of-fight attributes ----
        var perAttribute = new ConcurrentDictionary<ECardAttributeType, Tally>();
        var perCard = new ConcurrentDictionary<(string Card, ECardAttributeType Type), Tally>();
        var sample = Enumerable.Range(0, pool.Boards.Count).OrderBy(_ => rng.Next()).Take(Int("--boards", 2000)).ToList();
        // --dump PATH: every difference (board line, zone, card, attribute, live, engine).
        using var dump = Arg("--dump") is { } dumpPath ? new StreamWriter(dumpPath) : null;
        long cards = 0, cardsDiffering = 0, sizeSeen = 0, sizeWrong = 0;
        // The hero at the start: Max Health and regeneration with the own player auras folded, against the live ones (attrs).
        var heroes = new long[2, 4];  // [max, regen] x [boards, equal, with an own aura, of those equal]
        long doubled = 0;
        Parallel.ForEach(sample, threads, i =>
        {
            var board = pool.Boards[i];
            var rows = ((JArray)JObject.Parse(raw[i])["cards"]!).OfType<JObject>().ToList();
            var side = GhostPool.Build(repo, board, ECombatantId.Player, "player");
            var other = new Combatant { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = side.HealthMax, Health = side.HealthMax };
            var engine = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = side, Opponent = other }, rules, 1);
            PoolGains.Fold(engine, side);
            // Quest progress is the card's state (what its quests give is the card's own data), so it is taken
            // from the board; gains are not (a pool with "gains", pool-gains, has the progress in them).
            foreach (var (card, row) in rows.Where(r => (int?)r["zone"] == 0).Select(r => (side.HandInventory.Cards.FirstOrDefault(c => (int)c.LeftSocketId!.Value == (int)r["pos"]!), r)))
                foreach (var (name, value) in row["live"] as JObject ?? new JObject())
                    if (card is not null && row["gains"] is null && name.StartsWith("Quest_", StringComparison.Ordinal) && Enum.TryParse<ECardAttributeType>(name, out var quest))
                        card.Nudge(quest, (int)value!);
            PoolGains.Fold(engine, side);
            var attrs = JObject.Parse(raw[i])["attrs"] as JObject;
            foreach (var (k, have, live, aura) in new[]
                     {
                         (0, side.EffectiveHealthMax, (int?)attrs?["HealthMax"] ?? board.HealthMax, side.AuraExtra.GetValueOrDefault(EPlayerAttributeType.HealthMax)),
                         (1, side.EffectiveRegen, (int?)attrs?["HealthRegen"] ?? 0, side.AuraExtra.GetValueOrDefault(EPlayerAttributeType.HealthRegen)),
                     })
                lock (heroes)
                {
                    heroes[k, 0]++;
                    if (have == live) heroes[k, 1]++;
                    if (aura != 0) heroes[k, 2]++;
                    if (aura != 0 && have == live) heroes[k, 3]++;
                    if (aura != 0 && have - live == aura) doubled++;
                }
            var items = side.HandInventory.Cards.ToDictionary(c => (int)c.LeftSocketId!.Value, c => c);
            var skills = side.Skills.GroupBy(c => c.TemplateId).ToDictionary(g => g.Key, g => new Queue<CardInstance>(g));
            foreach (var row in rows)
            {
                if (row["live"] is not JObject live) continue;
                var zone = (int?)row["zone"] ?? 0;
                CardInstance? card = zone == 0 ? items.GetValueOrDefault((int)row["pos"]!)
                    : zone == 1 && skills.TryGetValue(Guid.Parse((string)row["id"]!), out var queue) && queue.Count > 0 ? queue.Dequeue() : null;
                if (card is null || card.TemplateId != Guid.Parse((string)row["id"]!)) continue;
                var differs = false;
                foreach (var type in Enum.GetValues<ECardAttributeType>())
                {
                    if (Skipped.Contains(type)) continue;
                    var name = type.ToString();
                    var wanted = (int?)live[name] ?? 0;
                    var have = card.GetAttributeValue(type) ?? (type == ECardAttributeType.Multicast && wanted == 1 ? 1 : 0);  // live lists the default shot
                    if (wanted == 0 && have == 0) continue;
                    if (wanted != have) differs = true;
                    if (wanted != have && dump is not null)
                        lock (dump) dump.WriteLine($"{i}\t{zone}\t{card.Name}\t{type}\t{wanted}\t{have}");
                    foreach (var tally in new[] { perAttribute.GetOrAdd(type, _ => new()), perCard.GetOrAdd((card.Name, type), _ => new()) })
                        lock (tally)
                        {
                            tally.Seen++;
                            if (wanted == have) tally.Equal++;
                            else tally.Deltas[wanted - have] = tally.Deltas.GetValueOrDefault(wanted - have) + 1;
                            if (have > wanted) tally.EngineHigher++;
                        }
                }
                Interlocked.Increment(ref cards);
                if (differs) Interlocked.Increment(ref cardsDiffering);
                if (zone == 0 && (int?)row["size"] is { } size)
                {
                    Interlocked.Increment(ref sizeSeen);
                    if (size != (int)card.Size) Interlocked.Increment(ref sizeWrong);
                }
            }
        });
        Console.WriteLine($"start of fight: {sample.Count} boards, {cards} cards compared, {cardsDiffering} "
                          + $"({100.0 * cardsDiffering / Math.Max(1, cards):F1}%) with any difference; board size wrong {sizeWrong} of {sizeSeen}");
        Console.WriteLine($"hero at the start: HealthMax equal to live on {heroes[0, 1]} of {heroes[0, 0]} boards ({heroes[0, 3]} of {heroes[0, 2]} with an own Max Health aura); "
                          + $"HealthRegen on {heroes[1, 1]} of {heroes[1, 0]} ({heroes[1, 3]} of {heroes[1, 2]} with an own regeneration aura); own aura counted twice on {doubled}");
        Console.WriteLine("attribute | compared | equal | mismatch% | engine higher");
        foreach (var (type, t) in perAttribute.OrderByDescending(p => p.Value.Seen - p.Value.Equal))
            Console.WriteLine($"  {type} | {t.Seen} | {t.Equal} | {100.0 * (t.Seen - t.Equal) / t.Seen:F1}% | {t.EngineHigher}");
        Console.WriteLine("card, attribute never equal (10+ copies), most copies first | copies | commonest live - engine");
        foreach (var (key, t) in perCard.Where(p => p.Value.Seen >= 10 && p.Value.Equal == 0).OrderByDescending(p => p.Value.Seen).Take(60))
            Console.WriteLine($"  {key.Card}, {key.Type} | {t.Seen} | {Common(t)}");
        Console.WriteLine("card, attribute where the engine is higher on 20%+ of 10+ copies | copies | higher | commonest live - engine");
        foreach (var (key, t) in perCard.Where(p => p.Value.Seen >= 10 && p.Value.EngineHigher * 5 >= p.Value.Seen && p.Value.Equal > 0)
                                        .OrderByDescending(p => p.Value.EngineHigher).Take(60))
            Console.WriteLine($"  {key.Card}, {key.Type} | {t.Seen} | {t.EngineHigher} | {Common(t)}");
        if (Arg("--out") is { } outPath)
            File.WriteAllText(outPath, new JObject
            {
                ["fights"] = fights, ["unclean"] = unclean, ["exceptions"] = errors.Values.Sum(),
                ["unsupported"] = JObject.FromObject(coverage.Unsupported_),
                ["cards"] = cards, ["cardsDiffering"] = cardsDiffering,
                ["perCard"] = new JArray(perCard.Select(p => new JObject
                {
                    ["card"] = p.Key.Card, ["attribute"] = p.Key.Type.ToString(), ["seen"] = p.Value.Seen,
                    ["equal"] = p.Value.Equal, ["higher"] = p.Value.EngineHigher,
                    ["deltas"] = new JObject(p.Value.Deltas.OrderByDescending(d => d.Value).Take(5).Select(d => new JProperty(d.Key.ToString(), d.Value))),
                })),
            }.ToString());
        return errors.IsEmpty ? 0 : 1;
    }

    private static string Common(Tally t)
        => string.Join(", ", t.Deltas.OrderByDescending(d => d.Value).Take(4).Select(d => $"{d.Key:+#;-#;0} x{d.Value}"));

    /// <summary>Not start-of-fight values of the card: its price (run phase) and the clock.</summary>
    private static readonly HashSet<ECardAttributeType> Skipped = new() { ECardAttributeType.BuyPrice, ECardAttributeType.SellPrice, ECardAttributeType.Cooldown };
}
