using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Run gains for lineups that carry none (place-data --synth-gains, 2026-12-05, opt-in): synthetic lineups and bazaardb
/// boards have no recorded gains, so without this the placement model never sees piece_run move and cannot learn what it
/// does. Gains go ONLY on attributes the card itself defines at its tier and enchantment (the engine's BaseAttributes),
/// because a gain on an attribute the card lacks is either inert (DamageAmount on a Shield-only item: no action reads it,
/// yet piece_run would show it, a feature that does nothing in combat) or changes what the card is (AmmoMax on a card with
/// no ammo makes it an ammo card that stops after AmmoMax uses; any *Amount delta makes CardInstance.Holds true, so auras
/// start writing it). Crit chance and lifesteal, which every card holds at 0, go only on cards with a crit-able amount /
/// damage; cooldown and multicast only on cards with a cooldown; a cooldown never goes under the engine's 1 s floor.
///
/// Realistic: each card, with chance 0.6, gets day-scaled gains on a random subset of its attributes. Extreme ("broken
/// carry", with chance extremeShare of the lineups that get gains): realistic gains on all, then 1-2 cards get 1-2 of their
/// attributes raised 2-10x or by a large flat amount, cooldown cut 30-60%, ammo +1..4, multicast +1..2, crit to 50-100%.
/// </summary>
public static class PlacementGains
{
    private static readonly ECardAttributeType[] Amounts =
    {
        ECardAttributeType.DamageAmount, ECardAttributeType.ShieldApplyAmount, ECardAttributeType.HealAmount,
        ECardAttributeType.BurnApplyAmount, ECardAttributeType.PoisonApplyAmount, ECardAttributeType.RegenApplyAmount,
        ECardAttributeType.HasteAmount, ECardAttributeType.SlowAmount, ECardAttributeType.FreezeAmount, ECardAttributeType.ChargeAmount,
    };
    private static readonly HashSet<ECardAttributeType> Timed = new()
        { ECardAttributeType.HasteAmount, ECardAttributeType.SlowAmount, ECardAttributeType.FreezeAmount, ECardAttributeType.ChargeAmount };
    private static readonly HashSet<ECardAttributeType> Critable = new()
    {
        ECardAttributeType.DamageAmount, ECardAttributeType.ShieldApplyAmount, ECardAttributeType.HealAmount,
        ECardAttributeType.BurnApplyAmount, ECardAttributeType.PoisonApplyAmount,
    };
    /// <summary>Every attribute this injector may write (all are BattleFeatures columns, so all reach piece_run).</summary>
    public static readonly ECardAttributeType[] Injectable = Amounts.Concat(new[]
    {
        ECardAttributeType.CooldownMax, ECardAttributeType.AmmoMax, ECardAttributeType.CritChance,
        ECardAttributeType.Multicast, ECardAttributeType.Lifesteal,
    }).ToArray();

    /// <summary>The card's own attributes at its tier and enchantment, as the engine builds it.</summary>
    public static Dictionary<ECardAttributeType, int> Base(CardRepository repo, GhostPool.Card card)
        => new CardInstance(repo.Items[card.Id], Enum.Parse<ETier>(card.Tier), GhostPool.Enchantment(card.Enchantment), (EContainerSocketId)0)
            .BaseAttributes.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>The attributes a gain may go on, with the card's own value of each.</summary>
    public static List<(ECardAttributeType Type, int Base)> Eligible(Dictionary<ECardAttributeType, int> bases)
    {
        var list = new List<(ECardAttributeType, int)>();
        foreach (var t in Amounts)
            if (bases.GetValueOrDefault(t) > 0) list.Add((t, bases[t]));
        var cooldown = bases.GetValueOrDefault(ECardAttributeType.CooldownMax);
        if (cooldown > CardInstance.MinCooldownMs) list.Add((ECardAttributeType.CooldownMax, cooldown));
        if (cooldown > 0) list.Add((ECardAttributeType.Multicast, bases.GetValueOrDefault(ECardAttributeType.Multicast)));
        if (bases.GetValueOrDefault(ECardAttributeType.AmmoMax) > 0) list.Add((ECardAttributeType.AmmoMax, bases[ECardAttributeType.AmmoMax]));
        if (Critable.Any(t => bases.GetValueOrDefault(t) > 0) && bases.GetValueOrDefault(ECardAttributeType.CritChance) < 100)
            list.Add((ECardAttributeType.CritChance, bases.GetValueOrDefault(ECardAttributeType.CritChance)));
        if (bases.GetValueOrDefault(ECardAttributeType.DamageAmount) > 0 && bases.GetValueOrDefault(ECardAttributeType.Lifesteal) < 100)
            list.Add((ECardAttributeType.Lifesteal, bases.GetValueOrDefault(ECardAttributeType.Lifesteal)));
        return list;
    }

