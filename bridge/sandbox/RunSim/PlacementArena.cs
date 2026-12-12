using System.Collections.Concurrent;
using BazaarGameShared.Domain.Core.Types;
using Newtonsoft.Json;

namespace BazaarSandbox.RunSim;

/// <summary>
/// G1 placement practice on real boards. A real player's board (ghost pool) is set up as a run
/// moment: its items wait in the stash, its skills and socket effects are in place, and the
/// policy lays the items out with the run's own "place" decisions (RunSim/PolicyPlacement.cs).
///
///   placement-arena --ghosts PATH [--hero Vanessa] [--envs 8] [--seed 1] [--vs 16] [--refs]
///                   [--boards train|holdout] [--split train|eval]
///     env-server's protocol (same header and records); one episode is one board. At its end the
///     layout fights --vs same-day boards of --split (fixed seeds); reward = its win rate. With
///     --refs the same fights are also played by the player's own layout and by the rule
///     (Rebalance + Arrange, no target board), and the totals carry all three in thousandths:
///     ep_wins = policy, ep_losses = player, ep_days = rule.
///   record-placement --ghosts PATH --out place.bin [--all-heroes]
///     behaviour-cloning rows (record-bot's format) of the players' own layouts, train boards
///     outside the hold-out.
///
/// Boards: train-split boards of the hero (all heroes with --all-heroes) with at least 3 items
/// and a layout that fits their level; every 7th of them (by pool line) is the hold-out, kept
/// out of record-placement and used by --boards holdout. --split eval opponents are for
/// measuring only. Read-only: nothing here changes how runs play.
/// </summary>
public static class PlacementArena
{
    private static string? Arg(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>Boards a layout can be learned from, with whether each is in the hold-out.</summary>
    private static List<(GhostPool.Board Board, bool Holdout)> Boards(CardRepository repo, RunData data, GhostPool all,
                                                                     string? evalFrom, Func<GhostPool.Board, bool> hero)
    {
        var list = new List<(GhostPool.Board, bool)>();
        for (var i = 0; i < all.Boards.Count; i++)
        {
            var b = all.Boards[i];
            if (!GhostPool.Trains(b, evalFrom) || !hero(b)) continue;
            var items = b.Items.Where(c => repo.Items.ContainsKey(c.Id) && data.Cards.ContainsKey(c.Id)).ToList();
            if (items.Count < 3 || items.Count != b.Items.Count()) continue;
            if (RunSimulator.ArenaLevel(b, data) is null) continue;
            list.Add((b, i % 7 == 0));
        }
        return list;
    }

    public static int Record(CardRepository repo, string dbPath, string[] args)
    {
        var evalFrom = Arg(args, "--eval-from");
        var heroOnly = Arg(args, "--hero") ?? "Vanessa";
        var allHeroes = args.Contains("--all-heroes");
        var data = RunData.Load(dbPath);
        var all = GhostPool.Load(Arg(args, "--ghosts")!);
        var train = all.Where(b => GhostPool.Trains(b, evalFrom));
        var vocab = EnvServer.Vocabulary(EnvServer.VocabPath);
        var boards = Boards(repo, data, all, evalFrom, b => allHeroes || b.Hero == heroOnly).Where(p => !p.Holdout).ToList();
        var encoders = new Dictionary<string, EnvServer.Encoder>();
        using var file = new BinaryWriter(File.Create(Arg(args, "--out") ?? "place.bin"));
        var header = JsonConvert.SerializeObject(new
        {
            EnvServer.G, EnvServer.E, EnvServer.F, EnvServer.O, P = 1, vocab = vocab.Count + 1,
            record_bytes = EnvServer.Record.Bytes + EnvServer.E * 4, row_bytes = EnvServer.Record.Bytes + EnvServer.E * 4 + 8,
            hero = heroOnly, all_heroes = allHeroes, decision_kinds = EnvServer.DecisionKinds,
            option_kinds = EnvServer.OptionKinds, heroes = EnvServer.Heroes,
        });
        file.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
        var rows = 0;
        var prior = new Prior(train, heroOnly);
        var shuffle = new Random(20261021);
        foreach (var (board, _) in boards)
        {
            if (!encoders.TryGetValue(board.Hero, out var encoder))
                encoders[board.Hero] = encoder = new EnvServer.Encoder(vocab, board.Hero, data) { Positions = true };
            var sim = new RunSimulator(data, repo, train, prior, new RunConfig { Hero = board.Hero }, 1);
            var teacher = new Teacher(board, encoder);
            sim.Policy = teacher;
            sim.PolicyPlacement = true;
            sim.ArenaSetup(board, shuffle: shuffle);  // the stash order must not give the layout away
            sim.ArenaPlace();
            foreach (var (record, action) in teacher.Rows)
            {
                file.Write(record);
                file.Write(action);
                file.Write(0f);
            }
            rows += teacher.Rows.Count;
        }
        Console.Error.WriteLine($"{rows} place decisions from {boards.Count} boards");
        return 0;
    }

    /// <summary>Answers place decisions with the player's own layout and keeps them as rows.</summary>
    private sealed class Teacher : IRunPolicy
    {
        private readonly List<(Guid Id, string Tier, int Socket)> _layout;
        private readonly EnvServer.Encoder _encoder;
        public readonly List<(byte[] Record, int Action)> Rows = new();

        public Teacher(GhostPool.Board board, EnvServer.Encoder encoder)
        {
            _layout = board.Items.Select(c => (c.Id, c.Tier, c.Position)).ToList();
            _encoder = encoder;
        }

        public int Choose(RunSimulator run, Decision decision)
        {
            var cursor = decision.Options[0].Price;
            var here = _layout.FindIndex(p => p.Socket == cursor);
            int chosen;
            if (here >= 0)
            {
                chosen = decision.Options.FindIndex(o => o.Kind == "place" && o.Card == _layout[here].Id && o.Tier == _layout[here].Tier);
                _layout.RemoveAt(here);
            }
            else if (_layout.Count > 0) chosen = decision.Options.FindIndex(o => o.Kind == "skip");
            else chosen = decision.Options.FindIndex(o => o.Kind == "pass");
            if (chosen < 0) chosen = decision.Options.Count - 1;  // never seen: the layout was checked
            var index = EnvServer.ToRecordIndex(decision.Options.Count, chosen);
            if (index >= 0)
            {
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                    _encoder.Write(writer, run.Observe(), decision, 0, false, placement: run.Placement());
                Rows.Add((buffer.ToArray(), index));
            }
            return chosen;
        }
    }

    public static int Execute(CardRepository repo, string dbPath, string[] args)
    {
        var envs = int.TryParse(Arg(args, "--envs"), out var n) ? n : 8;
        var baseSeed = int.TryParse(Arg(args, "--seed"), out var s) ? s : 1;
        var hero = Arg(args, "--hero") ?? "Vanessa";
        var split = Arg(args, "--split") ?? "train";
        var evalFrom = Arg(args, "--eval-from");
        var vs = int.TryParse(Arg(args, "--vs"), out var v) ? v : 16;
        var refs = args.Contains("--refs");
        var holdout = (Arg(args, "--boards") ?? "train") == "holdout";

        var protocol = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        var data = RunData.Load(dbPath);
        var all = GhostPool.Load(Arg(args, "--ghosts")!);
        var train = all.Where(b => GhostPool.Trains(b, evalFrom));
        var opponents = split == "eval" ? all.Where(b => GhostPool.Evals(b, evalFrom)) : train;
        var byDay = opponents.Boards.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        var boards = Boards(repo, data, all, evalFrom, b => b.Hero == hero)
            .Where(p => p.Holdout == holdout && p.Board.Day >= 2 && byDay.ContainsKey(p.Board.Day)).Select(p => p.Board).ToList();
        var vocab = EnvServer.Vocabulary(EnvServer.VocabPath);
        var prior = new Prior(train, hero);
        var slots = Enumerable.Range(0, envs).Select(i => new ArenaSlot(
            () => new RunSimulator(data, repo, train, prior, new RunConfig { Hero = hero }, baseSeed + i),
            boards, byDay, vs, refs, baseSeed + i)).ToList();
        var encoder = new EnvServer.Encoder(vocab, hero, data) { Positions = true };
        var header = JsonConvert.SerializeObject(new
        {
            EnvServer.G, EnvServer.E, EnvServer.F, EnvServer.O, P = 1, vocab = vocab.Count + 1, envs,
            record_bytes = EnvServer.Record.Bytes + EnvServer.E * 4, hero, split, eval_from = evalFrom,
            opponents = opponents.Boards.Count, boards = boards.Count, arena = true, vs, refs, placement = true,
            decision_kinds = EnvServer.DecisionKinds, option_kinds = EnvServer.OptionKinds, heroes = EnvServer.Heroes,
        });
        var output = new BinaryWriter(new BufferedStream(protocol, 1 << 16));
        output.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
        output.Flush();
        var input = new BinaryReader(Console.OpenStandardInput());
        foreach (var slot in slots) slot.Begin();
        foreach (var slot in slots) encoder.Write(output, slot.Observation!, slot.Pending, 0, false, placement: slot.Placement);
        output.Flush();
        while (true)
        {
            int[] actions;
            try
            {
                actions = Enumerable.Range(0, envs).Select(_ => input.ReadInt32()).ToArray();
            }
            catch (EndOfStreamException)
            {
                return 0;
            }
            for (var i = 0; i < envs; i++)
            {
                var slot = slots[i];
                slot.Step(EnvServer.FromRecordIndex(slot.Pending?.Options.Count ?? 0, actions[i]));
                if (slot.Finished)
                {
                    var (reward, totals) = (slot.Reward, slot.Totals);
                    slot.Step(0);
                    encoder.Write(output, slot.Observation!, slot.Pending, reward, true, totals, slot.Placement);
                }
                else encoder.Write(output, slot.Observation!, slot.Pending, 0, false, placement: slot.Placement);
            }
            output.Flush();
        }
    }

    /// <summary>One board at a time on its own thread, paused at every place decision.</summary>
    private sealed class ArenaSlot : IRunPolicy
    {
        private readonly Func<RunSimulator> _make;
        private readonly List<GhostPool.Board> _boards;
        private readonly Dictionary<int, List<GhostPool.Board>> _byDay;
        private readonly int _vs, _seed;
        private readonly bool _refs;
        private readonly SemaphoreSlim _toRun = new(0), _toServer = new(0);
        private int _action;
        private RunSimulator? _sim;

        public Decision? Pending;
        public RunObservation? Observation;
        public List<(Held Held, int Socket)>? Placement;
        public bool Finished;
        public float Reward;
        public (int Wins, int Losses, int Days) Totals;

        public ArenaSlot(Func<RunSimulator> make, List<GhostPool.Board> boards, Dictionary<int, List<GhostPool.Board>> byDay,
                         int vs, bool refs, int seed)
            => (_make, _boards, _byDay, _vs, _refs, _seed) = (make, boards, byDay, vs, refs, seed);

        public int Choose(RunSimulator run, Decision decision)
        {
            Pending = decision;
            Observation = run.Observe();
            Placement = run.Placement();
            _toServer.Release();
            _toRun.Wait();
            return _action;
        }

        public void Begin()
        {
            new Thread(Loop) { IsBackground = true, Name = $"arena-{_seed}" }.Start();
            _toServer.Wait();
        }

        public void Step(int action)
        {
            _action = action;
            _sim?.InstallTransforms();
            _toRun.Release();
            _toServer.Wait();
        }

        private void Loop()
        {
            var rng = new Random(Seeds.Of(_seed, Seeds.Stream.Arena));
            var episode = 0;
            while (true)
            {
                Finished = false;
                var board = _boards[rng.Next(_boards.Count)];
                var same = _byDay[board.Day];
                var opponents = Enumerable.Range(0, _vs).Select(_ => same[rng.Next(same.Count)]).ToList();
                var seedBase = 100_000 + 1000 * (episode++ % 1000);
                _sim = _make();
                _sim.Policy = this;
                _sim.PolicyPlacement = true;
                _sim.InstallTransforms();
                _sim.ArenaSetup(board, shuffle: rng);
                var asked = _sim.ArenaPlace();
                if (!asked) continue;  // nothing to decide: no record, next board
                var policy = _sim.ArenaScore(opponents, seedBase);
                int player = 0, rule = 0;
                if (_refs)
                {
                    _sim.ArenaSetup(board);
                    _sim.ArenaOriginal(board);
                    player = (int)Math.Round(1000 * _sim.ArenaScore(opponents, seedBase));
                    _sim.ArenaSetup(board, shuffle: rng);
                    _sim.ArenaRule();
                    rule = (int)Math.Round(1000 * _sim.ArenaScore(opponents, seedBase));
                }
                Observation = _sim.Observe();
                Placement = _sim.Placement();
                Reward = (float)policy;
                Totals = ((int)Math.Round(1000 * policy), player, rule);
                Pending = null;
                Finished = true;
                _toServer.Release();
                _toRun.Wait();
            }
        }
    }
}

public sealed partial class RunSimulator
{
    /// <summary>A ghost board's level: its recorded Level, else the lowest whose unlocked
    /// sockets hold its layout; null when the layout does not fit or overlaps.</summary>
    internal static int? ArenaLevel(GhostPool.Board board, RunData data)
    {
        var cells = new bool[SocketBoard.Count];
        int lo = 99, hi = -1;
        foreach (var c in board.Items)
        {
            if (!data.Cards.TryGetValue(c.Id, out var meta)) return null;
            var taken = GhostPool.Grown(new Held { Card = meta, Tier = c.Tier }, c).Cells;
            for (var k = c.Position; k < c.Position + taken; k++)
            {
                if (k < 0 || k >= SocketBoard.Count || cells[k]) return null;
                cells[k] = true;
            }
            lo = Math.Min(lo, c.Position);
            hi = Math.Max(hi, c.Position + taken - 1);
        }
        var level = board.Attributes.TryGetValue("Level", out var l) && l > 0 ? l : 1;
        while (SocketBoard.UnlockedRange(level) is var (low, high) && (lo < low || hi > high))
        {
            if (level >= 10) return null;
            level++;
        }
        return level;
    }

