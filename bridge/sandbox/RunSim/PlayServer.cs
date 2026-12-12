using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// One run a person plays by hand (tools/sim_play/play.py puts a web page on it):
///
///   play [--hero Vanessa] [--seed 1] --ghosts ghost_pool.jsonl [--split eval|train|all] [--eval-from yyyy-MM-dd] [--no-odds]
///        [--crn] [--keep-alive] [--placement-model CMD|unix:PATH [--placement-provider model|model-pick]
///        [--pick-objective output|versus] [--pick-vs 8]]
///
/// --crn: common random numbers (RunSimulator.Crn): PvP opponents and fights, monster fights and shop deals on streams
/// keyed by day, hour, visit and deal, so runs of one seed that part at a decision meet the same ones afterwards.
///
/// Reset (one run per process at a time, the loaded data reused): at any decision, the line
/// {"reset": {"seed": 42, "hero": "Vanessa", "prefix": [answers]}} ends the run and starts a new one (seed, hero:
/// the last ones if left out), plays the prefix's answers (option indexes, {"arrange": [...]}, {"arrange": "rule"},
/// exactly as on stdin) without printing, then prints the message of the decision reached (or the result if the
/// prefix ended the run). After a run's result the process exits, unless --keep-alive: then it waits for a reset.
///
/// --no-odds: no "odds" (null): the 24 fights per monster and per PvP opponent, again after every arrange, are not fought
/// (they are on seeds of their own, so the run is the same with or without them).
///
/// The run is the RL environment's (EnvServer): the same opponents by split, the same encounter
/// tiers, and the person makes every decision the policy makes, including which item an upgrade
/// or enchantment goes to (PolicyTargets). The person also keeps the board as in the game: at any
/// decision, {"arrange": [first socket per piece, -1 for the stash]} (pieces in "pieces" order) moves
/// items between board sockets and the stash, and {"arrange": "rule"} lets the rule lay it out again;
/// {"arrange": "model"} lets the placement model (--placement-model) lay it out (the rule without one).
/// Fights use that layout (PlacementProvider); an item taken later goes to the first free socket,
/// else the stash. Selling is the shop's own sell options; what has no room is not offered (live: the
/// server refuses it), so the person sells first. On stdout, one JSON line per decision ({"state", "decision", "pieces", "today",
/// "days"}, again after each arrange) and a last one with the result ({"result", ...}); on stdin, one
/// line each: the chosen option's index or an arrange. Everything else goes to stderr.
/// </summary>
public static class PlayServer
{
    public static int Execute(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var hero = Arg("--hero") ?? "Vanessa";
        var seed = int.TryParse(Arg("--seed"), out var s) ? s : 1;
        var split = Arg("--split") ?? "eval";
        var evalFrom = Arg("--eval-from");
        var noOdds = args.Contains("--no-odds");
        var crn = args.Contains("--crn");
        var keepAlive = args.Contains("--keep-alive");
        // --placement-model CMD|unix:PATH: {"arrange": "model"} lays the board out by the placement model
        // (--placement-provider model-pick: the simulator picks among its candidates, --pick-objective output|versus).
        var providerName = Arg("--placement-provider") ?? "model";
        if (providerName is not ("model" or "model-pick")) throw new ArgumentException("--placement-provider model|model-pick");

        var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(Console.Error);

        // Loaded once and only read by a run, so a reset reuses them: the card table, the run data, the pools, the
        // encounter tiers, and the prior per hero.
        var data = RunData.Load(dbPath);
        var all = GhostPool.Load(Arg("--ghosts") ?? throw new ArgumentException("--ghosts PATH"));
        var train = all.Where(b => GhostPool.Trains(b, evalFrom));
        var opponents = split switch
        {
            "train" => train,
            "all" => all,
            _ => all.Where(b => GhostPool.Evals(b, evalFrom)),
        };
        var tierFile = Arg("--encounter-tiers") ?? RunConfig.DefaultEncounters;
        var tiers = File.Exists(tierFile) ? JObject.Parse(File.ReadAllText(tierFile)) : null;
        var priors = new Dictionary<string, Prior>();

        Game Start(int runSeed, string runHero)
        {
            if (!priors.TryGetValue(runHero, out var prior)) priors[runHero] = prior = new Prior(train, runHero);
            var config = new RunConfig { Hero = runHero };
            if (tiers is not null) config.EncounterTiersByDay = tiers;
            var sim = new RunSimulator(data, repo, opponents, prior, config, runSeed) { PolicyTargets = true, Crn = crn };
            sim.InstallTransforms();  // the static transform picker points at this run (the last one's thread has ended)
            return new Game(sim, runSeed);
        }

        using var model = Arg("--placement-model") is { } modelCommand
            ? ModelPlacement.FromArgs(modelCommand, providerName == "model-pick", Arg, repo, Arg("--pick-objective") == "versus" ? train : null)
            : null;
        var game = Start(seed, hero);
        var replay = new Queue<string>();
        while (true)
        {
            var reset = Play(game, replay, output, noOdds, model, out var eof);
            if (eof) return 0;
            if (reset is null)
            {
                output.WriteLine(JsonConvert.SerializeObject(new JObject
                {
                    ["result"] = game.Result,
                    ["state"] = State(game.Sim),
                    ["today"] = game.Sim.PlayToday.DeepClone(),
                    ["days"] = game.Sim.PlayDays.Count,
                }));
                // Without --keep-alive the process ends with the run, as it always did (bazaar_llm_play's sim.py).
                if (!keepAlive) return 0;
                while (reset is null)
                {
                    var line = Console.In.ReadLine();
                    if (line is null) return 0;
                    reset = ResetCommand(line);
                }
            }
            game.Stop();
            seed = (int?)reset["seed"] ?? seed;
            hero = (string?)reset["hero"] ?? hero;
            replay = new Queue<string>(((reset["prefix"] as JArray) ?? new JArray()).Select(AsLine));
            game = Start(seed, hero);
        }
    }

