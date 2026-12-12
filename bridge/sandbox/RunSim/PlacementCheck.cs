using System.Text;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

/// <summary>
/// How good the placement calculator (PlacementSearch) is on real boards.
///
///   place-check --ghosts PATH [--hero all] [--boards 200] [--min-day 3] [--min-items 3]
///               [--objective output,hybrid,versus,strength,hybrid-strength] [--horizon 10000] [--defense 1] [--search-vs 8]
///               [--budget 300] [--search-seeds 2] [--check-seeds 6] [--no-gaps]
///               [--vs 24] [--seeds 2] [--random 4] [--opponents train|eval] [--eval-from yyyy-MM-dd]
///               [--threads N] [--seed 1] --out place_check.tsv
///
/// Boards: real players' own boards (side "player", whose socket effects sit where the player put
/// them) recorded before --eval-from, with at least --min-items items, from --min-day on. Each is
/// placed again by the calculator under each objective, and then every layout of it is measured
/// on the same fights: --vs same-day boards (--opponents train: recorded before --eval-from; eval:
/// on or after), --seeds seeds each. The layouts: the player's own, --random random gapless ones,
/// and each objective's pick.
///
/// Objectives: output searches and checks on PlacementScore.Output (reference dummy); versus on
/// win rate against --search-vs other same-day train boards, checking its finalists against as
/// many more (neither set is ever measured on); hybrid searches on output and checks on versus.
/// Each can override the shared settings after a colon: h horizon ms, d defense weight, b budget,
/// s search seeds, vs search boards ("output:h=20000,versus:b=120:s=1").
/// </summary>
public static class PlacementCheck
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<RunData>> FeatureData = new();
    [ThreadStatic] private static string? _hero;
    [ThreadStatic] private static int _day;

    /// <summary>Card transforms read the hero and day of the board the calling thread is placing.</summary>
    internal static void InstallTransforms(CardRepository repo)
        => Transforms.Install(repo, RunData.Load(repo.SourcePath), () => _hero ?? "Common", () => Math.Max(1, _day));

    internal static void Enter(GhostPool.Board board) => (_hero, _day) = (board.Hero, board.Day);

    /// <summary>A real board's items as a placement problem; Current is where the player put them.
    /// The unlocked sockets follow its Level, widened if the player's items reach further.</summary>
    public static PlacementProblem FromGhost(CardRepository repo, GhostPool.Board board)
    {
        var items = board.Items.Where(c => repo.Items.ContainsKey(c.Id)).OrderBy(c => c.Position).ToList();
        var (low, high) = SocketBoard.UnlockedRange(board.Attributes.GetValueOrDefault("Level", 1));
        if (items.Count > 0)
        {
            low = Math.Min(low, items.Min(c => c.Position));
            high = Math.Max(high, items.Max(c => c.Position + c.Cells(repo) - 1));
        }
        return Problem(repo, board, items, low, high, items.Select(c => c.Position).ToArray());
    }

    /// <summary>Candidate items as a placement problem. side gives the hero, day, health, skills and
    /// socket effects; its own items are ignored.</summary>
    public static PlacementProblem Problem(CardRepository repo, GhostPool.Board side, IReadOnlyList<GhostPool.Card> pieces,
                                           int low, int high, int[]? current)
    {
        var data = FeatureData.GetOrAdd(repo.SourcePath, path => new Lazy<RunData>(() => RunData.Load(path))).Value;
        var rest = side with { Cards = side.Cards.Where(c => !(c.Zone == 0 && c.Type == "Item")).ToList() };
        return new PlacementProblem
        {
            Hero = side.Hero,
            Day = side.Day,
            Low = low,
            High = high,
            Pieces = pieces.Select(c => new PlacementPiece(repo.Items[c.Id].InternalName, $"{c.Id}|{c.Tier}|{c.Enchantment}|{string.Join(",", (c.Gains ?? new Dictionary<string, int>()).OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"))}",
                c.Cells(repo), (owner, socket) => {
                    var instance = new CardInstance(repo.Items[c.Id], Enum.Parse<ETier>(c.Tier),
                        GhostPool.Enchantment(c.Enchantment), (EContainerSocketId)socket) { Owner = owner };
                    GhostPool.Grow(instance, c);
                    return instance;
                })
                { Card = c.Id, Tier = c.Tier, Enchantment = c.Enchantment, Gains = c.Gains, Run = BattleFeatures.Of(c, data) }).ToList(),
            NewSide = () => {
                var player = GhostPool.Build(repo, rest, ECombatantId.Player, "player");
                player.Regen = side.Attributes.GetValueOrDefault("HealthRegen");
                foreach (var (name, value) in side.Attributes)
                    if (Enum.TryParse<EPlayerAttributeType>(name, out var attribute)
                        && name is not "Health" and not "HealthMax" and not "Shield") player.Extra[attribute] = value;
                return player;
            },
            EffectSockets = side.SocketEffects.Select(c => c.Position).ToList(),
            Current = current,
            Level = side.Attributes.GetValueOrDefault("Level", 1),
            HealthMax = side.HealthMax,
            SkillRun = side.Skills.Select(c => BattleFeatures.Of(c, data)).ToList(),
            Skills = side.Skills.Select(c => (c.Id, c.Tier)).ToList(),
            Effects = side.SocketEffects.Select(c => (c.Id, c.Tier, c.Position)).ToList(),
        };
    }

    /// <summary>No two fielded items share a socket and all sit inside the unlocked sockets.</summary>
    internal static bool Valid(PlacementProblem problem, int[] starts)
    {
        var taken = new bool[10];
        for (var i = 0; i < starts.Length; i++)
            for (var s = starts[i]; starts[i] >= 0 && s < starts[i] + problem.Pieces[i].Cells; s++)
            {
                if (s < problem.Low || s > problem.High || taken[s]) return false;
                taken[s] = true;
            }
        return true;
    }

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
        var objectives = (Arg("--objective") ?? "output").Split(',');
        var horizon = Int("--horizon", 10_000);
        var defense = double.TryParse(Arg("--defense"), out var w) ? w : 1;
        var options = new PlacementOptions
        {
            Budget = Int("--budget", 300), SearchSeeds = Int("--search-seeds", 2), CheckSeeds = Int("--check-seeds", 6),
            Gaps = !args.Contains("--no-gaps"),
        };
        var (vs, seeds, randoms, searchVs) = (Int("--vs", 24), Int("--seeds", 2), Int("--random", 4), Int("--search-vs", 8));
        var seed = Int("--seed", 1);

        InstallTransforms(repo);
        var pool = GhostPool.Load(Arg("--ghosts")!);
        var train = pool.Boards.Where(b => GhostPool.Trains(b, evalFrom)).ToList();
        var measuring = Arg("--opponents") == "eval"
            ? pool.Boards.Where(b => GhostPool.Evals(b, evalFrom)).ToList()
            : train;
        var trainByDay = train.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        var measuringByDay = measuring.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        if (int.TryParse(Arg("--runs"), out var runs))
        {
            // The run adapter: bot runs played to their end, then their last board placed again from
            // board and stash (Current is where Arrange put them), measured like the real boards.
            var data = RunData.Load(repo.SourcePath);
            var trainPool = pool.Where(b => GhostPool.Trains(b, evalFrom));
            var config = new RunConfig { Hero = hero == "all" ? "Vanessa" : hero };
            var gains = objectives.Select(_ => new List<double>()).ToArray();
            for (var r = 0; r < runs; r++)
            {
                var sim = new RunSimulator(data, repo, trainPool, new Prior(trainPool, config.Hero), config, seed + r);
                sim.Run(seed + r);
                var problem = sim.PlacementProblem();
                var rng = new Random(seed * 100_003 + r);
                var skip = new HashSet<string>();
                List<GhostPool.Board> Draw(List<GhostPool.Board> from, int count)
                {
                    var picks = from.Where(o => !skip.Contains(o.Key)).OrderBy(_ => rng.Next()).Take(count).ToList();
                    foreach (var p in picks) skip.Add(p.Key);
                    return picks;
                }
                var day = measuringByDay.Keys.Where(d => d <= problem.Day).DefaultIfEmpty(measuringByDay.Keys.Min()).Max();
                var opponents = Draw(measuringByDay[day], vs);
                double Measure(int[] starts) => opponents.SelectMany((o, i) => Enumerable.Range(0, seeds).Select(k =>
                    PlacementScore.Fight(problem, starts, GhostPool.Build(repo, o, ECombatantId.Opponent, "ghost"), 50_000 + i * 101 + k).Won ? 1.0 : 0)).Average();
                var rule = Measure(problem.Current!);
                Console.WriteLine($"run {seed + r}: day {problem.Day}, {problem.Current!.Count(s => s >= 0)} fielded of {problem.Pieces.Count}, rule {rule:F3}");
                Console.WriteLine($"  rule: {Describe(problem, problem.Current!)}");
                for (var k = 0; k < objectives.Length; k++)
                {
                    var result = Solve(objectives[k], problem, repo, options with { Seed = seed + r }, horizon, defense, searchVs,
                                       count => Draw(trainByDay.GetValueOrDefault(day) ?? new(), count));
                    var wr = Measure(result.Starts);
                    gains[k].Add(wr - rule);
                    Console.WriteLine($"  {objectives[k]}: {wr:F3} ({result.Evaluated} layouts, {result.Milliseconds / 1000:F1} s)  {Describe(problem, result.Starts)}");
                }
            }
            for (var k = 0; k < objectives.Length; k++)
                Console.WriteLine($"{objectives[k]} vs rule over {runs} run boards: {gains[k].Average():+0.000;-0.000} "
                                  + $"± {Math.Sqrt(gains[k].Sum(g => (g - gains[k].Average()) * (g - gains[k].Average())) / Math.Max(1, runs - 1) / runs):F3} (se)");
            return 0;
        }
        var picker = new Random(seed);
        var boards = train
            .Where(b => pool.Placed(b) && (hero == "all" || b.Hero == hero) && b.Day >= Int("--min-day", 3))
            .Select(b => (Board: b, Problem: FromGhost(repo, b)))
            .Where(x => x.Problem.Pieces.Count >= Int("--min-items", 3) && Valid(x.Problem, x.Problem.Current!)
                        && measuringByDay.ContainsKey(x.Board.Day))
            .OrderBy(_ => picker.Next()).Take(Int("--boards", 200)).ToList();
        if (args.Contains("--profile"))
        {
            // Where a layout's score goes: building the side, the dummy fight, a fight with a real board.
            foreach (var (board, problem) in boards.Take(5))
            {
                Enter(board);
                var output = PlacementScore.Output(problem, horizon, defense);
                var ghost = train.First(o => o.Day == board.Day && o.Key != board.Key);
                for (var warm = 0; warm < 3; warm++) output(problem.Current!, warm);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (var i = 0; i < 20; i++) problem.Side(problem.Current!);
                var build = clock.Elapsed.TotalMilliseconds / 20;
                clock.Restart();
                for (var i = 0; i < 20; i++) output(problem.Current!, i);
                var dummy = clock.Elapsed.TotalMilliseconds / 20;
                clock.Restart();
                for (var i = 0; i < 20; i++)
                    PlacementScore.Fight(problem, problem.Current!, GhostPool.Build(repo, ghost, ECombatantId.Opponent, "ghost"), i);
                var real = clock.Elapsed.TotalMilliseconds / 20;
                Console.WriteLine($"{board.Hero} day {board.Day}, {problem.Pieces.Count} items: build {build:F2} ms, "
                                  + $"dummy {horizon / 1000} s fight {dummy:F2} ms, real fight {real:F2} ms");
            }
            return 0;
        }
        Console.WriteLine($"{boards.Count} boards ({hero}); objectives {string.Join(",", objectives)}, budget {options.Budget}, "
                          + $"measured on {vs} {(Arg("--opponents") ?? "train")} boards x {seeds} seeds");

        var rows = new string[boards.Count];
        var stats = new List<(double Player, double Random, double[] Picks, double[] Ms, int[] Evals, bool[] Changed)>();
        var gate = new object();
        var done = 0;
        Parallel.For(0, boards.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", Environment.ProcessorCount) }, b =>
        {
            var (board, problem) = boards[b];
            Enter(board);
            var rng = new Random(seed * 100_003 + b);
            List<GhostPool.Board> Draw(List<GhostPool.Board> from, int count, ICollection<string> skip)
            {
                var picks = from.Where(o => !skip.Contains(o.Key)).OrderBy(_ => rng.Next()).Take(count).ToList();
                foreach (var p in picks) skip.Add(p.Key);
                return picks;
            }
            var skip = new HashSet<string> { board.Key };
            var opponents = Draw(measuringByDay[board.Day], vs, skip);
            double Measure(int[] starts)
            {
                var wins = 0;
                for (var o = 0; o < opponents.Count; o++)
                    for (var s = 0; s < seeds; s++)
                        if (PlacementScore.Fight(problem, starts, GhostPool.Build(repo, opponents[o], ECombatantId.Opponent, "ghost"),
                                                 50_000 + o * 101 + s).Won)
                            wins++;
                return wins / (double)Math.Max(1, opponents.Count * seeds);
            }

            var player = Measure(problem.Current!);
            var random = Enumerable.Range(0, randoms).Select(_ => Measure(RandomLayout(problem, rng))).DefaultIfEmpty(double.NaN).Average();
            var picks = new double[objectives.Length];
            var ms = new double[objectives.Length];
            var evals = new int[objectives.Length];
            var changed = new bool[objectives.Length];
            var line = new StringBuilder($"{board.Key}\t{board.Hero}\t{board.Day}\t{problem.Width}\t{problem.Pieces.Count}\t"
                                         + $"{problem.EffectSockets.Count}\t{player:F3}\t{random:F3}");
            for (var k = 0; k < objectives.Length; k++)
            {
                var result = Solve(objectives[k], problem, repo, options with { Seed = seed + b }, horizon, defense, searchVs,
                                   count => Draw(trainByDay.GetValueOrDefault(board.Day) ?? new(), count, skip));
                picks[k] = Measure(result.Starts);
                ms[k] = result.Milliseconds;
                evals[k] = result.Evaluated;
                changed[k] = problem.Key(result.Starts) != problem.Key(problem.Current!);
                line.Append($"\t{objectives[k]}\t{picks[k]:F3}\t{(changed[k] ? 1 : 0)}\t{result.Evaluated}\t{result.Domain}\t"
                            + $"{(result.Exhaustive ? 1 : 0)}\t{result.Milliseconds:F0}\t{result.CurrentChecked:F3}\t{result.Checked:F3}\t"
                            + Describe(problem, result.Starts));
            }
            line.Append($"\t{Describe(problem, problem.Current!)}");
            rows[b] = line.ToString();
            lock (gate)
            {
                stats.Add((player, random, picks, ms, evals, changed));
                if (++done % 20 == 0) Console.WriteLine($"  {done}/{boards.Count} boards");
            }
        });

        using (var writer = new StreamWriter(Arg("--out") ?? "place_check.tsv"))
        {
            var header = "key\thero\tday\twidth\titems\teffects\tplayer\trandom";
            foreach (var o in objectives)
                header += $"\t{o}\t{o}_wr\t{o}_changed\t{o}_evaluated\t{o}_domain\t{o}_exhaustive\t{o}_ms\t{o}_current_score\t{o}_score\t{o}_layout";
            writer.WriteLine(header + "\tplayer_layout");
            foreach (var row in rows) writer.WriteLine(row);
        }
        var all = stats;
        static (double Mean, double Se) MeanSe(IReadOnlyCollection<double> x)
        {
            var mean = x.Average();
            var sd = Math.Sqrt(x.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, x.Count - 1));
            return (mean, sd / Math.Sqrt(Math.Max(1, x.Count)));
        }
        Console.WriteLine($"win rate on {all.Count} boards: player {all.Average(s => s.Player):F3}, random {all.Average(s => s.Random):F3} "
                          + $"(random - player {MeanSe(all.Select(s => s.Random - s.Player).ToList()).Mean:+0.000;-0.000})");
        for (var k = 0; k < objectives.Length; k++)
        {
            var diff = MeanSe(all.Select(s => s.Picks[k] - s.Player).ToList());
            Console.WriteLine($"  {objectives[k],-8} {all.Average(s => s.Picks[k]):F3}  vs player {diff.Mean:+0.000;-0.000} ± {diff.Se:F3} (se)  "
                              + $"changed {all.Count(s => s.Changed[k]) * 100.0 / all.Count:F0}%  "
                              + $"{all.Average(s => s.Evals[k]):F0} layouts, {all.Average(s => s.Ms[k]) / 1000:F1} s a board");
        }
        return 0;
    }

    /// <summary>Places a problem under an objective spec (see the class summary). draw(n) hands out n
    /// same-day train boards not handed out before.</summary>
    public static PlacementResult Solve(string objective, PlacementProblem problem, CardRepository repo, PlacementOptions options,
                                        int horizon, double defense, int searchVs, Func<int, List<GhostPool.Board>> draw)
    {
        var spec = objective.Split(':');
        var set = spec.Skip(1).Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        int Set(string key, int fallback) => set.TryGetValue(key, out var v) ? int.Parse(v) : fallback;
        var output = PlacementScore.Output(problem, Set("h", horizon), set.TryGetValue("d", out var d) ? double.Parse(d) : defense);
        Func<int[], int, double> Versus() => PlacementScore.Versus(problem, repo, draw(Set("vs", searchVs)));
        // strength / hybrid-strength (2026-12-05): Versus with PlacementScore.Strength per fight; weights as spec keys wh, ld, lt, tm.
        var weights = spec[0] is "strength" or "hybrid-strength" ? StrengthWeights.From(k => set.GetValueOrDefault(k)) : null;
        Func<int[], int, double> Strength() => PlacementScore.StrengthVs(problem, repo, draw(Set("vs", searchVs)), weights!);
        var (score, check) = spec[0] switch
        {
            "versus" => (Versus(), Versus()),
            "hybrid" => (output, Versus()),
            "strength" => (Strength(), Strength()),
            "hybrid-strength" => (output, Strength()),
            _ => (output, output),
        };
        return PlacementSearch.Run(problem, score,
            options with { Budget = Set("b", options.Budget), SearchSeeds = Set("s", options.SearchSeeds) }, check);
    }

    /// <summary>A random gapless layout of all the pieces (random order, random offset when it matters).</summary>
    private static int[] RandomLayout(PlacementProblem problem, Random rng)
    {
        var starts = Enumerable.Repeat(-1, problem.Pieces.Count).ToArray();
        var order = Enumerable.Range(0, problem.Pieces.Count).OrderBy(_ => rng.Next()).ToList();
        var cells = 0;
        var fielded = new List<int>();
        foreach (var i in order)
            if (cells + problem.Pieces[i].Cells <= problem.Width)
            {
                fielded.Add(i);
                cells += problem.Pieces[i].Cells;
            }
        var at = problem.Low + (problem.EffectSockets.Count > 0 ? rng.Next(problem.Width - cells + 1) : 0);
        foreach (var i in fielded)
        {
            starts[i] = at;
            at += problem.Pieces[i].Cells;
        }
        return starts;
    }

    /// <summary>"socket:name" for each fielded piece, left to right.</summary>
    private static string Describe(PlacementProblem problem, int[] starts)
        => string.Join(" | ", Enumerable.Range(0, starts.Length).Where(i => starts[i] >= 0).OrderBy(i => starts[i])
                                         .Select(i => $"{starts[i]}:{problem.Pieces[i].Name}"));
}
