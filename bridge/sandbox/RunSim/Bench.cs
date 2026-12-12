using System.Diagnostics;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// How fast the sandbox resolves fights, for sizing RL training (stage 0 of
/// reports/大巴扎强化学习做法调研.md).
///
///   bench --fights fights.jsonl [--seeds 20] [--threads 1,4,10]
///
/// Every recorded opening (fight_check.py writes them) is built from card templates, the way a
/// training environment builds boards nobody played live, and fought once per seed. For each
/// thread count it reports fights per second and how a fight's time splits between building
/// the two boards and running the engine.
/// </summary>
public static partial class RealFight
{
    public static int Bench(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var seeds = int.TryParse(Arg("--seeds"), out var n) ? n : 20;
        var threadCounts = (Arg("--threads") ?? "1").Split(',').Select(int.Parse).ToArray();
        var fights = File.ReadLines(Arg("--fights")!).Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(JObject.Parse).ToList();
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => "Common", () => 1);
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };

        (long Build, long Run, int Ms) Fight(JObject fight, int seed)
        {
            var start = Stopwatch.GetTimestamp();
            var player = Build(repo, (JObject)fight["player"]!, ECombatantId.Player, "player");
            var opponent = Build(repo, (JObject)fight["opponent"]!, ECombatantId.Opponent, "opponent");
            opponent.Side.IsMonsterBoard = (string?)fight["kind"] == "Combat";
            var built = Stopwatch.GetTimestamp();
            var run = new RunContext { Day = (uint?)fight["day"] ?? 1, Player = player.Side, Opponent = opponent.Side };
            var result = new CombatEngine(run, rules, 1000 + seed).Run();
            return (built - start, Stopwatch.GetTimestamp() - built, result.ElapsedMs);
        }

        foreach (var fight in fights) Fight(fight, 0);  // JIT and caches warm before timing
        Console.WriteLine($"{fights.Count} openings x {seeds} seeds, built from templates; "
                          + $"{Environment.ProcessorCount} logical CPUs, server GC {System.Runtime.GCSettings.IsServerGC}");
        var work = fights.SelectMany(f => Enumerable.Range(0, seeds).Select(s => (Fight: f, Seed: s))).ToList();
        foreach (var threads in threadCounts)
        {
            long build = 0, engine = 0, simulated = 0;
            var allocated = GC.GetTotalAllocatedBytes();
            var collections = GC.CollectionCount(0);
            var clock = Stopwatch.StartNew();
            Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = threads }, w =>
            {
                var (b, r, ms) = Fight(w.Fight, w.Seed);
                Interlocked.Add(ref build, b);
                Interlocked.Add(ref engine, r);
                Interlocked.Add(ref simulated, ms);
            });
            var wall = clock.Elapsed.TotalSeconds;
            var perFightMb = (GC.GetTotalAllocatedBytes() - allocated) / 1048576.0 / work.Count;
            var gens = GC.CollectionCount(0) - collections;
            double PerFight(long ticks) => ticks * 1000.0 / Stopwatch.Frequency / work.Count;
            Console.WriteLine($"threads {threads,3}: {work.Count / wall,9:F0} fights/s  "
                              + $"({work.Count / wall / threads,7:F0} per thread)  "
                              + $"build {PerFight(build):F2} ms + run {PerFight(engine):F2} ms per fight, "
                              + $"{simulated / (double)work.Count / 1000:F1} s of combat on average, "
                              + $"{perFightMb:F1} MB allocated per fight, {gens} gen-0 collections");
        }
        return 0;
    }
}
