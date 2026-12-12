using System.Diagnostics;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

/// <summary>One item the player can field: its footprint and how to make it in a socket.</summary>
/// <param name="Kind">Pieces of one kind are interchangeable (template, tier, enchantment, run gains),
/// so layouts that only swap them are one layout.</param>
public sealed record PlacementPiece(string Name, string Kind, int Cells, Func<Combatant, int, CardInstance?> Make)
{
    /// <summary>The card as a model reads it (tools/placement_model): template, tier, enchantment.</summary>
    public IReadOnlyDictionary<string, int>? Gains { get; init; }
    public float[] Run { get; init; } = new float[BattleFeatures.Count];
    public Guid Card { get; init; }
    public string Tier { get; init; } = "";
    public string Enchantment { get; init; } = "";
}

/// <summary>What a placement decides: which pieces go on the board (board items first, then the
/// stash's) and the socket each starts on, inside the unlocked sockets.</summary>
public sealed class PlacementProblem
{
    public required string Hero { get; init; }
    public required int Day { get; init; }
    public required int Low { get; init; }
    public required int High { get; init; }
    public required List<PlacementPiece> Pieces { get; init; }
    /// <summary>The side without its board items: hero, health, skills, socket effects.</summary>
    public required Func<Combatant> NewSide { get; init; }
    /// <summary>Sockets holding a socket effect. Without any, where the block starts changes nothing.</summary>
    public IReadOnlyCollection<int> EffectSockets { get; init; } = Array.Empty<int>();
    /// <summary>Each piece's first socket now, -1 off the board.</summary>
    public int[]? Current { get; init; }

    /// <summary>What a model reads besides the pieces (tools/placement_model): level, health, skills,
    /// and socket effects with their sockets.</summary>
    public int Level { get; init; }
    public int HealthMax { get; init; }
    public IReadOnlyList<float[]> SkillRun { get; init; } = Array.Empty<float[]>();
    public IReadOnlyList<(Guid Card, string Tier)> Skills { get; init; } = Array.Empty<(Guid, string)>();
    public IReadOnlyList<(Guid Card, string Tier, int Socket)> Effects { get; init; } = Array.Empty<(Guid, string, int)>();

    public int Width => High - Low + 1;

    /// <summary>The side with each piece on its first socket (-1: not fielded).</summary>
    public Combatant Side(int[] starts)
    {
        var side = NewSide();
        for (var i = 0; i < Pieces.Count; i++)
            if (starts[i] >= 0 && Pieces[i].Make(side, starts[i]) is { } card)
                side.HandInventory.AddItem(card, (EContainerSocketId)starts[i], true);
        return side;
    }

    /// <summary>Same layout up to swapping pieces of one kind.</summary>
    public string Key(int[] starts)
        => string.Join(" ", Enumerable.Range(0, Pieces.Count).Where(i => starts[i] >= 0)
                                      .OrderBy(i => starts[i]).Select(i => $"{starts[i]}:{Pieces[i].Kind}"));
}

/// <summary>Ways to score a layout. Each takes the layout's first sockets and an engine seed.</summary>
public static class PlacementScore
{
    public static readonly CombatRules Rules = new()
        { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };

    /// <summary>reference objective: the board alone against a dummy that cannot die or act, sandstorm
    /// off, for horizonMs. Everything it deals, plus defenseWeight times the shield, healing,
    /// regeneration and lifesteal it makes (requested amounts: the board is never hurt). The dummy's
    /// maximum health is the board's own, as a same-day opponent's would be; only its current health
    /// is out of reach. With a billion maximum health, the damage that takes a share of it (Anchor,
    /// Powder Keg, The Boulder) outweighed everything else: 1.5% of place-data's lineups scored in
    /// the hundreds of millions.</summary>
    public static Func<int[], int, double> Output(PlacementProblem problem, int horizonMs = 10_000, double defenseWeight = 1)
    {
        var rules = Rules with
        {
            MaxCombatMs = horizonMs, SandstormWarningMs = int.MaxValue, SandstormDamageStartMs = int.MaxValue,
        };
        return (starts, seed) =>
        {
            var player = problem.Side(starts);
            var dummy = new Combatant
            {
                CombatantId = ECombatantId.Opponent, Label = "dummy", HealthMax = player.HealthMax, Health = 1_000_000_000,
            };
            var run = new RunContext { Day = (uint)problem.Day, Player = player, Opponent = dummy };
            var output = new CombatEngine(run, rules, seed).Run().PlayerOutput;
            return CombatEngine.Offense(output) + defenseWeight * CombatEngine.Defense(output);
        };
    }