    /// <summary>A reset line: {"reset": {"seed": 42, "hero": "Vanessa", "prefix": [answers]}} (each part optional), else null.</summary>
    private static JObject? ResetCommand(string line)
    {
        if (!line.TrimStart().StartsWith('{')) return null;
        try { return JObject.Parse(line)["reset"] is { } reset ? reset as JObject ?? new JObject() : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>A prefix answer as the stdin line it stands for: 3 -> "3", {"arrange": [...]} -> its JSON.</summary>
    private static string AsLine(JToken answer) => answer.Type switch
    {
        JTokenType.String => (string)answer!,
        JTokenType.Object or JTokenType.Array => answer.ToString(Formatting.None),
        _ => answer.ToString(),
    };

    /// <summary>Plays the game's decisions: the replay's answers first, without a word on stdout, then the person's from
    /// stdin, each decision's message printed before its answer is read. Both go through the same handling, so a run
    /// replayed from its answers stands where the run answered live did. Returns a reset command read from stdin, or
    /// null once the run is over (eof: stdin closed).</summary>
    private static JObject? Play(Game game, Queue<string> replay, StreamWriter output, bool noOdds, ModelPlacement? model, out bool eof)
    {
        eof = false;
        var (sim, person) = (game.Sim, game.Person);
        while (person.Next())
        {
            sim.PlayReconcile();
            while (true)
            {
                string line;
                if (replay.Count > 0) line = replay.Dequeue();
                else
                {
                    output.WriteLine(JsonConvert.SerializeObject(Message(sim, person.Pending!, noOdds)));
                    var read = Console.In.ReadLine();
                    if (read is null)
                    {
                        eof = true;
                        return null;
                    }
                    if (ResetCommand(read) is { } reset) return reset;
                    line = read;
                }
                if (line.TrimStart().StartsWith('{'))
                {
                    // The run's thread waits in Choose, so the board can change hands here.
                    var laidOut = false;
                    try
                    {
                        var arrange = JObject.Parse(line)["arrange"];
                        // "model": the placement model's layout (--placement-model); without one, or if it has no
                        // valid layout, the rule's, as for "rule".
                        if (arrange?.Type == JTokenType.String && (string)arrange! == "model" && model is not null
                            && model.Ranked(sim.PlacementProblem()).Any(sim.PlayArrange)) laidOut = true;
                        else if (arrange?.Type == JTokenType.String) { sim.PlayRule(); laidOut = true; }
                        else if (arrange?.ToObject<int[]>() is { } starts) laidOut = sim.PlayArrange(starts);
                    }
                    catch (JsonException) { }
                    // A shop, an offer or a target choice is listed again for the new layout: freed room lets an offer in
                    // that had none, an item moved to or from the stash is or is not a target. Others are asked as they were.
                    if (laidOut && person.Pending!.Refreshable)
                    {
                        person.Answer(RunSimulator.Reask);
                        break;
                    }
                    continue;
                }
                var count = person.Pending!.Options.Count;
                person.Answer(int.TryParse(line.Trim(), out var i) && i >= 0 && i < count ? i : 0);
                break;
            }
        }
        return null;
    }

    /// <summary>One run on its own thread, which waits in Person.Choose for each answer. Stop unblocks it (Choose throws
    /// Cancelled, the run unwinds) and joins it, so a reset leaves no thread behind and the next run has the static
    /// transform picker to itself.</summary>
    private sealed class Game
    {
        public readonly RunSimulator Sim;
        public readonly Person Person;
        public JObject? Result;
        private readonly Thread _thread;

        public Game(RunSimulator sim, int seed)
        {
            Sim = sim;
            Person = new Person(sim);
            sim.Policy = Person;
            sim.PlacementProvider = Person;
            sim.PlayPvpStop = true;
            _thread = new Thread(() =>
            {
                try { Result = sim.Run(seed); }
                catch (Cancelled) { }
                catch (Exception e) { Result = new JObject { ["error"] = e.ToString() }; }
                Person.Finish();
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Stop()
        {
            Person.Cancel();
            _thread.Join();
        }
    }

    private sealed class Cancelled : Exception
    {
    }

    private static JObject Message(RunSimulator sim, Decision decision, bool noOdds) => new()
    {
        ["state"] = State(sim),
        ["decision"] = new JObject
        {
            ["kind"] = decision.Kind,
            ["source"] = decision.Source?.ToString(),
            ["opponent"] = decision.Kind == "pvp" ? Opponent(sim, noOdds) : null,
            ["options"] = new JArray(decision.Options.Select(o => new JObject
            {
                ["odds"] = !noOdds && o.Kind == "monster" && o.Encounter is { } monster ? Odds(sim, monster) : null,
                ["kind"] = o.Kind,
                ["card"] = o.Card?.ToString(),
                ["tier"] = o.Tier,
                ["price"] = o.Price,
                ["encounter"] = o.Encounter?.ToString(),
                ["values"] = o.Encounter is { } shown ? sim.PlayValues(shown) : null,
                ["enchantment"] = o.Enchantment,
            })),
        },
        ["pieces"] = Pieces(sim),
        ["today"] = sim.PlayToday.DeepClone(),
        ["days"] = sim.PlayDays.Count,
        ["last_day"] = sim.PlayDays.Count > 0 ? sim.PlayDays[sim.PlayDays.Count - 1].DeepClone() : null,
    };

    /// <summary>The board as it stands against one monster, fought OddsFights times on seeds of
    /// its own (the run's random numbers and fight seeds are untouched): wins and the share of the
    /// monster's health taken, which pays experience and gold on a loss.</summary>
    private const int OddsFights = 24;

    private static JObject? Odds(RunSimulator sim, Guid monster)
    {
        var (win, damage) = sim.PlayOdds(monster, OddsFights);
        return double.IsNaN(win) ? null : new JObject { ["win"] = Math.Round(win, 3), ["damage"] = Math.Round(damage, 3), ["fights"] = OddsFights };
    }

    /// <summary>The coming PvP opponent: a player's board from the ghost pool (hero, the day it was
    /// recorded on, health, items on their sockets, skills) and the odds against it.</summary>
    private static JObject? Opponent(RunSimulator sim, bool noOdds)
    {
        if (sim.PlayPvpGhost is not { } ghost) return null;
        var (win, damage) = noOdds ? (double.NaN, double.NaN) : sim.PlayPvpOdds(OddsFights);
        JObject Card(GhostPool.Card c) => new()
        {
            ["id"] = c.Id.ToString(), ["tier"] = c.Tier, ["socket"] = c.Position, ["cells"] = sim.PlayCells(c),
            ["enchantment"] = string.IsNullOrEmpty(c.Enchantment) ? null : c.Enchantment,
        };
        return new JObject
        {
            ["hero"] = ghost.Hero, ["day"] = ghost.Day, ["health"] = ghost.HealthMax,
            ["level"] = ghost.Attributes.GetValueOrDefault("Level"),
            ["items"] = new JArray(ghost.Items.OrderBy(c => c.Position).Select(Card)),
            ["skills"] = new JArray(ghost.Skills.OrderBy(c => c.Position).Select(Card)),
            ["odds"] = double.IsNaN(win) ? null : new JObject { ["win"] = Math.Round(win, 3), ["damage"] = Math.Round(damage, 3), ["fights"] = OddsFights },
        };
    }

    /// <summary>The items an arrange addresses, in its order, with where each is now.</summary>
    private static JObject Pieces(RunSimulator sim)
    {
        var problem = sim.PlacementProblem();
        var starts = sim.PlayStarts();
        return new JObject
        {
            ["low"] = problem.Low,
            ["high"] = problem.High,
            ["stash_cells"] = RunSimulator.StashCells,
            ["effect_sockets"] = new JArray(problem.EffectSockets),
            ["list"] = new JArray(problem.Pieces.Select((piece, i) => new JObject
            {
                ["id"] = piece.Card.ToString(),
                ["name"] = piece.Name,
                ["tier"] = piece.Tier,
                ["enchantment"] = string.IsNullOrEmpty(piece.Enchantment) ? null : piece.Enchantment,
                ["cells"] = piece.Cells,
                ["socket"] = starts[i],
            })),
        };
    }

    private static JObject State(RunSimulator sim)
    {
        var o = sim.Observe();
        var sockets = sim.Placement().ToDictionary(p => p.Held, p => p.Socket);
        JObject Card(Held h) => new()
        {
            ["id"] = h.Card.Id.ToString(),
            ["name"] = h.Card.Name,
            ["tier"] = h.Tier,
            ["enchantment"] = h.Enchantment,
            ["cells"] = h.Cells,
            ["socket"] = sockets.TryGetValue(h, out var socket) ? socket : null,
            ["gains"] = new JObject(h.Gains.Where(d => d.Value != 0).Select(d => new JProperty(d.Key.ToString(), d.Value))),
        };
        return new JObject
        {
            ["day"] = o.Day, ["hour"] = o.Hour, ["gold"] = o.Gold, ["level"] = o.Level, ["xp"] = o.Xp,
            ["income"] = o.Income, ["health"] = o.HealthMax, ["regen"] = sim.PlayRegen, ["prestige"] = o.Prestige,
            ["wins"] = o.Wins, ["losses"] = o.Losses, ["hero"] = o.Hero, ["over"] = o.Over,
            ["board"] = new JArray(o.Board.Select(Card)),
            ["stash"] = new JArray(o.Stash.Select(Card)),
            ["skills"] = new JArray(o.Skills.Select(Card)),
            ["sockets"] = new JArray(o.Sockets.Select(p => new JObject
                { ["socket"] = p.Socket, ["id"] = p.Card.Id.ToString(), ["name"] = p.Card.Name, ["tier"] = p.Tier })),
            // The shelf's offers the gold does not reach: not options, but on the shelf as live
            // (selling can bring one within reach). The policy sees them as Window. Then an
            // event's paid steps and priced cards out of reach (PlayShut), greyed as live.
            ["unaffordable"] = new JArray((o.Window ?? Array.Empty<Offer>()).Select(w => new JObject
            {
                ["kind"] = "buy", ["card"] = w.Card.Id.ToString(), ["name"] = w.Card.Name, ["tier"] = w.Tier, ["price"] = w.Price,
                ["enchantment"] = w.Enchantment, ["cells"] = w.Cells,
            }).Concat((sim.PlayShut ?? new()).Select(s => new JObject
            {
                ["kind"] = s.Kind, ["card"] = s.Card?.ToString(), ["encounter"] = s.Encounter?.ToString(), ["tier"] = s.Tier,
                ["price"] = s.Price, ["enchantment"] = s.Enchantment,
                ["values"] = s.Encounter is { } step ? sim.PlayValues(step) : null,
            }))),
        };
    }

    /// <summary>The policy: the run's thread waits in Choose until the person answers.</summary>
    private sealed class Person : IRunPolicy, IPlacementProvider
    {
        private readonly RunSimulator _sim;
        private readonly SemaphoreSlim _toRun = new(0), _toPerson = new(0);
        private int _answer;
        private bool _done;
        private volatile bool _cancelled;
        public Decision? Pending;

        public Person(RunSimulator sim) => _sim = sim;

        public int Choose(RunSimulator run, Decision decision)
        {
            if (_cancelled) throw new Cancelled();
            Pending = decision;
            _toPerson.Release();
            _toRun.Wait();
            if (_cancelled) throw new Cancelled();
            return _answer;
        }

        /// <summary>Before a fight: the person's layout as it stands (no question asked).</summary>
        public int[]? Place(PlacementProblem problem)
        {
            _sim.PlayReconcile();
            return _sim.PlayStarts();
        }

        /// <summary>Waits for the next decision; false once the run is over.</summary>
        public bool Next()
        {
            _toPerson.Wait();
            return !_done;
        }

        public void Answer(int index)
        {
            _answer = index;
            _sim.InstallTransforms();
            _toRun.Release();
        }

        public void Finish()
        {
            _done = true;
            _toPerson.Release();
        }

        /// <summary>Reset: the run's thread, waiting in Choose (or already done), throws out of the run.</summary>
        public void Cancel()
        {
            _cancelled = true;
            _toRun.Release();
        }
    }
}

public sealed partial class RunSimulator
{
    /// <summary>For PlayServer: the current day's notes and the finished days.</summary>
    internal JObject PlayToday => _today;
    internal JArray PlayDays => _days;

    /// <summary>For PlayServer: stop before each PvP fight (a "pvp" decision with one option) so the
    /// person sees the opponent and the odds and can lay out the board. Off for every other policy:
    /// the RL environment and the bots never get this decision.</summary>
    internal bool PlayPvpStop;
    internal GhostPool.Board? PlayPvpGhost;

    /// <summary>The board as laid out now against the coming PvP opponent, on fight seeds apart from
    /// the run's (as PlayOdds).</summary>
    internal (double Win, double Damage) PlayPvpOdds(int fights)
    {
        if (PlayPvpGhost is not { } ghost) return (double.NaN, double.NaN);
        var (wins, damage) = (0, 0.0);
        for (var k = 0; k < fights; k++)
        {
            var fight = Fight(GhostPool.Build(_repo, ghost, BazaarGameShared.Domain.Core.Types.ECombatantId.Opponent, "ghost"), 900_000 + k);
            if (fight.Won) wins++;
            damage += fight.Won ? 1 : fight.Damage;
        }
        return (wins / (double)fights, damage / fights);
    }

    internal int PlayCells(GhostPool.Card card) => _data.Cards.TryGetValue(card.Id, out var meta)
        ? GhostPool.Grown(new Held { Card = meta, Tier = card.Tier }, card).Cells : 1;

    /// <summary>For PlayServer: the options of the decision being asked that the gold does not
    /// reach (an event's paid steps, an event's priced cards). Live shows them greyed; they are
    /// never options, and the policy's observation does not carry them.</summary>
    internal List<DecisionOption>? PlayShut;
    internal int PlayRegen => _regen;

    /// <summary>For PlayServer: the numbers an encounter's description leaves to the client, as
    /// they stand now. {ability.N} is the amount (Forged Fortune: the gold for the Weapons and
    /// Tools held), {ability.N.mod} the rate per card or per point, {ability.N.targets} how many
    /// cards it touches, {aura.N} the same for auras; a range reads "min-max". A deal's amount is
    /// how many cards it spawns (Candy Stash: 3); a card change also names the attribute and the
    /// tags it is for ({ability.N.attribute}, {ability.N.tags}: DamageAmount, Weapon).</summary>
    internal JObject? PlayValues(Guid encounter)
    {
        if (!_data.EncounterRows.TryGetValue(encounter, out var row)) return null;
        var values = new JObject();
        foreach (var (prefix, key) in new[] { ("ability", "Abilities"), ("aura", "Auras") })
            foreach (var p in (row[key] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
            {
                var action = p.Value["Action"] as JObject;
                var name = $"{prefix}.{p.Name}";
                if (action?["Value"] is JObject value)
                {
                    values[name] = (string?)value["$type"] == "TRangeValue"
                        ? $"{(double?)value["MinValue"]}-{(double?)value["MaxValue"]}"
                        : Amount(value, null).ToString();
                    if (J.At(value, "Modifier", "Value", "Value") is JValue rate) values[name + ".mod"] = rate.ToString();
                }
                else if (J.At(action, "SpawnContext", "Limit") is JObject limit)
                    values[name] = CardRules.Value(limit, null).ToString();
                else if ((string?)action?["$type"] == "TActionPlayerRegenApply")
                    values[name] = ((int?)J.At(row, "Attributes", "RegenApplyAmount") ?? 0).ToString();
                if (action?["TargetCount"] is JObject count) values[name + ".targets"] = CardRules.Value(count, null).ToString();
                if ((string?)action?["$type"] is "TActionCardModifyAttribute" or "TAuraActionCardModifyAttribute")
                {
                    values[name + ".attribute"] = (string?)action!["AttributeType"];
                    values[name + ".tags"] = string.Join(",", ((J.At(action, "Target", "Conditions", "Tags") as JArray) ?? new JArray())
                        .Select(t => (string?)t));
                }
            }
        return values;
    }

    /// <summary>For PlayServer: the board as Arrange() lays it out now against a monster, over
    /// fights seeded apart from the run (900000 + k), so the run plays on exactly as before.</summary>
    internal (double Win, double Damage) PlayOdds(Guid encounter, int fights)
    {
        var monster = _data.CombatsById.GetValueOrDefault(encounter);  // GuidOnly expedition monsters too
        if (monster is null) return (double.NaN, double.NaN);
        var (wins, damage) = (0, 0.0);
        for (var k = 0; k < fights; k++)
        {
            var fight = Fight(Monster(monster), 900_000 + k);
            if (fight.Won) wins++;
            damage += fight.Won ? 1 : fight.Damage;
        }
        return (wins / (double)fights, damage / fights);
    }

    /// <summary>The items PlacementProblem() lists (board, then stash), in its order.</summary>
    private List<Held> PlayHeld() => _board.Concat(_stash).Where(h => _repo.Items.ContainsKey(h.Card.Id)).ToList();

    /// <summary>Each item's first socket as Arrange() lays the board out now, -1 in the stash.</summary>
    internal int[] PlayStarts()
    {
        var at = Arrange().ToDictionary(p => p.Held, p => p.Socket);
        return PlayHeld().Select(h => at.TryGetValue(h, out var socket) ? socket : -1).ToArray();
    }

    /// <summary>The person's layout: fielded items on their sockets, the rest in the stash. Refused
    /// (nothing changes) if it overlaps, leaves the unlocked sockets or overfills the stash.</summary>
    internal bool PlayArrange(int[] starts)
    {
        var held = PlayHeld();
        var (low, high) = SocketBoard.UnlockedRange(_level);
        if (starts.Length != held.Count) return false;
        var taken = new bool[10];
        for (var i = 0; i < held.Count; i++)
            for (var s = starts[i]; starts[i] >= 0 && s < starts[i] + held[i].Cells; s++)
            {
                if (s < low || s > high || taken[s]) return false;
                taken[s] = true;
            }
        var others = _board.Concat(_stash).Where(h => !_repo.Items.ContainsKey(h.Card.Id)).ToList();
        var stash = others.Concat(held.Where((_, i) => starts[i] < 0)).ToList();
        if (stash.Sum(h => h.Cells) > StashCells) return false;
        var placed = held.Select((h, i) => (Held: h, Socket: starts[i])).Where(p => p.Socket >= 0).OrderBy(p => p.Socket).ToList();
        _board.Clear();
        _board.AddRange(placed.Select(p => p.Held));
        _stash.Clear();
        _stash.AddRange(stash);
        _placed = placed;
        return true;
    }

    /// <summary>Back to the rule's layout (Rebalance picks what fights).</summary>
    internal void PlayRule()
    {
        _placed = null;
        Rebalance();
    }

    /// <summary>Keeps the person's layout when the board changed under it: items still there keep
    /// their sockets, a new board item takes the first free socket that fits, else the stash.</summary>
    internal void PlayReconcile()
    {
        if (_placed is null || PlacedLayout() is not null) return;
        var (low, high) = SocketBoard.UnlockedRange(_level);
        var taken = new bool[10];
        var keep = new List<(Held Held, int Socket)>();
        foreach (var (h, socket) in _placed)
        {
            if (!_board.Contains(h) || socket < low || socket + h.Cells - 1 > high) continue;
            if (Enumerable.Range(socket, h.Cells).Any(s => taken[s])) continue;
            foreach (var s in Enumerable.Range(socket, h.Cells)) taken[s] = true;
            keep.Add((h, socket));
        }
        var toStash = new List<Held>();
        foreach (var h in _board.Where(h => keep.All(k => !ReferenceEquals(k.Held, h))).ToList())
        {
            if (!_repo.Items.ContainsKey(h.Card.Id)) { toStash.Add(h); continue; }
            var free = Enumerable.Range(low, Math.Max(0, high - low + 2 - h.Cells))
                .Where(s => Enumerable.Range(s, h.Cells).All(c => !taken[c])).Cast<int?>().FirstOrDefault();
            if (free is { } s0)
            {
                foreach (var c in Enumerable.Range(s0, h.Cells)) taken[c] = true;
                keep.Add((h, s0));
            }
            else toStash.Add(h);
        }
        if (_stash.Sum(h => h.Cells) + toStash.Sum(h => h.Cells) > StashCells)
        {
            _placed = null;  // no room for the person's layout: the rule lays it out
            return;
        }
        keep = keep.OrderBy(p => p.Socket).ToList();
        _board.Clear();
        _board.AddRange(keep.Select(p => p.Held));
        _stash.AddRange(toStash);
        _placed = keep;
    }
}
