using BazaarGameShared.Domain.Core.Types;
using Newtonsoft.Json;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Teacher labels for a placement model: real boards placed again by the calculator.
///
///   place-label --ghosts PATH [--hero all] [--side player|any] [--min-day 1] [--min-items 2]
///               [--objective output] [--horizon 10000] [--defense 1] [--search-vs 8] [--budget 300]
///               [--search-seeds 2] [--check-seeds 6] [--no-gaps] [--eval-from yyyy-MM-dd]
///               [--shard 0 --shards 1] [--threads N] [--seed 1] --out labels.jsonl
///
/// Only boards recorded before --eval-from, and only train boards as the objective's opponents:
/// the held-out ghosts stay out of the labels. One line per board: its unlocked sockets, and per
/// item (by the board's own order) where the player put it and where the calculator does; the
/// check-seed scores of both layouts; how many layouts were scored. --side any also takes the
/// "opponent" side's boards, whose socket effects decode_ghost_pool.py inferred.
/// </summary>
public static class PlacementLabel
{
    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int Int(string key, int fallback) => int.TryParse(Arg(key), out var v) ? v : fallback;
        var hero = Arg("--hero") ?? "all";
        var evalFrom = Arg("--eval-from");
        var objective = Arg("--objective") ?? "output";
        var options = new PlacementOptions
        {
            Budget = Int("--budget", 300), SearchSeeds = Int("--search-seeds", 2), CheckSeeds = Int("--check-seeds", 6),
            Gaps = !args.Contains("--no-gaps"),
        };
        var (shard, shards, seed) = (Int("--shard", 0), Int("--shards", 1), Int("--seed", 1));

        PlacementCheck.InstallTransforms(repo);
        var pool = GhostPool.Load(Arg("--ghosts")!);
        var train = pool.Boards.Where(b => GhostPool.Trains(b, evalFrom)).ToList();
        var byDay = train.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        var boards = train
            .Select((b, line) => (Board: b, Line: line))
            .Where(x => x.Line % shards == shard && (Arg("--side") == "any" || pool.Placed(x.Board))
                        && (hero == "all" || x.Board.Hero == hero) && x.Board.Day >= Int("--min-day", 1))
            .Select(x => (x.Board, x.Line, Problem: PlacementCheck.FromGhost(repo, x.Board)))
            .Where(x => x.Problem.Pieces.Count >= Int("--min-items", 2) && PlacementCheck.Valid(x.Problem, x.Problem.Current!))
            .ToList();
        Console.WriteLine($"{boards.Count} boards to label (shard {shard}/{shards}), objective {objective}, budget {options.Budget}");

        var lines = new string[boards.Count];
        var done = 0;
        var started = DateTime.UtcNow;
        Parallel.For(0, boards.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", Environment.ProcessorCount) }, i =>
        {
            var (board, line, problem) = boards[i];
            PlacementCheck.Enter(board);
            var rng = new Random(seed * 100_003 + line);
            var skip = new HashSet<string> { board.Key };
            List<GhostPool.Board> Draw(int count)
            {
                var picks = (byDay.GetValueOrDefault(board.Day) ?? new()).Where(o => !skip.Contains(o.Key))
                    .OrderBy(_ => rng.Next()).Take(count).ToList();
                foreach (var p in picks) skip.Add(p.Key);
                return picks;
            }
            var result = PlacementCheck.Solve(objective, problem, repo, options with { Seed = seed + line },
                                              Int("--horizon", 10_000), double.TryParse(Arg("--defense"), out var w) ? w : 1,
                                              Int("--search-vs", 8), Draw);
            var items = board.Items.Where(c => repo.Items.ContainsKey(c.Id)).OrderBy(c => c.Position).ToList();
            lines[i] = JsonConvert.SerializeObject(new
            {
                key = board.Key, hero = board.Hero, day = board.Day, side = board.Side, low = problem.Low, high = problem.High,
                items = items.Select((c, k) => new
                {
                    id = c.Id, tier = c.Tier, ench = c.Enchantment, name = problem.Pieces[k].Name, cells = problem.Pieces[k].Cells,
                    player = problem.Current![k], calc = result.Starts[k],
                }),
                effects = board.SocketEffects.Select(c => new { id = c.Id, socket = c.Position }),
                player_score = Math.Round(result.CurrentChecked, 4), calc_score = Math.Round(result.Checked, 4),
                changed = problem.Key(result.Starts) != problem.Key(problem.Current!),
                evaluated = result.Evaluated, exhaustive = result.Exhaustive,
            });
            if (Interlocked.Increment(ref done) % 100 == 0)
                Console.WriteLine($"  {done}/{boards.Count} boards, {(DateTime.UtcNow - started).TotalMinutes:F1} min");
        });
        File.WriteAllLines(Arg("--out") ?? "labels.jsonl", lines);
        Console.WriteLine($"{boards.Count} boards in {(DateTime.UtcNow - started).TotalMinutes:F1} min, "
                          + $"{lines.Count(l => l.Contains("\"changed\":true")) * 100.0 / Math.Max(1, lines.Length):F0}% placed differently");
        return 0;
    }
}