    /// <summary>Against real boards, each fought once per seed: a win counts 1, a loss the share of
    /// their health taken times 0.8 (RunSimulator's Strength).</summary>
    public static Func<int[], int, double> Versus(PlacementProblem problem, CardRepository repo,
                                                   IReadOnlyList<GhostPool.Board> opponents)
        => (starts, seed) => opponents.Count == 0 ? 0 : opponents.Select((ghost, i) =>
        {
            var (won, damage) = Fight(problem, starts, GhostPool.Build(repo, ghost, ECombatantId.Opponent, "ghost"), seed * 7919 + i);
            return won ? 1 : damage * 0.8;
        }).Average();

    /// <summary>One fight of the layout; damage is the deepest share of the opponent's health taken.</summary>
    public static (bool Won, double Damage) Fight(PlacementProblem problem, int[] starts, Combatant opponent, int seed)
    {
        var o = FightDetail(problem, starts, opponent, seed);
        return (o.Won, o.Damage);
    }

    /// <summary>One fight of the layout, in full (Fight is this without the last three): ElapsedMs is when it stopped,
    /// PlayerHpShare the player's health left over its maximum (0 when it fell).</summary>
    public static FightOutcome FightDetail(PlacementProblem problem, int[] starts, Combatant opponent, int seed)
    {
        var player = problem.Side(starts);
        var result = new CombatEngine(new RunContext { Day = (uint)problem.Day, Player = player, Opponent = opponent },
                                      Rules, seed).Run();
        var lowest = result.Trace.Count > 0 ? Math.Min(opponent.Health, result.Trace.Min(t => t.Opponent.Hp)) : opponent.Health;
        return new FightOutcome(result.Winner == player.Label, Math.Clamp(1 - Math.Max(0, lowest) / (double)Math.Max(1, opponent.HealthMax), 0, 1),
                                result.ElapsedMs, Math.Clamp(Math.Max(0, player.Health) / (double)Math.Max(1, player.HealthMax), 0, 1), result.EndReason);
    }

    /// <summary>A fight's continuous strength (2026-12-05, opt-in --objective strength): a win scores Win - WinHp + WinHp *
    /// the player's health share (default 1 flat); a loss (or draw) LossDamage * the deepest share of the opponent's
    /// health taken + LossTime * min(1, ElapsedMs / TimeMs). A loss's ceiling stays below a win's floor (checked), so
    /// any win beats any loss, and a board that wins nothing is still told apart by how close it came.</summary>
    public static double Strength(FightOutcome o, StrengthWeights w)
        => o.Won ? w.Win - w.WinHp + w.WinHp * o.PlayerHpShare
                 : w.LossDamage * o.Damage + w.LossTime * Math.Clamp(o.ElapsedMs / (double)Math.Max(1, w.TimeMs), 0, 1);

    /// <summary>Versus with Strength per fight in place of 1 / 0.8 * damage.</summary>
    public static Func<int[], int, double> StrengthVs(PlacementProblem problem, CardRepository repo,
                                                      IReadOnlyList<GhostPool.Board> opponents, StrengthWeights weights)
        => (starts, seed) => opponents.Count == 0 ? 0 : opponents.Select((ghost, i) =>
            Strength(FightDetail(problem, starts, GhostPool.Build(repo, ghost, ECombatantId.Opponent, "ghost"), seed * 7919 + i), weights)).Average();
}

public sealed record FightOutcome(bool Won, double Damage, int ElapsedMs, double PlayerHpShare, EEndReason End);

/// <summary>Weights of PlacementScore.Strength. Defaults: a win 1, a loss 0.55 * damage share + 0.25 * time share of
/// 30 s (at most 0.8, RunSimulator's loss ceiling). Overridable as objective spec keys (strength:wh=0.15:ld=0.6:lt=0.2:tm=30000)
/// or place-rank --win-hp/--loss-damage/--loss-time/--time-ms.</summary>
public sealed record StrengthWeights
{
    public double Win { get; init; } = 1;
    public double WinHp { get; init; }
    public double LossDamage { get; init; } = 0.55;
    public double LossTime { get; init; } = 0.25;
    public int TimeMs { get; init; } = 30_000;

    public StrengthWeights Checked()
    {
        if (WinHp < 0 || LossDamage < 0 || LossTime < 0 || TimeMs <= 0 || LossDamage + LossTime >= Win - WinHp)
            throw new ArgumentException($"strength weights: a loss's ceiling {LossDamage + LossTime} must stay below a win's floor {Win - WinHp}");
        return this;
    }

