using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

/// <summary>
/// How strong each ghost board is under the simulator's rules: its win rate against random
/// same-day boards of the same pool. For training against stronger opponents (tools/rl).
///
///   rate-ghosts --ghosts PATH [--split train] [--eval-from yyyy-MM-dd] [--vs 24] [--shard 0 --shards 1] --out ratings.tsv
///
/// Only the boards of the split are rated and fought (train by default). Rows follow the order of
/// the ghost file's lines, so line i of the file is row i of the output (skipped lines get -1).
/// Threads mostly wait on the garbage collector, so scale with processes: --shard k --shards n
/// rates lines i with i % n == k (one thread) and writes only those rows; concatenate the shards.
/// Read-only: nothing here changes how runs play.
/// </summary>
public static class RateGhosts
{
    public static int Execute(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var path = Arg("--ghosts")!;
        var split = Arg("--split") ?? "train";
        var evalFrom = Arg("--eval-from");
        var vs = int.TryParse(Arg("--vs"), out var n) ? n : 24;
        var outPath = Arg("--out") ?? "ratings.tsv";
        var shards = int.TryParse(Arg("--shards"), out var ns) ? ns : 1;
        var shard = int.TryParse(Arg("--shard"), out var ks) ? ks : 0;
        var all = GhostPool.Load(path);
        bool InSplit(GhostPool.Board b) => split == "all"
            || (split == "eval" ? GhostPool.Evals(b, evalFrom) : GhostPool.Trains(b, evalFrom));
        var pool = all.Where(InSplit);
        var byDay = pool.Boards.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        var rating = new double[all.Boards.Count];
        var started = DateTime.UtcNow;
        var mineOnly = Enumerable.Range(0, all.Boards.Count).Where(i => i % shards == shard).ToList();
        Parallel.ForEach(mineOnly, new ParallelOptions { MaxDegreeOfParallelism = shards > 1 ? 1 : -1 }, i =>
        {
            var mine = all.Boards[i];
            if (!InSplit(mine) || !byDay.TryGetValue(mine.Day, out var same) || same.Count < 2)
            {
                rating[i] = -1;
                return;
            }
            var rng = new Random(1_000_003 * (i + 1));
            double score = 0;
            for (var k = 0; k < vs; k++)
            {
                var theirs = same[rng.Next(same.Count)];
                var player = GhostPool.Build(repo, mine, ECombatantId.Player, "player");
                var opponent = GhostPool.Build(repo, theirs, ECombatantId.Opponent, "ghost");
                var result = new CombatEngine(new RunContext { Day = (uint)mine.Day, Player = player, Opponent = opponent },
                                              rules, 5000 + k).Run();
                score += result.Winner == "player" ? 1 : 0;
            }
            rating[i] = score / vs;
        });
        using (var writer = new StreamWriter(outPath))
        {
            if (shard == 0) writer.WriteLine("line\tday\tdate\thero\tside\trating");
            foreach (var i in mineOnly)
            {
                var b = all.Boards[i];
                writer.WriteLine($"{i}\t{b.Day}\t{b.Date}\t{b.Hero}\t{b.Side}\t{rating[i]:F4}");
            }
        }
        Console.WriteLine($"rated {mineOnly.Count(i => rating[i] >= 0)} boards x {vs} fights in "
                          + $"{(DateTime.UtcNow - started).TotalSeconds:F1}s -> {outPath}");
        return 0;
    }
}