    private static double U(Random r, double a, double b) => a + (b - a) * r.NextDouble();

    /// <summary>A realistic, day-scaled gain on one attribute, or 0.</summary>
    private static int Realistic(ECardAttributeType t, int b, int day, Random r)
    {
        var growth = Math.Min(1.5, 0.1 * day);
        return t switch
        {
            ECardAttributeType.CooldownMax => -(int)Math.Min(b - CardInstance.MinCooldownMs, Math.Round(b * U(r, 0, Math.Min(0.25, 0.025 * day)))),
            ECardAttributeType.AmmoMax => r.Next(1, day >= 6 ? 3 : 2),
            ECardAttributeType.CritChance => Math.Min(100 - b, (int)Math.Round(U(r, 5, Math.Max(5, Math.Min(50, 5 * day))))),
            ECardAttributeType.Multicast or ECardAttributeType.Lifesteal => 0,  // extreme only
            _ when Timed.Contains(t) => (int)Math.Round(b * U(r, 0, Math.Min(0.5, growth))),
            _ => Math.Max(1, (int)Math.Round(b * U(r, 0, growth))),
        };
    }

    /// <summary>An extreme, counterfactual gain on one attribute.</summary>
    public static int Extreme(ECardAttributeType t, int b, Random r) => t switch
    {
        ECardAttributeType.CooldownMax => -(int)Math.Min(b - CardInstance.MinCooldownMs, Math.Round(b * U(r, 0.3, 0.6))),
        ECardAttributeType.AmmoMax => r.Next(1, 5),
        ECardAttributeType.CritChance => Math.Max(1, Math.Min(100, r.Next(50, 101)) - b),
        ECardAttributeType.Multicast => r.Next(1, 3),
        ECardAttributeType.Lifesteal => 100 - b,
        _ when Timed.Contains(t) => Math.Max(0, Math.Min(10_000 - b, (int)Math.Round(b * U(r, 1, 4)))),  // 2-5x, at most 10 s in all
        ECardAttributeType.DamageAmount or ECardAttributeType.ShieldApplyAmount or ECardAttributeType.HealAmount
            => r.NextDouble() < 0.5 ? (int)Math.Round(b * U(r, 1, 9)) : r.Next(100, 1001),
        _ => r.NextDouble() < 0.5 ? (int)Math.Round(b * U(r, 1, 9)) : r.Next(20, 201),  // burn, poison, regen: features stay <= ~10
    };

    /// <summary>The card with delta more of t (b: the card's own value), the total kept in the engine's bounds: a cooldown
    /// never under 1 s, crit and lifesteal at most 100%, haste/slow/freeze/charge at most 10 s.</summary>
    private static GhostPool.Card With(GhostPool.Card card, ECardAttributeType t, int b, int delta)
    {
        var gains = new Dictionary<string, int>(card.Gains ?? new Dictionary<string, int>());
        var had = gains.GetValueOrDefault(t.ToString());
        if (t == ECardAttributeType.CooldownMax) delta = Math.Max(delta, CardInstance.MinCooldownMs - b - had);
        else if (t is ECardAttributeType.CritChance or ECardAttributeType.Lifesteal) delta = Math.Min(delta, 100 - b - had);
        else if (Timed.Contains(t)) delta = Math.Min(delta, 10_000 - b - had);
        if (delta == 0) return card;
        gains[t.ToString()] = had + delta;
        return card with { Gains = gains };
    }

    /// <summary>Gains on every card of the lineup that carries none (in place). Returns the mode ("realistic"/"extreme") and
    /// the carries' indexes.</summary>
    public static (string Mode, List<int> Carries) Inject(CardRepository repo, List<(GhostPool.Card Card, int At)> lineup, int day,
                                                          double extremeShare, Random r)
    {
        var open = Enumerable.Range(0, lineup.Count).Where(n => lineup[n].Card.Gains is null || lineup[n].Card.Gains!.Count == 0)
            .Select(n => (N: n, Eligible: Eligible(Base(repo, lineup[n].Card)))).Where(p => p.Eligible.Count > 0).ToList();
        foreach (var (n, eligible) in open)
        {
            if (r.NextDouble() >= 0.6) continue;
            var card = lineup[n].Card;
            foreach (var (t, b) in eligible)
                if (r.NextDouble() < (t == ECardAttributeType.CooldownMax || t == ECardAttributeType.CritChance ? 0.3 : 0.5))
                    card = With(card, t, b, Realistic(t, b, day, r));
            lineup[n] = (card, lineup[n].At);
        }
        var carries = new List<int>();
        if (open.Count == 0 || r.NextDouble() >= extremeShare) return ("realistic", carries);
        foreach (var (n, eligible) in open.OrderBy(_ => r.Next()).Take(r.Next(1, 3)))
        {
            var card = lineup[n].Card;
            foreach (var (t, b) in eligible.OrderBy(_ => r.Next()).Take(r.Next(1, 3)))
                card = With(card, t, b, Extreme(t, b, r));
            lineup[n] = (card, lineup[n].At);
            carries.Add(n);
        }
        return ("extreme", carries);
    }