    /// <summary>Arena: this simulator at a ghost board's moment, its items in the stash (in random
    /// order with shuffle), skills and socket effects in place.</summary>
    internal void ArenaSetup(GhostPool.Board board, Random? shuffle = null)
    {
        _day = Math.Max(1, board.Day);
        _level = ArenaLevel(board, _data) ?? 1;
        _healthMax = board.HealthMax;
        (_healthMaxToday, _healthMaxThisHour) = (0, 0);
        _regen = board.Attributes.GetValueOrDefault("HealthRegen");
        _gold = board.Attributes.GetValueOrDefault("Gold");
        _income = board.Attributes.GetValueOrDefault("Income");
        _prestige = board.Attributes.GetValueOrDefault("Prestige", _data.PrestigeInitial);
        _xp = board.Attributes.GetValueOrDefault("Experience");
        // The hidden counters (RunCounters.cs) as far as the ghost records them; ghost boards carry none
        // today, so they start at 0, not at a previous arena run's values.
        for (var n = 3; n < _counters.Length; n++) _counters[n] = board.Attributes.GetValueOrDefault($"Custom_{n}");
        _board.Clear();
        _stash.Clear();
        _skills.Clear();
        _sockets = new SocketBoard();
        _placed = null;
        _targetOrder = new List<Guid>();
        _target = new HashSet<Guid>();
        Held Make(GhostPool.Card c) => GhostPool.Grown(new Held
            { Card = _data.Cards[c.Id], Tier = c.Tier, Enchantment = string.IsNullOrEmpty(c.Enchantment) ? null : c.Enchantment }, c);
        var items = board.Items.Select(Make).ToList();
        if (shuffle is not null) items = items.OrderBy(_ => shuffle.Next()).ToList();
        _stash.AddRange(items);
        foreach (var c in board.Skills)
            if (_data.Cards.ContainsKey(c.Id)) _skills.Add(Make(c));
        foreach (var c in board.SocketEffects)
            if (_data.SocketEffects.TryGetValue(c.Id, out var meta))
                _sockets.Sockets[c.Position] = new SocketBoard.Effect(meta, c.Tier,
                    _data.MusicNotes.TryGetValue(meta.Id, out var note) ? note : null);
    }

