using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

/// <summary>
/// How much placement matters: for real boards of a hero, the win rate against same-day ghosts of
/// the board as the player placed it, and of random placements of the same items (random order,
/// random gaps, inside the span the player used; socket effects stay where they are). The best
/// random placement is picked on one set of opponents and re-scored on a fresh set (B), so
/// best_b is an honest estimate of what a search over placements buys.
///
///   placement-probe --ghosts PATH [--hero Vanessa] [--split train] [--vs 16] [--random 16]
///                   [--boards 400] [--min-day 3] [--climb] [--dummy] [--shard 0 --shards 1] --out probe.tsv
///
/// Read-only: nothing here changes how runs play.
/// </summary>
public static class PlacementProbe
{
    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int IntArg(string key, int fallback) => int.TryParse(Arg(key), out var v) ? v : fallback;
        var split = Arg("--split") ?? "train";
        var evalFrom = Arg("--eval-from");
        var hero = Arg("--hero") ?? "Vanessa";
        var vs = IntArg("--vs", 16);
        var randoms = IntArg("--random", 16);
        var maxBoards = IntArg("--boards", 400);
        var minDay = IntArg("--min-day", 3);
        var shards = IntArg("--shards", 1);
        var shard = IntArg("--shard", 0);
        var outPath = Arg("--out") ?? "probe.tsv";
        var climb = args.Contains("--climb");
        // --dummy: also reference output score of each layout (the board alone against an inert
        // dummy for 10 s, sandstorm off: damage + shield + heal + regen + lifesteal, 2 seeds).
        var dummy = args.Contains("--dummy");
        var dummyRules = new CombatRules
        {
            BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true,
            MaxCombatMs = 10_000, SandstormWarningMs = int.MaxValue, SandstormDamageStartMs = int.MaxValue,
        };
        var all = GhostPool.Load(Arg("--ghosts")!);
        bool InSplit(GhostPool.Board b) => (split == "eval" ? GhostPool.Evals(b, evalFrom) : GhostPool.Trains(b, evalFrom));
        var pool = all.Where(InSplit);
        var byDay = pool.Boards.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        int Cells(GhostPool.Card c) => Math.Max(1, c.Cells(repo));
        var mine = pool.Boards
            .Where(b => b.Hero == hero && all.Placed(b) && b.Day >= minDay
                        && b.Items.Count(c => repo.Items.ContainsKey(c.Id)) >= 3 && byDay[b.Day].Count >= 2 * vs)
            .ToList();
        var pick = new Random(12345);
        mine = mine.OrderBy(_ => pick.Next()).Take(maxBoards).ToList();
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        var rows = new string?[mine.Count];
        var started = DateTime.UtcNow;
        var indices = Enumerable.Range(0, mine.Count).Where(i => i % shards == shard).ToList();
        Parallel.ForEach(indices, new ParallelOptions { MaxDegreeOfParallelism = shards > 1 ? 1 : -1 }, i =>
        {
            var board = mine[i];
            var rng = new Random(7919 * (i + 1));
            var same = byDay[board.Day];
            var setA = Enumerable.Range(0, vs).Select(_ => same[rng.Next(same.Count)]).ToList();
            var setB = Enumerable.Range(0, vs).Select(_ => same[rng.Next(same.Count)]).ToList();
            var items = board.Items.Where(c => repo.Items.ContainsKey(c.Id)).ToList();
            var rest = board.Cards.Except(items).ToList();
            var cells = items.Sum(Cells);
            var low = items.Min(c => c.Position);
            var high = Math.Min(9, Math.Max(items.Max(c => c.Position + Cells(c) - 1), low + cells - 1));
            if (low + cells - 1 > 9) low = 10 - cells;
            double Score(List<GhostPool.Card> placed, List<GhostPool.Board> opponents, int seedBase)
            {
                var layout = board with { Cards = placed.Concat(rest).ToList() };
                var wins = 0;
                for (var k = 0; k < opponents.Count; k++)
                {
                    var player = GhostPool.Build(repo, layout, ECombatantId.Player, "player");
                    var opponent = GhostPool.Build(repo, opponents[k], ECombatantId.Opponent, "ghost");
                    var result = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = player, Opponent = opponent },
                                                  rules, seedBase + k).Run();
                    if (result.Winner == "player") wins++;
                }
                return wins / (double)opponents.Count;
            }
            List<GhostPool.Card> Random()
            {
                var order = items.OrderBy(_ => rng.Next()).ToList();
                var gaps = high - low + 1 - cells;
                // Spread the free cells at random over the items.Count + 1 gaps.
                var cut = new int[order.Count + 1];
                for (var g = 0; g < gaps; g++) cut[rng.Next(cut.Length)]++;
                var placed = new List<GhostPool.Card>();
                var at = low + cut[0];
                for (var j = 0; j < order.Count; j++)
                {
                    placed.Add(order[j] with { Position = at });
                    at += Cells(order[j]) + cut[j + 1];
                }
                return placed;
            }
            (double Offense, double Defense) Dummy(List<GhostPool.Card> placed)
            {
                var layout = board with { Cards = placed.Concat(rest).ToList() };
                double offense = 0, defense = 0;
                for (var k = 0; k < 2; k++)
                {
                    var player = GhostPool.Build(repo, layout, ECombatantId.Player, "player");
                    var target = new Combatant
                    {
                        CombatantId = ECombatantId.Opponent, Label = "dummy", Hero = EHero.Common,
                        HealthMax = 1_000_000_000, Health = 1_000_000_000,
                    };
                    var result = new CombatEngine(new RunContext { Day = (uint)board.Day, Player = player, Opponent = target },
                                                  dummyRules, 300 + k).Run();
                    offense += CombatEngine.Offense(result.PlayerOutput);
                    defense += result.PlayerOutput.Where(o => o.Key is "shield" or "heal" or "regen" or "lifesteal").Sum(o => o.Value);
                }
                return (offense / 2, defense / 2);
            }
            var origA = Score(items, setA, 5000);
            var origB = Score(items, setB, 9000);
            var scores = new List<(double A, List<GhostPool.Card> Layout)>();
            for (var r = 0; r < randoms; r++)
            {
                var layout = Random();
                scores.Add((Score(layout, setA, 5000), layout));
            }
            // --climb: hill-climb from the player's own layout on set A (swap two items, or move one
            // to another index; repacked from the same start, gaps dropped), then re-score on B.
            var climbA = origA;
            var climbB = origB;
            if (climb)
            {
                var order = items.OrderBy(c => c.Position).ToList();
                List<GhostPool.Card> Pack(List<GhostPool.Card> o)
                {
                    var at = Math.Min(o.Min(c => c.Position), 10 - cells);
                    return o.Select(c => { var placed = c with { Position = at }; at += Cells(c); return placed; }).ToList();
                }
                var current = Pack(order);
                climbA = Score(current, setA, 5000);
                for (var round = 0; round < 3; round++)
                {
                    var improved = false;
                    for (var x = 0; x < order.Count; x++)
                        for (var y = 0; y < order.Count; y++)
                        {
                            if (x == y) continue;
                            var o = order.ToList();
                            if (y > x) (o[x], o[y]) = (o[y], o[x]);
                            else { var moved = o[x]; o.RemoveAt(x); o.Insert(y, moved); }
                            var layout = Pack(o);
                            var a = Score(layout, setA, 5000);
                            if (a > climbA + 1e-9)
                            {
                                (climbA, order, current, improved) = (a, o, layout, true);
                            }
                        }
                    if (!improved) break;
                }
                climbB = Score(current, setB, 9000);
            }
            // Rank agreement over the player's layout and the random ones: Spearman of win rate on A
            // against the dummy score (offense + defense), and the B win rate of the dummy's pick.
            double spearman = double.NaN, dummyB = double.NaN, offenseOnly = double.NaN;
            if (dummy)
            {
                var all = scores.Select(x => (A: x.A, Layout: x.Layout)).Prepend((A: origA, Layout: items)).ToList();
                var d = all.Select(x => Dummy(x.Layout)).ToList();
                static double[] Ranks(IList<double> v)
                {
                    var order = Enumerable.Range(0, v.Count).OrderBy(i => v[i]).ToArray();
                    var r = new double[v.Count];
                    for (var i = 0; i < order.Length;)
                    {
                        var j = i;
                        while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
                        for (var k = i; k <= j; k++) r[order[k]] = (i + j) / 2.0;
                        i = j + 1;
                    }
                    return r;
                }
                static double Corr(double[] x, double[] y)
                {
                    double mx = x.Average(), my = y.Average();
                    double sxy = 0, sxx = 0, syy = 0;
                    for (var i = 0; i < x.Length; i++) { sxy += (x[i] - mx) * (y[i] - my); sxx += (x[i] - mx) * (x[i] - mx); syy += (y[i] - my) * (y[i] - my); }
                    return sxx == 0 || syy == 0 ? double.NaN : sxy / Math.Sqrt(sxx * syy);
                }
                var wr = Ranks(all.Select(x => x.A).ToList());
                spearman = Corr(wr, Ranks(d.Select(x => x.Offense + x.Defense).ToList()));
                offenseOnly = Corr(wr, Ranks(d.Select(x => x.Offense).ToList()));
                var pick = Enumerable.Range(0, all.Count).MaxBy(i => d[i].Offense + d[i].Defense);
                dummyB = Score(all[pick].Layout, setB, 9000);
            }
            var best = scores.MaxBy(s => s.A);
            var bestB = Score(best.Layout, setB, 9000);
            var mean = scores.Average(s => s.A);
            var std = Math.Sqrt(scores.Average(s => (s.A - mean) * (s.A - mean)));
            rows[i] = $"{board.Day}\t{items.Count}\t{cells}\t{high - low + 1}\t{board.SocketEffects.Count()}\t"
                      + $"{origA:F4}\t{origB:F4}\t{mean:F4}\t{std:F4}\t{scores.Min(s => s.A):F4}\t{best.A:F4}\t{bestB:F4}\t{climbA:F4}\t{climbB:F4}\t{spearman:F4}\t{offenseOnly:F4}\t{dummyB:F4}";
        });
        using (var writer = new StreamWriter(outPath))
        {
            if (shard == 0) writer.WriteLine("day\titems\tcells\tspan\tsockets\torig_a\torig_b\trand_mean\trand_std\trand_min\tbest_a\tbest_b\tclimb_a\tclimb_b\tdummy_spearman\toffense_spearman\tdummy_b");
            foreach (var i in indices) writer.WriteLine(rows[i]);
        }
        Console.WriteLine($"probed {indices.Count} boards in {(DateTime.UtcNow - started).TotalSeconds:F1}s -> {outPath}");
        return 0;
    }
}