    public static StrengthWeights From(Func<string, string?> get)
    {
        double D(string key, double fallback) => get(key) is { } v ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;
        var w = new StrengthWeights();
        return new StrengthWeights
        {
            WinHp = D("wh", w.WinHp), LossDamage = D("ld", w.LossDamage), LossTime = D("lt", w.LossTime),
            TimeMs = (int)D("tm", w.TimeMs),
        }.Checked();
    }
}

public sealed record PlacementOptions
{
    /// <summary>Engine seeds every candidate is scored on while searching (the same ones for all).</summary>
    public int SearchSeeds { get; init; } = 2;
    /// <summary>Fresh seeds the finalists are scored on again before one is picked.</summary>
    public int CheckSeeds { get; init; } = 6;
    /// <summary>Distinct layouts scored while searching.</summary>
    public int Budget { get; init; } = 300;
    public int Finalists { get; init; } = 5;
    /// <summary>Also try leaving sockets empty between pieces (players almost never do).</summary>
    public bool Gaps { get; init; } = true;
    /// <summary>Also try taking a piece off the board without putting another on.</summary>
    public bool Drops { get; init; }
    public int Seed { get; init; } = 1;
    /// <summary>More layouts checked with the finalists on the same seeds (place-data --include-current: the
    /// player's own), so one of them wins if it checks best. Not searched from.</summary>
    public IReadOnlyList<int[]> Include { get; init; } = Array.Empty<int[]>();
}

/// <param name="Starts">The pick: each piece's first socket, -1 off the board.</param>
/// <param name="Checked">Its score on the check seeds; CurrentChecked is the current layout's.</param>
/// <param name="Domain">Distinct gapless layouts of the fielded pieces (orders times block offsets).</param>
public sealed record PlacementResult(int[] Starts, double Checked, double CurrentChecked, double Searched,
                                     int Evaluated, long Domain, bool Exhaustive, double Milliseconds)
{
    /// <summary>Every layout scored on the check seeds (the pick among them), best first.</summary>
    public IReadOnlyList<(int[] Starts, double Score)> Finalists { get; init; } = Array.Empty<(int[], double)>();
}

/// <summary>
/// A placement calculator after reference (its Windows worker's ComputePlacement): score layouts
/// with the simulator, cover the whole layout space when it is small and climb from the current
/// layout and random restarts when it is not, then score the best few again on fresh seeds and
/// keep the one that holds up, so a layout that was only lucky on the search seeds is not picked.
///
/// The space: an order of the fielded pieces, where the block starts (only with socket effects on
/// the board), empty sockets between pieces, and which stash pieces are fielded. A climb step
/// swaps two pieces, moves one to another place in the order, shifts the block, moves an empty
/// socket, or trades a fielded piece for a stash piece that fits.
/// </summary>
public static class PlacementSearch
{
    private sealed record Layout(int[] Order, int[] Gaps)
    {
        public Layout With(int[]? order = null, int[]? gaps = null) => new(order ?? Order, gaps ?? Gaps);
    }