    /// <summary>A pair edit (place-data --synth-pair-gain): ONE card gets ONE extreme gain on an attribute it defines, the
    /// cards, tiers and enchantments unchanged, so the twin differs from its pair only in that card's piece_run. Null when
    /// no editable card has an eligible attribute.</summary>
    public static object? Edit(CardRepository repo, List<(GhostPool.Card Card, int At)> lineup, Func<int, bool> editable, Random r)
    {
        var options = Enumerable.Range(0, lineup.Count).Where(editable)
            .Select(n => (N: n, Eligible: Eligible(Base(repo, lineup[n].Card)))).Where(p => p.Eligible.Count > 0).ToList();
        if (options.Count == 0) return null;
        var (pick, eligible) = options[r.Next(options.Count)];
        var (t, b) = eligible[r.Next(eligible.Count)];
        var before = lineup[pick].Card.Gains?.GetValueOrDefault(t.ToString()) ?? 0;
        lineup[pick] = (With(lineup[pick].Card, t, b, Extreme(t, b, r)), lineup[pick].At);
        var delta = (lineup[pick].Card.Gains?.GetValueOrDefault(t.ToString()) ?? 0) - before;
        if (delta == 0) return null;
        return new { kind = "gain", id = lineup[pick].Card.Id, attr = t.ToString(), delta };
    }