    /// <summary>Arena: the policy lays out the stash; false when it was never asked.</summary>
    internal bool ArenaPlace()
    {
        var asked = false;
        var policy = Policy!;
        Policy = new Counting(policy, () => asked = true);
        try
        {
            PlaceByPolicy();
        }
        finally
        {
            Policy = policy;
        }
        return asked;
    }

    private sealed class Counting(IRunPolicy inner, Action asked) : IRunPolicy
    {
        public int Choose(RunSimulator run, Decision decision)
        {
            asked();
            return inner.Choose(run, decision);
        }
    }

    /// <summary>Arena: the rule's layout (Rebalance + Arrange with no target board).</summary>
    internal void ArenaRule()
    {
        _placed = null;
        Rebalance();
    }

    /// <summary>Arena: the player's own layout, as recorded (after ArenaSetup without shuffle).</summary>
    internal void ArenaOriginal(GhostPool.Board board)
    {
        var items = _stash.ToList();
        _stash.Clear();
        _board.Clear();
        _board.AddRange(items);
        _placed = items.Select((h, i) => (h, board.Items.ElementAt(i).Position)).ToList();
    }

    /// <summary>Arena: share of fights the current layout wins against the boards (fixed seeds).</summary>
    internal double ArenaScore(List<GhostPool.Board> opponents, int seedBase)
    {
        var wins = 0;
        for (var k = 0; k < opponents.Count; k++)
            if (Fight(GhostPool.Build(_repo, opponents[k], BazaarGameShared.Domain.Core.Types.ECombatantId.Opponent, "ghost"),
                      seedBase + k).Won)
                wins++;
        return opponents.Count == 0 ? 0 : wins / (double)opponents.Count;
    }
}