    public static PlacementResult Run(PlacementProblem problem, Func<int[], int, double> score,
                                      PlacementOptions? options = null, Func<int[], int, double>? check = null)
    {
        options ??= new PlacementOptions();
        check ??= score;
        var clock = Stopwatch.StartNew();
        var rng = new Random(options.Seed);
        var pieces = problem.Pieces;
        var offsets = problem.EffectSockets.Count > 0;
        var searchSeeds = Enumerable.Range(1, options.SearchSeeds).ToArray();
        var checkSeeds = Enumerable.Range(1001, options.CheckSeeds).ToArray();
        var scored = new Dictionary<string, (double Score, int[] Starts)>();

        int Used(Layout l) => l.Order.Sum(i => pieces[i].Cells) + l.Gaps.Sum();
        int Spare(Layout l) => problem.Width - Used(l);
        int[] Starts(Layout l)
        {
            var starts = Enumerable.Repeat(-1, pieces.Count).ToArray();
            var at = problem.Low;
            for (var k = 0; k < l.Order.Length; k++)
            {
                at += l.Gaps[k];
                starts[l.Order[k]] = at;
                at += pieces[l.Order[k]].Cells;
            }
            return starts;
        }
        double Score(Layout l)
        {
            var starts = Starts(l);
            var key = problem.Key(starts);
            if (scored.TryGetValue(key, out var hit)) return hit.Score;
            var value = searchSeeds.Average(seed => score(starts, seed));
            scored[key] = (value, starts);
            return value;
        }
        bool Spent() => scored.Count >= options.Budget;

        // The current layout, or the pieces in order from the first unlocked socket while they fit.
        Layout start;
        if (problem.Current is { } current && current.Any(s => s >= 0))
        {
            var order = Enumerable.Range(0, pieces.Count).Where(i => current[i] >= 0).OrderBy(i => current[i]).ToArray();
            var gaps = new int[order.Length];
            var at = problem.Low;
            for (var k = 0; k < order.Length; k++)
            {
                gaps[k] = current[order[k]] - at;
                at = current[order[k]] + pieces[order[k]].Cells;
            }
            start = new Layout(order, gaps);
        }
        else
        {
            var order = new List<int>();
            var used = 0;
            foreach (var i in Enumerable.Range(0, pieces.Count))
                if (used + pieces[i].Cells <= problem.Width)
                {
                    order.Add(i);
                    used += pieces[i].Cells;
                }
            start = new Layout(order.ToArray(), new int[order.Count]);
        }
        if (!offsets && start.Gaps.Length > 0 && start.Gaps[0] > 0)
            start = start.With(gaps: start.Gaps.Select((g, k) => k == 0 ? 0 : g).ToArray());
        var currentStarts = problem.Current is { } c0 && c0.Any(s => s >= 0) ? c0 : Starts(start);

        // Gapless layouts of the fielded pieces: distinct orders (pieces of a kind are alike) times offsets.
        var fielded = start.Order;
        var cells = fielded.Sum(i => pieces[i].Cells);
        var blockOffsets = offsets ? problem.Width - cells + 1 : 1;
        var domain = Orders(fielded.Select(i => pieces[i].Kind).ToList()) * blockOffsets;
        var unfielded = Enumerable.Range(0, pieces.Count).Except(fielded).ToList();
        var exhaustive = domain <= options.Budget && unfielded.All(i => pieces[i].Cells > problem.Width - cells);
        if (exhaustive)
            foreach (var order in DistinctOrders(fielded, i => pieces[i].Kind))
                for (var offset = 0; offset < blockOffsets; offset++)
                {
                    var gaps = new int[order.Length];
                    if (gaps.Length > 0) gaps[0] = offset;
                    Score(new Layout(order, gaps));
                }

        IEnumerable<Layout> Neighbours(Layout l)
        {
            var n = l.Order.Length;
            for (var a = 0; a < n; a++)
                for (var b = a + 1; b < n; b++)
                    if (pieces[l.Order[a]].Kind != pieces[l.Order[b]].Kind)
                    {
                        var order = (int[])l.Order.Clone();
                        (order[a], order[b]) = (order[b], order[a]);
                        yield return l.With(order: order);
                    }
            for (var a = 0; a < n; a++)
                for (var b = 0; b < n; b++)
                    if (b != a && b != a + 1 && b != a - 1)
                    {
                        var order = l.Order.ToList();
                        var piece = order[a];
                        order.RemoveAt(a);
                        order.Insert(b, piece);
                        yield return l.With(order: order.ToArray());
                    }
            var spare = Spare(l);
            // The block's offset, then empty sockets between pieces (the offset is Gaps[0]).
            for (var a = offsets ? 0 : 1; a < n; a++)
            {
                if (a > 0 && !options.Gaps) break;
                if (spare > 0) yield return l.With(gaps: Bumped(l.Gaps, a, +1));
                if (l.Gaps[a] > 0)
                {
                    yield return l.With(gaps: Bumped(l.Gaps, a, -1));
                    for (var b = offsets ? 0 : 1; b < n; b++)
                        if (b != a && (b == 0 || options.Gaps))
                            yield return l.With(gaps: Bumped(Bumped(l.Gaps, a, -1), b, +1));
                }
            }
            var outside = Enumerable.Range(0, pieces.Count).Except(l.Order).ToList();
            foreach (var u in outside)
            {
                for (var a = 0; a < n; a++)
                    if (pieces[u].Kind != pieces[l.Order[a]].Kind && pieces[u].Cells <= pieces[l.Order[a]].Cells + spare)
                    {
                        var order = (int[])l.Order.Clone();
                        order[a] = u;
                        yield return l.With(order: order);
                    }
                if (pieces[u].Cells <= spare)
                    for (var a = 0; a <= n; a++)
                    {
                        var order = l.Order.ToList();
                        order.Insert(a, u);
                        var gaps = l.Gaps.ToList();
                        gaps.Insert(a, a == 0 && n > 0 ? gaps[0] : 0);
                        if (a == 0 && n > 0) gaps[1] = 0;
                        yield return new Layout(order.ToArray(), gaps.ToArray());
                    }
            }
            if (options.Drops)
                for (var a = 0; a < n; a++)
                {
                    var order = l.Order.ToList();
                    var gaps = l.Gaps.ToList();
                    order.RemoveAt(a);
                    gaps.RemoveAt(a);
                    yield return new Layout(order.ToArray(), gaps.ToArray());
                }
        }

        // Climb: take the first neighbour that scores higher, until none does or the budget is spent.
        void Climb(Layout from)
        {
            var best = from;
            var bestScore = Score(from);
            for (var moved = true; moved && !Spent();)
            {
                moved = false;
                foreach (var next in Neighbours(best).OrderBy(_ => rng.Next()))
                {
                    if (Spent()) return;
                    if (Score(next) is var s && s > bestScore + 1e-9)
                    {
                        (best, bestScore, moved) = (next, s, true);
                        break;
                    }
                }
            }
        }

        if (exhaustive)
        {
            var top = scored.Values.MaxBy(v => v.Score).Starts;
            Climb(FromStarts(top, pieces, problem.Low));
        }
        Climb(start);
        // Restarts from random orders until the budget is spent or they stop finding new layouts.
        for (var idle = 0; !Spent() && fielded.Length > 1 && idle < 20;)
        {
            var before = scored.Count;
            var gaps = new int[fielded.Length];
            if (offsets) gaps[0] = rng.Next(problem.Width - cells + 1);
            Climb(new Layout(fielded.OrderBy(_ => rng.Next()).ToArray(), gaps));
            idle = scored.Count == before ? idle + 1 : 0;
        }

        // Check the best few, and the current layout, on fresh seeds.
        var finalists = scored.Values.OrderByDescending(v => v.Score).Take(options.Finalists).Select(v => v.Starts).ToList();
        if (!finalists.Any(f => problem.Key(f) == problem.Key(currentStarts))) finalists.Add(currentStarts);
        foreach (var extra in options.Include)
            if (extra.Length == pieces.Count && PlacementCheck.Valid(problem, extra) && !finalists.Any(f => problem.Key(f) == problem.Key(extra)))
                finalists.Add(extra);
        var checkedScores = finalists.Select(f => (Starts: f, Score: checkSeeds.Average(seed => check(f, seed)))).ToList();
        var pick = checkedScores.MaxBy(f => f.Score);
        return new PlacementResult(pick.Starts, pick.Score,
            checkedScores.First(f => problem.Key(f.Starts) == problem.Key(currentStarts)).Score,
            scored.TryGetValue(problem.Key(pick.Starts), out var searched) ? searched.Score : double.NaN,
            scored.Count, domain, exhaustive, clock.Elapsed.TotalMilliseconds)
            { Finalists = checkedScores.OrderByDescending(f => f.Score).ToList() };
    }