    /// <summary>
    /// place-gains-check --ghosts POOL [--boards N 20] [--seed 1] [--threads 2] [--out summary.json]: on N synthetic-style
    /// lineups (one real board's items each, gains stripped), injects realistic and extreme gains and checks that (1) every
    /// injected attribute is one the card defines (the engine's BaseAttributes), (2) piece_run stays finite and within
    /// |x| &lt;= 50, (3) an extreme gain on one card changes the dummy output (and how often it changes the best layout among
    /// a few), and shows, per card, what a gain on an attribute the card LACKS does (DamageAmount on a no-damage card:
    /// output unchanged; AmmoMax on a no-ammo card: behaviour changed).
    /// </summary>
    public static int Check(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int Int(string key, int fallback) => int.TryParse(Arg(key), out var v) ? v : fallback;
        PlacementCheck.InstallTransforms(repo);
        var data = RunData.Load(repo.SourcePath);
        var seed = Int("--seed", 1);
        var boards = GhostPool.Load(Arg("--ghosts")!).Boards.Where(b => b.Items.Count(c => repo.Items.ContainsKey(c.Id)) >= 3 && b.Day >= 3)
            .OrderBy(b => b.Key, StringComparer.Ordinal).ToList();
        var pick = new Random(seed);
        var chosen = Enumerable.Range(0, Int("--boards", 20)).Select(_ => boards[pick.Next(boards.Count)]).ToList();
        var rows = new CheckRow[chosen.Count];
        Parallel.For(0, chosen.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", 2) }, k =>
        {
            var board = chosen[k];
            PlacementCheck.Enter(board);
            var r = new Random(seed * 1_000_003 + k);
            var bare = board.Items.Where(c => repo.Items.ContainsKey(c.Id)).OrderBy(c => c.Position)
                .Select(c => (Card: c with { Gains = null, Position = 0, Zone = 0 }, At: -2)).ToList();
            var (low, high) = SocketBoard.UnlockedRange(board.Attributes.GetValueOrDefault("Level", 1));
            while (bare.Sum(p => p.Card.Cells(repo)) > high - low + 1) bare.RemoveAt(bare.Count - 1);
            PlacementProblem Problem(List<(GhostPool.Card Card, int At)> l) => PlacementCheck.Problem(repo, board, l.Select(p => p.Card).ToList(), low, high, null);
            int[] Gapless(PlacementProblem p, IReadOnlyList<int> order)
            {
                var starts = Enumerable.Repeat(-1, p.Pieces.Count).ToArray();
                var at = p.Low;
                foreach (var i in order) { starts[i] = at; at += p.Pieces[i].Cells; }
                return starts;
            }
            double Out(PlacementProblem p, int[] s) => new[] { 1, 2 }.Average(x => PlacementScore.Output(p)(s, x));

            // (1) + (2): realistic, then extreme, injections.
            var bad = new List<string>();
            var injected = 0;
            var maxAbs = 0.0;
            var finite = true;
            foreach (var extreme in new[] { 0.0, 1.0 })
            {
                var lineup = bare.ToList();
                PlacementGains.Inject(repo, lineup, board.Day, extreme, r);
                foreach (var (card, _) in lineup)
                {
                    var bases = Base(repo, card);
                    foreach (var name in (card.Gains ?? new Dictionary<string, int>()).Keys)
                    {
                        injected++;
                        var t = Enum.Parse<ECardAttributeType>(name);
                        var ok = t is ECardAttributeType.CritChance or ECardAttributeType.Lifesteal or ECardAttributeType.Multicast
                            ? Eligible(bases).Any(e => e.Type == t) : bases.GetValueOrDefault(t) > 0;
                        if (!ok) bad.Add($"{repo.Items[card.Id].InternalName}:{name}");
                    }
                }
                foreach (var piece in Problem(lineup).Pieces)
                    foreach (var x in piece.Run)
                    {
                        finite &= float.IsFinite(x);
                        maxAbs = Math.Max(maxAbs, Math.Abs(x));
                    }
            }

            // (3): one card, one extreme gain: does the output move, and does the best of a few layouts move?
            var baseProblem = Problem(bare);
            var orders = Enumerable.Range(0, 6).Select(_ => Enumerable.Range(0, bare.Count).OrderBy(_ => r.Next()).ToList()).ToList();
            var edited = bare.ToList();
            var edit = Edit(repo, edited, _ => true, r);
            var gainProblem = Problem(edited);
            var before = orders.Select(o => Out(baseProblem, Gapless(baseProblem, o))).ToList();
            var after = orders.Select(o => Out(gainProblem, Gapless(gainProblem, o))).ToList();
            var outputMoved = edit is not null && Math.Abs(before.Sum() - after.Sum()) > 1e-6;
            var bestMoved = edit is not null && before.IndexOf(before.Max()) != after.IndexOf(after.Max());

            // A gain on an attribute the card LACKS: DamageAmount on a card without it, AmmoMax on a card without ammo.
            object? Lacking(ECardAttributeType t, int delta)
            {
                var n = Enumerable.Range(0, bare.Count).FirstOrDefault(i => !Base(repo, bare[i].Card).ContainsKey(t), -1);
                if (n < 0) return null;
                var l = bare.ToList();
                l[n] = (With(l[n].Card, t, 0, delta), l[n].At);
                var p = Problem(l);
                var o = orders[0];
                var (x, y) = (Out(baseProblem, Gapless(baseProblem, o)), Out(p, Gapless(p, o)));
                return new { card = repo.Items[bare[n].Card.Id].InternalName, attr = t.ToString(), delta, output_before = Math.Round(x, 1),
                             output_after = Math.Round(y, 1), changed = Math.Abs(x - y) > 1e-6, run_col = p.Pieces[n].Run.Select(v => Math.Round(v, 2)).Where(v => v != 0).ToArray() };
            }
            var lacking = (Damage: Lacking(ECardAttributeType.DamageAmount, 500), Ammo: Lacking(ECardAttributeType.AmmoMax, 2));
            rows[k] = new CheckRow(board.Key, board.Day, bare.Count, injected, bad, finite, Math.Round(maxAbs, 2), edit, outputMoved, bestMoved,
                                   lacking.Damage, lacking.Ammo);
        });
        bool Changed(object? o) => o is not null && (bool)o.GetType().GetProperty("changed")!.GetValue(o)!;
        var summary = new
        {
            boards = rows.Length, injected = rows.Sum(x => x.Injected), bad = rows.SelectMany(x => x.Bad).ToList(),
            all_finite = rows.All(x => x.Finite), max_abs_run = rows.Max(x => x.MaxAbsRun),
            edits = rows.Count(x => x.Edit is not null), output_moved = rows.Count(x => x.OutputMoved), best_moved = rows.Count(x => x.BestMoved),
            lacking_damage_cases = rows.Count(x => x.LackingDamage is not null), lacking_damage_changed = rows.Count(x => Changed(x.LackingDamage)),
            lacking_ammo_cases = rows.Count(x => x.LackingAmmo is not null), lacking_ammo_changed = rows.Count(x => Changed(x.LackingAmmo)),
            rows,
        };
        var json = JsonConvert.SerializeObject(summary, Formatting.Indented);
        if (Arg("--out") is { } path) File.WriteAllText(path, json);
        Console.WriteLine(json);
        return summary.bad.Count == 0 && summary.all_finite ? 0 : 1;
    }

    private sealed record CheckRow(string Key, int Day, int Pieces, int Injected, List<string> Bad, bool Finite, double MaxAbsRun, object? Edit,
                                   bool OutputMoved, bool BestMoved, object? LackingDamage, object? LackingAmmo);
}