    private static int[] Bumped(int[] gaps, int at, int by)
    {
        var copy = (int[])gaps.Clone();
        copy[at] += by;
        return copy;
    }

    private static Layout FromStarts(int[] starts, List<PlacementPiece> pieces, int low)
    {
        var order = Enumerable.Range(0, starts.Length).Where(i => starts[i] >= 0).OrderBy(i => starts[i]).ToArray();
        var gaps = new int[order.Length];
        var at = low;
        for (var k = 0; k < order.Length; k++)
        {
            gaps[k] = starts[order[k]] - at;
            at = starts[order[k]] + pieces[order[k]].Cells;
        }
        return new Layout(order, gaps);
    }

    /// <summary>Distinct orders of a multiset: n! over the factorials of each kind's count.</summary>
    private static long Orders(List<string> kinds)
    {
        double count = 1;
        for (var i = 2; i <= kinds.Count; i++) count *= i;
        foreach (var group in kinds.GroupBy(k => k))
            for (var i = 2; i <= group.Count(); i++) count /= i;
        return (long)Math.Round(Math.Min(count, long.MaxValue / 2.0));
    }

    /// <summary>Every distinct order of the items, pieces of one kind counted once.</summary>
    private static IEnumerable<int[]> DistinctOrders(int[] items, Func<int, string> kind)
    {
        var groups = items.GroupBy(kind).Select(g => g.ToList()).ToList();
        var left = groups.Select(g => g.Count).ToArray();
        var order = new int[items.Length];
        IEnumerable<int[]> Fill(int at)
        {
            if (at == order.Length)
            {
                yield return (int[])order.Clone();
                yield break;
            }
            for (var g = 0; g < groups.Count; g++)
            {
                if (left[g] == 0) continue;
                order[at] = groups[g][groups[g].Count - left[g]];
                left[g]--;
                foreach (var done in Fill(at + 1)) yield return done;
                left[g]++;
            }
        }
        return Fill(0);
    }
}
