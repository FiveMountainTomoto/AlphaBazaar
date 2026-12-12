using BazaarGameShared.Domain.Core.Types;
using System.Collections.Concurrent;
using BazaarSandbox.Runtime;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// The run simulator as a reinforcement-learning environment (tools/rl/bazaar_env.py drives it).
///
///   env-server --envs 8 [--hero Vanessa] [--seed 1] --ghosts ghost_pool.jsonl
///              [--split train|eval|all] [--eval-from yyyy-MM-dd] [--opponent-copies PATH] [--placement [order]]
///
/// One process hosts several runs. Each run plays on its own thread with an IRunPolicy that
/// stops at every decision (encounter, shop, event branch, free card, level-up reward, monster,
/// loot) and hands control back; placement and selling for room stay automatic. Runs take turns
/// (threads would only fight over the garbage collector, see tools/run_sim/README.md), so scale
/// by starting one process per core.
///
/// Protocol, stdout binary after one JSON header line (everything printed before that line is
/// noise from start-up; Console output afterwards goes to stderr):
///   header: {"G","E","F","O","vocab","envs","record_bytes", ...}
///   then repeatedly: the server writes one record per env (layout in Record below), and reads
///   one little-endian int32 action per env (the chosen option's index).
/// A finished run is reported with done=1 and its totals, and the record already shows the next
/// run's first decision (automatic reset). Reward: +1 for every PvP win.
/// Opt-in --crn: common random numbers (RunSimulator.Crn, the same as play --crn): header crn=true.
/// Opt-in --replay (TRAIN, no own starts): header R=1; records append int32
/// run_seed, int32 pvp_count, float32 last_reward, uint8 last_done. Input is
/// prefixed by int32 opcode: 0 then the ordinary action vector, or 1 then
/// slot, seed, prefix_length, prefix actions. Reset answers with one zero-reward,
/// nonterminal record; its trailer describes the final prefix transition.
/// Opponents: --split eval keeps only ghost boards recorded on or after --eval-from, train the earlier
/// ones; without --eval-from (the default) nothing is held out and either split is the whole pool.
/// The prior that the automatic selling uses always comes from the train boards.
/// GameData: the rules run on --db (default the live patch of 2026-10-23, Program.RulesData); card,
/// encounter and monster ids are numbered from --vocab-db (default 19.2, Program.VocabData), so the
/// header's vocab and every policy trained before stay valid. Ids 19.2 lacks are 0, as any unknown id.
/// </summary>
public static class EnvServer
{
    public const int G = 32, E = 40, F = 16, O = 32;

    /// <summary>The GameData the vocabulary is numbered from: --vocab-db (Program.Main sets it), else 19.2's.</summary>
    internal static string? VocabDb;

    internal static string VocabPath => VocabDb ?? Program.CacheDb(Program.VocabData)
        ?? throw new FileNotFoundException($"no .cache/{Program.VocabData}/GameData.db above {AppContext.BaseDirectory} (or pass --vocab-db)");

    internal static readonly string[] Heroes = { "Dooley", "Hero8", "Jules", "Karnok", "Mak", "Pygmalien", "Stelle", "Vanessa" };
    internal static readonly string[] DecisionKinds = { "encounter", "shop", "event_step", "event_offer", "levelup", "monster", "loot", "place", "target" };
    internal static readonly string[] OptionKinds = { "", "merchant", "event", "pedestal", "buy", "reroll", "pass", "step", "take", "levelup", "monster", "sell", "place", "skip", "target" };
    private static readonly string[] FeatureAttributes =
    {
        "CooldownMax", "DamageAmount", "ShieldApplyAmount", "HealAmount", "BurnApplyAmount", "PoisonApplyAmount",
        "RegenApplyAmount", "Multicast", "AmmoMax", "HasteAmount", "ChargeAmount", "CritChance",
    };
    private static readonly double[] FeatureScale = { 10000, 100, 100, 100, 20, 20, 20, 3, 6, 3000, 3000, 100 };

    public static int Execute(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var envs = int.TryParse(Arg("--envs"), out var n) ? n : 8;
        var baseSeed = int.TryParse(Arg("--seed"), out var s) ? s : 1;
        var hero = Arg("--hero") ?? "Vanessa";
        var split = Arg("--split") ?? "train";
        var replay = args.Contains("--replay");
        // --crn: common random numbers (RunSimulator.Crn), the same logic as play --crn; header crn=true.
        var crn = args.Contains("--crn");
        var evalFrom = Arg("--eval-from");
        // G1: the policy lays out the board before each fight ("place" decisions, RunSim/PolicyPlacement.cs).
        var placement = args.Contains("--placement");
        var orderOnly = Arg("--placement") == "order";
        var shaping = double.TryParse(Arg("--shaping"), System.Globalization.CultureInfo.InvariantCulture, out var beta) ? beta : 0;
        // B1 --phi-feature: the board-strength potential (Strength() before the last PvP, the one
        // the shaping uses) goes into global[28]. Its sparring partners come from
        // --sparring-copies (train boards, weighted as the training opponents), in every split.
        var phi = args.Contains("--phi-feature");
        // B5 --pools: per option, a summary of the cards the encounter (or, for a shop's reroll, the
        // merchant) could deal (EncounterPools), appended to the record as opt_pool[O*PL].
        var pools = args.Contains("--pools");
        // F3 --targets: the policy picks which board item a pedestal's or an event's upgrade or
        // enchantment goes to ("target" decisions, RunSimulator.PolicyTargets).
        var targets = args.Contains("--targets");
        // D3 v2 --midgame-own P (exp-143, train only): a run starts with probability P from the state of one
        // of this process's own earlier runs at the start of a day (3 or later), wins, losses and Fates
        // included, instead of day 1 (OwnStarts). Players' boards (exp-131) were stronger than the policy's
        // own and taught it to buy less; its own states keep the distribution and add late-game practice.
        var midgameOwn = double.TryParse(Arg("--midgame-own"), System.Globalization.CultureInfo.InvariantCulture, out var mo) ? mo : 0;
        // exp-171 --sparring-reward (I-141, train only): a PvP's reward is the mean of its result and the wins of the
        // sparring fights Strength() ran on the same board just before it ((won + sparring wins) / (1 + 3)). Same
        // expectation when the sparring boards are drawn like the PvP opponents (both the trial's copies), about a
        // quarter of the variance of one coin flip per day; the run itself (wins, prestige, its end) is untouched.
        var sparringReward = args.Contains("--sparring-reward");
        // exp-172 --luck (I-142, with --sparring-reward): a PvP step's reward also loses (won - q) * Gap, Gap what the
        // result is worth in later wins from the state before the fight (PvpLuck: prestige, victories, Fates), q the
        // sparring-averaged win chance of the reward: the rest of the fight's luck, zero mean.
        var luck = args.Contains("--luck");
        if (luck && !sparringReward) throw new ArgumentException("--luck needs --sparring-reward");
        // Midgame plan (2026-12-10), all off by default:
        // --sparring-partners N: Strength()'s sparring fights per day (RunSimulator.SparringPartners, default 3; live uses 32).
        if (int.TryParse(Arg("--sparring-partners"), out var partners) && partners > 0) RunSimulator.SparringPartners = partners;
        // --withhold A,B (card names or GUIDs) with --withhold-whole P / --withhold-late Q --withhold-late-days LO-HI
        // [--withhold-k K or K1-K2]: per run (own seed stream), with chance P the cards are dealt by no source the whole run,
        // with chance Q until a day drawn in LO..HI; K > 0 withholds K of them drawn at random instead of all (K1-K2: K drawn
        // uniformly in that range for each withheld run).
        var withholdNames = (Arg("--withhold") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double ArgD(string key, double fallback) => double.TryParse(Arg(key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        var withholdWhole = ArgD("--withhold-whole", withholdNames.Length > 0 ? 1 : 0);
        var withholdLate = ArgD("--withhold-late", 0);
        var lateDays = (Arg("--withhold-late-days") ?? "5-8").Split('-').Select(int.Parse).ToArray();
        var withholdKs = (Arg("--withhold-k") ?? "0").Split('-').Select(int.Parse).ToArray();
        // --midgame-bad-share S (with --midgame-own): that share of own starts comes from "bad" day-start states
        // (losses >= max(2, (day + 1) / 3)) of days --midgame-bad-days LO-HI (default 3-8), kept per day like the
        // others and picked by a uniform day, and only from runs that started on day 1 and withhold nothing (the
        // policy's own natural bad states, not states of earlier bad starts or of withheld runs). With withholding on,
        // a withheld run never starts from an own state (the two curricula do not overlap). 0 (and no --withhold)
        // keeps OwnStarts exactly as before, draw for draw.
        var badShare = ArgD("--midgame-bad-share", 0);
        var badDays = (Arg("--midgame-bad-days") ?? "3-8").Split('-').Select(int.Parse).ToArray();
        // --midgame-keep-stash: an own start keeps its stash (exp-143's starts dropped it: stockpiled pieces were lost).
        var keepStash = args.Contains("--midgame-keep-stash");
        // --midgame-human PATH [--midgame-human-share P] (with --midgame-own, train only): a run that withholds nothing
        // starts with probability P (default 0.13) from a human player's day-start state (tools: train_midgame/
        // human_starts.py; board, stash, skills, sockets, level, record and Max Health as recorded), drawn by its
        // "weight", on its own seed stream. Gold, income, prestige and experience are not in those records: they
        // are taken from an own state of the same day with the nearest loss count (none held yet: no human start).
        // The run then plays on as any other; its states do not enter the own pools.
        // --midgame-pivot-share Q [--midgame-pivot-days LO-HI] (with --midgame-own): that share of own starts comes from
        // day-start states of days LO..HI (default 8-11) of natural runs, whatever their record (winning runs included),
        // drawn uniformly over those days (OwnStarts). The bad-state share is kept as it was.
        var pivotShare = ArgD("--midgame-pivot-share", 0);
        var pivotDays = (Arg("--midgame-pivot-days") ?? "8-11").Split('-').Select(int.Parse).ToArray();
        // --midgame-pivot-behind: restrict pivot pool to behind states (OwnStarts.Bad: losses >= max(2, (day+1)/3)),
        // instead of drawing winning/ahead Day 8-11 states where Shrimp already gets 85-95% 10-win.
        var pivotBehind = args.Contains("--midgame-pivot-behind");
        // --midgame-stash-pool PATH --midgame-stash-share P [--midgame-stash-count LO-HI]: data-driven late-game stash
        // seeding on behind/pivot/collapse starts (100% hero/patch-general TSV from high-WR Day>=12 pool boards).
        var stashPoolPath = Arg("--midgame-stash-pool");
        var stashShare = ArgD("--midgame-stash-share", 0);
        var stashCounts = (Arg("--midgame-stash-count") ?? "1-2").Split('-').Select(int.Parse).ToArray();
        if (stashCounts.Length < 1 || stashCounts[0] < 1 || stashCounts[^1] < stashCounts[0])
            throw new ArgumentException($"--midgame-stash-count invalid: {Arg("--midgame-stash-count")}");
        // --midgame-collapse-share C (with --midgame-pivot-share and --withhold): that share of pivot starts is a
        // collapse start: the pivot state plays on with k (--withhold-k) main-line items withheld from its start day to
        // the end, drawn first among the main-line items the state does not hold or holds below the card's top tier
        // (own seed stream). Its build stops growing on those items (copies, merges, offers); event upgrades of copies
        // already held are not blocked. No flag in the observation.
        var collapseShare = ArgD("--midgame-collapse-share", 0);
        // --start-types (train): header ST=1 and one byte per record after the sell-target bytes, the run's start
        // type (StartTypes), for the learner's per-type value bias.
        var startTypes = args.Contains("--start-types");
        var humanPath = Arg("--midgame-human");
        var humanKeepAttrs = args.Contains("--midgame-human-keep-attrs");
        // Rescaled 10-win objective (V2-Core, train only): per-PvP win reward weight and terminal 10-win bonus.
        // Defaults (1.0, 0.0) are 100% bit-identical to legacy reward; e.g. (0.6, 4.0) keeps max return at 10.0.
        var winWeight = ArgD("--win-weight", 1.0);
        var tenWinBonus = ArgD("--ten-win-bonus", 0.0);
        if (!double.IsFinite(winWeight) || winWeight <= 0)
            throw new ArgumentException($"--win-weight must be finite and > 0, got {winWeight}");
        if (!double.IsFinite(tenWinBonus) || tenWinBonus < 0)
            throw new ArgumentException($"--ten-win-bonus must be finite and >= 0, got {tenWinBonus}");
        if ((winWeight != 1.0 || tenWinBonus != 0.0) && split != "train")
            throw new ArgumentException("--win-weight and --ten-win-bonus are for --split train only");
        // --fixed-starts PATH (eval slices for the start types, paired): JSONL boards (GhostPool format, as --dump-starts
        // writes them) with "record": [wins, losses], optional "fates_used", "withhold": [GUID...] (withheld from the start
        // day to the end) and "type" (a StartTypes name). The run of seed s starts from line s mod N, its stash restored;
        // no other start applies to it.
        var fixedPath = Arg("--fixed-starts");
        // --dump-starts PATH: every natural run's day-start states from day 3 on, one JSONL line each (GhostPool.ToJson
        // plus record, fates_used, seed): the source of the fixed own, bad, pivot and collapse slices.
        var dumpPath = Arg("--dump-starts")?.Replace("{seed}", baseSeed.ToString());
        var humanShare = ArgD("--midgame-human-share", 0.13);
        // --selfcheck-log PATH: the withhold and sell-target self-check counters, rewritten every 20 finished runs
        // (and at the end), so a run that is killed rather than closed still leaves them. "{seed}" -> the base seed.
        var selfcheckPath = Arg("--selfcheck-log")?.Replace("{seed}", baseSeed.ToString());
        // --sell-targets: RunSimulator.PolicySellTargets. --pvp-log PATH: one json line per PvP (seed, day, ghost key, won).
        var sellTargets = args.Contains("--sell-targets");
        var sellCfMode = Arg("--sell-cf"); // "obs", "strength", or "both"
        var sellCf = sellCfMode is "obs" or "strength" or "both";
        if (Arg("--sell-cf") is { } badCf && !sellCf)
            throw new ArgumentException($"--sell-cf expects obs|strength|both, got {badCf}");
        var sellCfSamples = int.TryParse(Arg("--sell-cf-samples"), out var scs) && scs > 0 ? scs : 4;
        var optEnt = args.Contains("--opt-ent") || sellCf;
        if (sellCf && !sellTargets)
            throw new ArgumentException("--sell-cf requires --sell-targets");
        var pvpLogPath = Arg("--pvp-log");

        var protocol = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);  // nothing but records on stdout from here

        var (data, opponents, prior, config, vocab) = World(dbPath, Arg("--ghosts"), hero, split, evalFrom, Arg("--encounter-tiers"));
        var withheldIds = withholdNames.Select(n => Guid.TryParse(n, out var g) ? g
                : data.Cards.Values.FirstOrDefault(c => c.Name == n)?.Id ?? throw new ArgumentException($"--withhold: no card {n}")).ToList();
        RunSimulator.MainLine = withheldIds.ToHashSet();
        // Mantis Shrimp (the per-situation counters' "shrimp held at the day-8 start"); Guid.Empty if not in the DB.
        RunSimulator.Shrimp = data.Cards.Values.FirstOrDefault(c => c.Name == "Mantis Shrimp")?.Id ?? Guid.Empty;
        if (collapseShare > 0 && (withheldIds.Count == 0 || pivotShare <= 0))
            throw new ArgumentException("--midgame-collapse-share needs --withhold and --midgame-pivot-share");
        using var pvpLog = pvpLogPath is null ? null : new StreamWriter(pvpLogPath, append: true) { AutoFlush = true };
        var pvpLogLock = new object();
        // --opponent-copies PATH (train only): line i of the ghost file is drawn as often as row i
        // says ("line<TAB>copies", 0 drops it), e.g. the train pool tilted towards strong boards
        // (tools/rl/weight_ghosts.py). PvP and sparring use it; the prior stays as it was.
        if (Arg("--opponent-copies") is { } copiesPath && split == "train")
            opponents = Weighted(Arg("--ghosts")!, copiesPath, evalFrom);

        GhostPool? sparring = null;
        if (phi)
        {
            if (Arg("--sparring-copies") is not { } sparringPath)
                throw new ArgumentException("--phi-feature needs --sparring-copies (train boards): never spar against held-out boards");
            sparring = Weighted(Arg("--ghosts")!, sparringPath, evalFrom);
        }

        // Placement by another hand (RunSim/PlacementProvider.cs): --placement-provider calculator, model
        // or model-pick (--placement-model: the shell command that starts tools/placement_model/serve.py, or
        // unix:PATH for one shared model server, placement_s20/serve_socket.py; model-pick picks among its
        // candidates on --pick-objective output|versus, --pick-vs N same-day train boards),
        // and the fight-by-fight comparison --placement-audit PREFIX (--audit-vs, --audit-seeds), always
        // measured against train boards, one file per env-server (PREFIX.<seed>.jsonl). Off by default.
        var providerName = Arg("--placement-provider");
        using var model = providerName is "model" or "model-pick" || Arg("--placement-audit") is not null
            ? ModelPlacement.FromArgs(Arg("--placement-model")!, providerName == "model-pick", Arg, repo,
                                      Arg("--pick-objective") == "versus" ? GhostPool.Load(Arg("--ghosts")!).Where(b => GhostPool.Trains(b, evalFrom)) : null)
            : null;
        IPlacementProvider? provider = providerName switch
        {
            "calculator" => new CalculatorPlacement(),
            "model" or "model-pick" => model,
            _ => null,
        };
        using var auditFile = Arg("--placement-audit") is { } auditPath ? new StreamWriter($"{auditPath}.{baseSeed}.jsonl") { AutoFlush = true } : null;
        var audit = auditFile is null ? null
            : new PlacementAudit(repo, GhostPool.Load(Arg("--ghosts")!).Where(b => GhostPool.Trains(b, evalFrom)), model!,
                                 int.TryParse(Arg("--audit-vs"), out var vs) ? vs : 16, int.TryParse(Arg("--audit-seeds"), out var k) ? k : 1, auditFile);

        if (sparringReward && (split != "train" || !phi))
            throw new ArgumentException("--sparring-reward is for training runs with --phi-feature's train-board sparring");
        if (midgameOwn > 0 && split != "train")
            throw new ArgumentException("--midgame-own is for training runs: train split only");
        if (replay && (midgameOwn > 0 || split != "train"))
            throw new ArgumentException("--replay requires train split and no --midgame-own");
        using var realPhi = Arg("--real-phi-socket") is { } socketPath
            ? new RealPhiClient(socketPath, hero, data, vocab) : null;
        var own = midgameOwn > 0 ? new OwnStarts(baseSeed, badShare > 0 ? badDays : null, pivotShare > 0 ? pivotDays : null, pivotBehind) : null;
        if (humanPath is not null && own is null && !humanKeepAttrs) throw new ArgumentException("--midgame-human needs --midgame-own (its economy comes from own states) or --midgame-human-keep-attrs");
        var human = humanPath is not null && humanShare > 0 ? HumanStarts.Load(humanPath, hero) : null;
        var stashPool = stashPoolPath is not null && stashShare > 0 ? StashPool.Load(stashPoolPath, hero, repo, data) : null;
        var fixedStarts = fixedPath is null ? null : File.ReadLines(fixedPath).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l =>
        {
            var row = JObject.Parse(l);
            var record = (JArray)row["record"]!;
            var type = Array.IndexOf(StartTypes, (string?)row["type"] ?? "own");
            var withhold = (row["withhold"] as JArray)?.Select(g => Guid.Parse((string)g!)).ToHashSet();
            return (Board: GhostPool.Parse(row), Record: ((int)record[0], (int)record[1], (bool?)row["fates_used"] ?? false),
                    Withhold: withhold is { Count: > 0 } ? withhold : null, Type: type < 0 ? 5 : type);
        }).Where(r => r.Board.Hero == hero).ToList();
        if (fixedStarts is { Count: 0 }) throw new InvalidDataException($"--fixed-starts {fixedPath}: no {hero} states");
        using var dump = dumpPath is null ? null : new StreamWriter(dumpPath, append: true) { AutoFlush = true };
        var dumpLock = new object();
        var slots = Enumerable.Range(0, envs)
            .Select(i => new Slot(seed =>
            {
                var run = new RunSimulator(data, repo, opponents, prior, config, seed)
                          { TrackPotential = shaping > 0 || phi, SparringPool = sparring,
                            PolicyPlacement = placement, PlacementOrderOnly = orderOnly, PolicyTargets = targets,
                            PlacementProvider = provider, FightProbe = audit?.Probe(seed), Crn = crn,
                            PolicySellTargets = sellTargets, RestoreStash = keepStash };
                if (fixedStarts is not null)
                {
                    var f = fixedStarts[(int)(((long)seed % fixedStarts.Count + fixedStarts.Count) % fixedStarts.Count)];
                    (run.StartFrom, run.StartRecord, run.RestoreStash, run.StartType) = (f.Board, f.Record, true, f.Type);
                    if (f.Withhold is not null) run.Withheld = f.Withhold;
                    return run;
                }
                if (withheldIds.Count > 0)
                {
                    var w = new Random(Seeds.Of(seed, Seeds.Stream.Withhold));
                    var u = w.NextDouble();
                    if (u < withholdWhole + withholdLate)
                    {
                        var withholdK = w.Next(withholdKs[0], withholdKs[^1] + 1);
                        run.Withheld = (withholdK > 0 && withholdK < withheldIds.Count
                            ? withheldIds.OrderBy(_ => w.Next()).Take(withholdK) : withheldIds).ToHashSet();
                        if (u >= withholdWhole) run.WithheldUntilDay = w.Next(lateDays[0], lateDays[^1] + 1);
                    }
                }
                var fromHuman = false;
                if (human is not null && run.Withheld is null)
                {
                    var draw = new Random(Seeds.Of(seed, Seeds.Stream.HumanStarts));
                    if (draw.NextDouble() < humanShare && human.Pick(draw, own, humanKeepAttrs) is { } h)
                    {
                        (run.StartFrom, run.StartRecord, run.RestoreStash, fromHuman) = (h.Board, h.Record, true, true);
                        run.StartType = h.StartType;
                        Interlocked.Increment(ref HumanStarted);
                    }
                }
                if (own is not null && !fromHuman)
                {
                    var pick = new Random(Seeds.Of(seed, Seeds.Stream.MidgameStart));
                    var fromBad = false;
                    if (run.Withheld is null && pick.NextDouble() < midgameOwn && own.Pick(pick, badShare, pivotShare) is { } start)
                    {
                        ((run.StartFrom, run.StartRecord), fromBad) = (start.Start, start.Kind != 5);
                        run.StartType = start.Kind;
                        if (start.Kind == 3 && collapseShare > 0)
                        {
                            var c = new Random(Seeds.Of(seed, Seeds.Stream.Collapse));
                            if (c.NextDouble() < collapseShare)
                            {
                                var k = Math.Min(withheldIds.Count, c.Next(withholdKs[0], withholdKs[^1] + 1));
                                var held = start.Start.Item1.Cards.Where(x => x.Type == "Item").ToList();
                                bool Open(Guid id) => !held.Any(x => x.Id == id)
                                    || (data.Cards.TryGetValue(id, out var m) && held.Where(x => x.Id == id)
                                        .All(x => Array.IndexOf(RunData.TierOrder, x.Tier) < m.Tiers.Max(t => Array.IndexOf(RunData.TierOrder, t))));
                                var shuffled = withheldIds.OrderBy(_ => c.Next()).ToList();
                                var chosen = shuffled.Where(Open).Concat(shuffled.Where(id => !Open(id))).Take(Math.Max(1, k)).ToList();
                                run.Withheld = chosen.ToHashSet();
                                run.StartType = 4;
                                Interlocked.Increment(ref CollapseStarts);
                                Interlocked.Add(ref CollapseOpenItems, chosen.Count(Open));
                            }
                        }
                        if (stashPool is not null && run.StartFrom is not null && run.StartType is 2 or 3 or 4)
                        {
                            var sr = new Random(Seeds.Of(seed, Seeds.Stream.StashSeed));
                            if (sr.NextDouble() < stashShare)
                            {
                                var k = sr.Next(stashCounts[0], stashCounts[^1] + 1);
                                var (seededBoard, added) = stashPool.Inject(run.StartFrom, sr, k, data, run.Withheld);
                                if (added > 0)
                                {
                                    run.StartFrom = seededBoard;
                                    run.RestoreStash = true;
                                    Interlocked.Increment(ref StashSeeded);
                                    Interlocked.Add(ref StashSeedItems, added);
                                }
                            }
                        }
                    }
                    // The pools keep the policy's own states: never a withheld run's; bad states only from day-1 runs.
                    if (run.Withheld is null && !fromBad)
                    {
                        var natural = run.StartFrom is null;
                        run.OnDayStart = (board, record) => own.Add(board, record, natural);
                    }
                }
                if (run.StartType == 0 && run.Withheld is not null) run.StartType = run.WithheldUntilDay < int.MaxValue ? 7 : 1;
                if (dump is not null && run.StartFrom is null && run.Withheld is null)
                {
                    var inner = run.OnDayStart;
                    run.OnDayStart = (board, record) =>
                    {
                        inner?.Invoke(board, record);
                        if (board.Day < 3) return;
                        var row = GhostPool.ToJson(board, seed);
                        row["record"] = new JArray(record.Item1, record.Item2);
                        row["fates_used"] = record.Item3;
                        row["seed"] = seed;
                        lock (dumpLock) dump.WriteLine(row.ToString(Formatting.None));
                    };
                }
                if (pvpLog is not null)
                    run.OnPvpResult = p => { lock (pvpLogLock) pvpLog.WriteLine(JsonConvert.SerializeObject(new { seed, day = p.Day, key = p.Key, hero = p.Hero, won = p.Won })); };
                return run;
            }, baseSeed + i, envs, realPhi))
            .ToList();
        var luckTable = luck ? new PvpLuck(data, config.PvpLossPerDay, winWeight, tenWinBonus) : null;
        var encoder = new Encoder(vocab, hero, data) { Positions = true, Phi = phi, Extras = true, Fates = true };
        if (pools) encoder.Pools = new EncounterPools(data, hero, encoder.Features);
        var PL = pools ? EncounterPools.PL : 0;
        var PK = pools ? Encoder.PoolCards : 0;
        var header = JsonConvert.SerializeObject(new
        {
            G, E, F, O, P = 1, XE = Encoder.XE, XR = Encoder.RunState, XC = Encoder.CombatState, X = Encoder.XO, W = 1, PL, PK, vocab = vocab.Count + 1, envs,
            record_bytes = Record.Bytes + E * 4 + (E * Encoder.XE + O * Encoder.XO) * 4 + O * PL * 4 + O * PK * 12,
            hero, split, eval_from = evalFrom, opponents = opponents.Boards.Count, shaping, placement, phi, targets, fates = true,
            sparring_reward = sparringReward, luck, decision_kinds = DecisionKinds, option_kinds = OptionKinds, heroes = Heroes,
        });
        var output = new BinaryWriter(new BufferedStream(protocol, 1 << 16));
        // The legacy header and records are untouched unless --replay is present.
        if (replay)
        {
            var extended = JObject.Parse(header);
            extended["R"] = 1;
            extended["record_bytes"] = (int)extended["record_bytes"]! + 13;
            header = extended.ToString(Formatting.None);
        }
        // --sell-targets adds "S": 1 and E + 1 bytes after everything else (ent_sold, sell_row: WriteSlot).
        if (sellTargets)
        {
            var extended = JObject.Parse(header);
            extended["S"] = 1;
            extended["record_bytes"] = (int)extended["record_bytes"]! + E + 1;
            header = extended.ToString(Formatting.None);
        }
        if (startTypes)
        {
            var extended = JObject.Parse(header);
            extended["ST"] = 1;
            extended["start_types"] = JArray.FromObject(StartTypes);
            extended["record_bytes"] = (int)extended["record_bytes"]! + 1;
            header = extended.ToString(Formatting.None);
        }
        if (optEnt)
        {
            var extended = JObject.Parse(header);
            extended["OE"] = 1;
            extended["record_bytes"] = (int)extended["record_bytes"]! + O;
            header = extended.ToString(Formatting.None);
        }
        if (sellCf)
        {
            var extended = JObject.Parse(header);
            extended["CF"] = 1;
            extended["cf_strength"] = sellCfMode is "strength" or "both";
            extended["cf_obs"] = sellCfMode is "obs" or "both";
            header = extended.ToString(Formatting.None);
        }
        // Likewise --crn only adds "crn": true (a header without it is a run without CRN).
        if (crn)
        {
            var extended = JObject.Parse(header);
            extended["crn"] = true;
            header = extended.ToString(Formatting.None);
        }
        if (winWeight != 1.0 || tenWinBonus != 0.0)
        {
            var extended = JObject.Parse(header);
            extended["win_weight"] = winWeight;
            extended["ten_win_bonus"] = tenWinBonus;
            header = extended.ToString(Formatting.None);
        }
        output.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
        output.Flush();

        var input = new BinaryReader(Console.OpenStandardInput());
        foreach (var slot in slots) slot.Begin();
        void WriteSlot(Slot slot, float reward, bool done, (int Wins, int Losses, int Days) totals = default,
                       float? lastReward = null, bool? lastDone = null)
        {
            encoder.Write(output, slot.Observation!, slot.Pending, reward, done, totals, slot.Placement);
            if (replay)
            {
                output.Write(slot.CurrentSeed);
                output.Write(slot.Observation!.Wins + slot.Observation.Losses);
                output.Write(lastReward ?? reward);
                output.Write((byte)((lastDone ?? done) ? 1 : 0));
            }
            if (sellTargets)
            {
                // Header S=1: uint8 ent_sold[E] (1 on the entity being sold) and uint8 sell_row, 1 on a sell-target decision.
                var sold = encoder.SoldEntity(slot.Observation!, slot.Pending);
                for (var i = 0; i < E; i++) output.Write((byte)(i == sold ? 1 : 0));
                output.Write((byte)(slot.Pending?.Sold is not null ? 1 : 0));
            }
            // Header ST=1: the current run's start type, after the sell-target bytes.
            if (startTypes) output.Write((byte)(slot.Sim?.StartType ?? 0));
            // Header OE=1: int8 opt_ent[O], entity index (0..E-1) for target options, -1 otherwise.
            if (optEnt)
            {
                var map = encoder.TargetEntities(slot.Observation!, slot.Pending);
                for (var i = 0; i < O; i++) output.Write(map[i]);
            }
            // Header CF=1: variable-length counterfactual sell-target payload emitted immediately after sell_row==1 records.
            if (sellCf && slot.Pending?.Sold is { } soldCard && slot.Sim is { } sim)
            {
                var cfStr = sellCfMode is "strength" or "both";
                var cfObs = sellCfMode is "obs" or "both";
                var cf = sim.PeekSellTargets(soldCard, cfStr, cfObs, sellCfSamples);
                output.Write(cf.CandidateCount);
                output.Write(cf.SamplesPerCandidate);
                output.Write(slot.CurrentSeed);
                for (var k = 0; k < cf.CandidateCount; k++) output.Write(cf.StrengthMean[k]);
                for (var k = 0; k < cf.CandidateCount; k++) output.Write(cf.StrengthSeVs0[k]);
                for (var k = 0; k < cf.CandidateCount; k++) output.Write(cf.CandidateChanged[k]);
                if (cfObs)
                {
                    foreach (var sample in cf.Samples)
                    {
                        encoder.Write(output, sample.Observation, sample.Decision, 0f, false, default, sample.Placement);
                        if (replay)
                        {
                            output.Write(slot.CurrentSeed);
                            output.Write(sample.Observation.Wins + sample.Observation.Losses);
                            output.Write(0f);
                            output.Write((byte)0);
                        }
                        if (sellTargets)
                        {
                            for (var i = 0; i < E + 1; i++) output.Write((byte)0);
                        }
                        if (startTypes) output.Write((byte)sim.StartType);
                        if (optEnt)
                        {
                            for (var i = 0; i < O; i++) output.Write((sbyte)-1);
                        }
                    }
                }
            }
        }
        var finishedRuns = 0;
        // Per start type (finished runs): count, summed return (the records' rewards, terminal step included), the
        // off-line switch proxies, refused acquisitions of withheld cards (a leak except in withheld and collapse
        // runs, where they are the intended effect) and restored stash cards.
        var byType = StartTypes.ToDictionary(t => t, _ => new Dictionary<string, double>
            { ["runs"] = 0, ["return_sum"] = 0, ["wins_sum"] = 0, ["ten"] = 0, ["offline_kept"] = 0, ["offline_stash_days"] = 0,
              ["refused_withheld"] = 0, ["stash_restored"] = 0, ["withheld_gained"] = 0, ["mainline_gained"] = 0 });
        // Per start type, per situation (owner, r3: never a merged score): PvP wins and losses per day ("d05_w"), and
        // final wins / 10-wins of the runs by Mantis Shrimp held (board or stash) at the day-8 start ("shrimp_*",
        // "noshrimp_*"; a run that started later is classed by its start day; "nod8_*": ended before day 8) and by that
        // day's win-loss record ("rec_<w>_<l>_*").
        var situations = StartTypes.ToDictionary(t => t, _ => new SortedDictionary<string, double>(StringComparer.Ordinal));
        var runReturn = new double[envs];
        void Finish(Slot slot, int i)
        {
            if (slot.Sim is not { } sim) return;
            var name = StartTypes[Math.Clamp(sim.StartType, 0, StartTypes.Length - 1)];
            var sit = situations[name];
            void Add(string key, double v) => sit[key] = sit.GetValueOrDefault(key) + v;
            for (var d = 1; d < sim.DayWins.Length; d++)
            {
                if (sim.DayWins[d] > 0) Add($"d{d:00}_w", sim.DayWins[d]);
                if (sim.DayLosses[d] > 0) Add($"d{d:00}_l", sim.DayLosses[d]);
            }
            foreach (var group in sim.D8Day == 0 ? new[] { "nod8" }
                     : new[] { sim.D8Shrimp ? "shrimp" : "noshrimp", $"rec_{sim.D8Wins}_{sim.D8Losses}" })
            {
                Add(group + "_runs", 1); Add(group + "_wins", sim.Wins); Add(group + "_ten", sim.Wins >= 10 ? 1 : 0);
            }
            var t = byType[name];
            t["runs"] += 1; t["return_sum"] += runReturn[i]; t["offline_kept"] += sim.OfflineKept;
            t["wins_sum"] += sim.Wins; t["ten"] += sim.Wins >= 10 ? 1 : 0;
            t["offline_stash_days"] += sim.OfflineStashDays; t["refused_withheld"] += sim.LeaksRun; t["stash_restored"] += sim.StashRestoredRun;
            t["withheld_gained"] += sim.WithheldGained; t["mainline_gained"] += sim.MainLineGained;
            runReturn[i] = 0;
        }
        string SelfCheck() => JsonConvert.SerializeObject(new { selfcheck = true, base_seed = baseSeed, runs = finishedRuns,
            withheld_leaks = byType.Where(p => p.Key is not ("withheld" or "withheld_late" or "collapse")).Sum(p => (int)p.Value["refused_withheld"]),
            // withheld cards that entered the board or stash while withheld, in any run (must be 0; review r3 L1)
            withheld_gained = byType.Sum(p => (int)p.Value["withheld_gained"]),
            sell_hit = RunSimulator.SellTargetHit, sell_miss = RunSimulator.SellTargetMiss,
            sell_none = RunSimulator.SellTargetNone, human_starts = HumanStarted, pivot_starts = own?.PivotStarted ?? 0,
            collapse_starts = CollapseStarts, collapse_open_items = CollapseOpenItems,
            stash_seeded = StashSeeded, stash_seed_items = StashSeedItems, by_type = byType,
            situations = situations.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value) });
        void WriteSelfCheck()
        {
            if (selfcheckPath is null) return;
            try { if (Path.GetDirectoryName(Path.GetFullPath(selfcheckPath)) is { } dir) Directory.CreateDirectory(dir); } catch (IOException) { }
            try { File.WriteAllText(selfcheckPath + ".tmp", SelfCheck() + "\n"); File.Move(selfcheckPath + ".tmp", selfcheckPath, true); }
            catch (IOException) { }  // a self-check file is a report, never a reason to stop the run
        }
        float StepReward(Slot slot, RunObservation before, int winsBefore, int lossesBefore, bool finished, double potentialBefore)
        {
            var pvp = (float)(winWeight * PvpReward(slot, winsBefore, lossesBefore, sparringReward));
            var bonus = (finished && slot.Totals.Wins >= data.VictoriesToWin) ? (float)tenWinBonus : 0f;
            var luckAdj = Luck(slot, before, luckTable);
            var pot = (float)(shaping * ((finished ? 0 : slot.ShapingPotential) - potentialBefore));
            return pvp + bonus - luckAdj + pot;
        }
        foreach (var slot in slots) WriteSlot(slot, 0, false);
        output.Flush();
        while (true)
        {
            int[] actions;
            try
            {
                // Replay protocol: opcode 0 = ordinary vector step; opcode 1 = reset
                // one slot (index, seed, prefix length, exact encoded action indices).
                // Reset emits just that slot, with reward=done=0. The trailer retains
                // the final prefix transition for search branches that cross a PvP.
                if (replay)
                {
                    var opcode = input.ReadInt32();
                    if (opcode == 1)
                    {
                        var index = input.ReadInt32();
                        var seed = input.ReadInt32();
                        var length = input.ReadInt32();
                        if (index < 0 || index >= envs || length < 0 || length > 100000)
                            throw new ArgumentException("Invalid replay request");
                        var prefix = Enumerable.Range(0, length).Select(_ => input.ReadInt32()).ToArray();
                        var slot = slots[index];
                        slot.ResetTo(seed);
                        float lastReward = 0;
                        var lastDone = false;
                        foreach (var action in prefix)
                        {
                            if (lastDone || action < 0 || action >= Math.Min(O, slot.Pending?.Options.Count ?? 0))
                                throw new ArgumentException("Replay prefix ends or contains an illegal action");
                            var before = slot.Observation!;
                            var potential = slot.ShapingPotential;
                            var wins = before.Wins;
                            var losses = before.Losses;
                            slot.Step(FromRecordIndex(slot.Pending!.Options.Count, action));
                            lastDone = slot.Finished;
                            lastReward = StepReward(slot, before, wins, losses, lastDone, potential);
                        }
                        if (lastDone) slot.Step(0);
                        WriteSlot(slot, 0, false, lastReward: lastReward, lastDone: lastDone);
                        output.Flush();
                        continue;
                    }
                    if (opcode == 2)
                    {
                        // Non-clairvoyant future-worldline fork: replay prefix under baseSeed so root
                        // decision & options are fixed, reseed all future RNG to futureSeed, then take candAction.
                        var index = input.ReadInt32();
                        var baseSeedFork = input.ReadInt32();
                        var futureSeed = input.ReadInt32();
                        var length = input.ReadInt32();
                        if (index < 0 || index >= envs || length < 0 || length > 100000)
                            throw new ArgumentException("Invalid fork-replay request");
                        var prefix = Enumerable.Range(0, length).Select(_ => input.ReadInt32()).ToArray();
                        var candAction = input.ReadInt32();
                        var slot = slots[index];
                        slot.ResetTo(baseSeedFork);
                        float lastReward = 0;
                        var lastDone = false;
                        foreach (var action in prefix)
                        {
                            if (lastDone || action < 0 || action >= Math.Min(O, slot.Pending?.Options.Count ?? 0))
                                throw new ArgumentException("Fork-replay prefix ends or contains an illegal action");
                            var before = slot.Observation!;
                            var potential = slot.ShapingPotential;
                            var wins = before.Wins;
                            var losses = before.Losses;
                            slot.Step(FromRecordIndex(slot.Pending!.Options.Count, action));
                            lastDone = slot.Finished;
                            lastReward = StepReward(slot, before, wins, losses, lastDone, potential);
                        }
                        if (lastDone || candAction < 0 || candAction >= Math.Min(O, slot.Pending?.Options.Count ?? 0))
                            throw new ArgumentException("Fork-replay candidate action illegal or run already finished");
                        slot.ReseedFuture(futureSeed);
                        {
                            var before = slot.Observation!;
                            var potential = slot.ShapingPotential;
                            var wins = before.Wins;
                            var losses = before.Losses;
                            slot.Step(FromRecordIndex(slot.Pending!.Options.Count, candAction));
                            lastDone = slot.Finished;
                            lastReward = StepReward(slot, before, wins, losses, lastDone, potential);
                        }
                        var totals = lastDone ? slot.Totals : default;
                        if (lastDone) slot.Step(0);
                        WriteSlot(slot, 0, false, totals, lastReward: lastReward, lastDone: lastDone);
                        output.Flush();
                        continue;
                    }
                    if (opcode != 0) throw new ArgumentException("Unknown replay opcode");
                }
                actions = Enumerable.Range(0, envs).Select(_ => input.ReadInt32()).ToArray();
            }
            catch (EndOfStreamException)
            {
                if (withheldIds.Count > 0) Console.Error.WriteLine($"withhold: {RunSimulator.WithheldLeaks} refused acquisitions");
                if (sellTargets) Console.Error.WriteLine($"sell-targets: hit {RunSimulator.SellTargetHit} miss {RunSimulator.SellTargetMiss} none {RunSimulator.SellTargetNone}");
                pvpLog?.WriteLine(SelfCheck());
                WriteSelfCheck();
                return 0;
            }
            for (var i = 0; i < envs; i++)
            {
                var slot = slots[i];
                var (winsBefore, lossesBefore, potentialBefore) = (slot.Observation!.Wins, slot.Observation.Losses, slot.ShapingPotential);
                var before = slot.Observation;
                slot.Step(FromRecordIndex(slot.Pending?.Options.Count ?? 0, actions[i]));
                if (slot.Finished)
                {
                    // Potential-based shaping, Phi(end) = 0: it moves credit earlier without
                    // changing which policy is best (Ng, Harada & Russell 1999).
                    var reward = StepReward(slot, before, winsBefore, lossesBefore, true, potentialBefore);
                    var totals = slot.Totals;
                    runReturn[i] += reward;
                    Finish(slot, i);
                    slot.Step(0);  // on to the next run's first decision
                    WriteSlot(slot, reward, true, totals);
                    if (++finishedRuns % 20 == 0) WriteSelfCheck();
                }
                else
                {
                    var reward = StepReward(slot, before, winsBefore, lossesBefore, false, potentialBefore);
                    runReturn[i] += reward;
                    WriteSlot(slot, reward, false);
                }
            }
            output.Flush();
        }
    }

    /// <summary>Runs started from a human state (self-check).</summary>
    private static int HumanStarted;
    /// <summary>Collapse starts, and how many of their withheld items the state did not hold or held below top tier.</summary>
    private static int CollapseStarts, CollapseOpenItems;
    /// <summary>Behind/pivot/collapse starts that received data-driven endgame stash seeds (self-check).</summary>
    private static int StashSeeded, StashSeedItems;
    /// <summary>Start types (RunSimulator.StartType, header "start_types").</summary>
    public static readonly string[] StartTypes = { "natural", "withheld", "bad", "pivot", "collapse", "own", "human", "withheld_late", "human_post", "human_mid" };

    /// <summary>--midgame-stash-pool: hero-general late-game item pool (TSV: hero, guid, weight, tier[, name]) for seeding behind starts.</summary>
    private sealed class StashPool
    {
        private readonly List<(Guid Id, string Tier)> _items = new();
        private readonly double[] _cumulative;

        private StashPool(List<(Guid, string, double)> rows)
        {
            _cumulative = new double[rows.Count];
            var total = 0.0;
            for (var i = 0; i < rows.Count; i++)
            {
                _items.Add((rows[i].Item1, rows[i].Item2));
                _cumulative[i] = total += rows[i].Item3;
            }
        }

        public static StashPool Load(string path, string hero, CardRepository repo, RunData data)
        {
            var rows = new List<(Guid, string, double)>();
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("hero\t")) continue;
                var parts = line.Split('\t');
                if (parts.Length < 4 || !string.Equals(parts[0], hero, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Guid.TryParse(parts[1], out var id) || !repo.Items.ContainsKey(id)) continue;
                if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) || w <= 0) continue;
                var tier = parts[3].Trim();
                if (!data.Cards.TryGetValue(id, out var meta) || !meta.HasTier(tier)) continue;
                rows.Add((id, tier, w));
            }
            if (rows.Count == 0) throw new InvalidDataException($"--midgame-stash-pool {path}: no valid {hero} items");
            return new StashPool(rows);
        }

        public (GhostPool.Board Board, int Added) Inject(GhostPool.Board board, Random rng, int count, RunData data, HashSet<Guid>? withheld)
        {
            const int StashCapacity = 10;
            var heldIds = new HashSet<Guid>();
            var usedCells = 0;
            var nextPos = 0;
            foreach (var c in board.Cards)
            {
                if (c.Type != "Item") continue;
                heldIds.Add(c.Id);
                if (c.Zone == 2)
                {
                    usedCells += data.Cards.TryGetValue(c.Id, out var m) ? m.Cells : 1;
                    if (c.Position >= nextPos) nextPos = c.Position + 1;
                }
            }
            if (usedCells >= StashCapacity) return (board, 0);
            var cards = new List<GhostPool.Card>(board.Cards);
            var added = 0;
            var total = _cumulative[^1];
            for (var tries = 0; tries < 24 && added < count && usedCells < StashCapacity; tries++)
            {
                var u = rng.NextDouble() * total;
                var idx = Array.BinarySearch(_cumulative, u);
                if (idx < 0) idx = Math.Min(~idx, _items.Count - 1);
                var (id, tier) = _items[idx];
                if (heldIds.Contains(id) || (withheld is not null && withheld.Contains(id))) continue;
                if (!data.Cards.TryGetValue(id, out var meta) || !meta.HasTier(tier)) continue;
                if (usedCells + meta.Cells > StashCapacity) continue;
                cards.Add(new GhostPool.Card(id, tier, "", nextPos++, 2, "Item"));
                heldIds.Add(id);
                usedCells += meta.Cells;
                added++;
            }
            return added > 0 ? (board with { Cards = cards }, added) : (board, 0);
        }
    }

    /// <summary>--midgame-human: human day-start states (human_starts.py or V2 pivot pools), drawn by weight.</summary>
    private sealed class HumanStarts
    {
        private readonly List<(GhostPool.Board Board, int Wins, int Losses, bool FatesUsed, int StartType)> _states = new();
        private readonly double[] _cumulative;

        private HumanStarts(List<(GhostPool.Board, int, int, bool, int, double)> rows)
        {
            _cumulative = new double[rows.Count];
            var total = 0.0;
            for (var i = 0; i < rows.Count; i++)
            {
                _states.Add((rows[i].Item1, rows[i].Item2, rows[i].Item3, rows[i].Item4, rows[i].Item5));
                _cumulative[i] = total += rows[i].Item6;
            }
        }

        public static HumanStarts Load(string path, string hero)
        {
            var rows = new List<(GhostPool.Board, int, int, bool, int, double)>();
            foreach (var line in File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                var row = JObject.Parse(line);
                var board = GhostPool.Parse(row);
                if (board.Hero != hero) continue;
                var record = (JArray)row["record"]!;
                var fatesUsed = (bool?)row["fates_used"] ?? false;
                var st = Array.IndexOf(StartTypes, (string?)row["type"] ?? "human");
                if (st < 0) st = 6;
                var weight = (double?)row["weight"] ?? 1.0;
                if (!double.IsFinite(weight) || weight <= 0)
                    throw new InvalidDataException($"--midgame-human {path}: invalid weight {weight}");
                rows.Add((board, (int)record[0], (int)record[1], fatesUsed, st, weight));
            }
            if (rows.Count == 0) throw new InvalidDataException($"--midgame-human {path}: no {hero} states");
            return new HumanStarts(rows);
        }

        /// <summary>A state by weight. With keepAttrs and Gold+Prestige present on the row, uses the row's own
        /// pre-matched economy directly (works from episode 1 on late days); else borrows economy from own states.</summary>
        public (GhostPool.Board Board, (int, int, bool) Record, int StartType)? Pick(Random rng, OwnStarts? own, bool keepAttrs = false)
        {
            var u = rng.NextDouble() * _cumulative[^1];
            var i = Array.BinarySearch(_cumulative, u);
            var (board, wins, losses, fatesUsed, startType) = _states[i < 0 ? Math.Min(~i, _states.Count - 1) : i];
            if (keepAttrs && board.Attributes.ContainsKey("Gold") && board.Attributes.ContainsKey("Prestige"))
                return (board, (wins, losses, fatesUsed), startType);
            if (own?.Economy(rng, board.Day, losses) is not { } economy) return null;
            var eco = economy.Attributes;
            var attributes = new Dictionary<string, int>(board.Attributes);
            foreach (var key in new[] { "Gold", "Income", "Prestige" })
                if (eco.TryGetValue(key, out var v)) attributes[key] = v;
            // Experience only toward the same level (else the run's own level-up bookkeeping would be off).
            attributes["Experience"] = eco.GetValueOrDefault("Level") == attributes.GetValueOrDefault("Level") ? eco.GetValueOrDefault("Experience") : 0;
            return (board with { Attributes = attributes }, (wins, losses, economy.FatesUsed), startType);
        }
    }

    /// <summary>exp-143: day-start states of this process's own runs, up to 64 per day from day 3 on (a full
    /// day's list replaces a random entry). A start picks a day uniformly among the days held, so late days
    /// get as many starts as early ones although fewer runs live that long. None until 32 are held.</summary>
    private sealed class OwnStarts
    {
        private const int PerDay = 64, MinHeld = 32;
        private readonly SortedDictionary<int, List<(GhostPool.Board, (int, int, bool))>> _byDay = new();
        // Bad day-start states (--midgame-bad-share), per day like _byDay, on their own Random: with no bad share
        // nothing here is kept or drawn, and _byDay and _rng go exactly as before.
        private readonly SortedDictionary<int, List<(GhostPool.Board, (int, int, bool))>> _badByDay = new();
        private readonly int[]? _badDays;
        private const int BadMin = 16;
        private int _badHeld;
        private static bool Bad(int day, int losses) => losses >= Math.Max(2, (day + 1) / 3);
        private readonly Random _rng, _badRng;
        private readonly object _lock = new();
        private int _held;

        // Pivot states (--midgame-pivot-share): days _pivotDays of natural runs, any record; own Random, so with no
        // pivot share nothing changes.
        private readonly SortedDictionary<int, List<(GhostPool.Board, (int, int, bool))>> _pivotByDay = new();
        private readonly int[]? _pivotDays;
        private readonly bool _pivotBehind;
        private int _pivotHeld;
        private readonly Random _pivotRng;
        public int PivotStarted;

        public OwnStarts(int seed, int[]? badDays = null, int[]? pivotDays = null, bool pivotBehind = false)
        {
            _rng = new Random(Seeds.Of(seed, Seeds.Stream.OwnStarts));
            _badRng = new Random(Seeds.Of(seed, Seeds.Stream.BadStarts));
            _pivotRng = new Random(Seeds.Of(seed, Seeds.Stream.PivotStarts));
            _badDays = badDays;
            _pivotDays = pivotDays;
            _pivotBehind = pivotBehind;
        }


        /// <summary>natural: the run started on day 1 (its states may enter the bad pool).</summary>
        public void Add(GhostPool.Board board, (int Wins, int Losses, bool FatesUsed) record, bool natural = true)
        {
            if (board.Day < 3) return;
            lock (_lock)
            {
                if (!_byDay.TryGetValue(board.Day, out var list)) _byDay[board.Day] = list = new();
                if (list.Count < PerDay) { list.Add((board, record)); _held++; }
                else list[_rng.Next(PerDay)] = (board, record);
                if (_pivotDays is { } pd && natural && board.Day >= pd[0] && board.Day <= pd[^1]
                    && (!_pivotBehind || Bad(board.Day, record.Losses)))
                {
                    if (!_pivotByDay.TryGetValue(board.Day, out var piv)) _pivotByDay[board.Day] = piv = new();
                    if (piv.Count < PerDay) { piv.Add((board, record)); _pivotHeld++; }
                    else piv[_pivotRng.Next(PerDay)] = (board, record);
                }
                if (_badDays is { } days && natural && board.Day >= days[0] && board.Day <= days[^1] && Bad(board.Day, record.Losses))
                {
                    if (!_badByDay.TryGetValue(board.Day, out var bad)) _badByDay[board.Day] = bad = new();
                    if (bad.Count < PerDay) { bad.Add((board, record)); _badHeld++; }
                    else bad[_badRng.Next(PerDay)] = (board, record);
                }
            }
        }

        /// <summary>The attributes (gold, income, prestige, level, experience...) of an own state of that day, the one
        /// with the nearest loss count (ties at random); null if none of that day is held.</summary>
        public (Dictionary<string, int> Attributes, bool FatesUsed)? Economy(Random rng, int day, int losses)
        {
            lock (_lock)
            {
                if (_held < MinHeld || !_byDay.TryGetValue(day, out var list) || list.Count == 0) return null;
                var best = list.Min(e => Math.Abs(e.Item2.Item2 - losses));
                var near = list.Where(e => Math.Abs(e.Item2.Item2 - losses) == best).ToList();
                var e = near[rng.Next(near.Count)];
                // Prestige and Fates go together: a state past its revival lends both.
                return (new Dictionary<string, int>(e.Item1.Attributes), e.Item2.Item3);
            }
        }

        /// <summary>Kind: 2 bad, 3 pivot, 5 ordinary own (EnvServer.StartTypes).</summary>
        public ((GhostPool.Board, (int, int, bool)) Start, int Kind)? Pick(Random rng, double badShare = 0, double pivotShare = 0)
        {
            lock (_lock)
            {
                if (_held < MinHeld) return null;
                if (badShare > 0 && _badHeld >= BadMin && rng.NextDouble() < badShare)
                {
                    var bad = _badByDay.Values.ToList();
                    var day = bad[rng.Next(bad.Count)];
                    return (day[rng.Next(day.Count)], 2);
                }
                // Of the starts that are not bad, pivotShare / (1 - badShare): pivotShare of all own starts.
                if (pivotShare > 0 && _pivotHeld >= BadMin && rng.NextDouble() < pivotShare / Math.Max(1e-9, 1 - badShare))
                {
                    var piv = _pivotByDay.Values.ToList();
                    var day = piv[rng.Next(piv.Count)];
                    PivotStarted++;
                    return (day[rng.Next(day.Count)], 3);  // like a bad start: its states do not enter the bad or pivot pools
                }
                var days = _byDay.Values.ToList();
                var list = days[rng.Next(days.Count)];
                return (list[rng.Next(list.Count)], 5);
            }
        }
    }

    /// <summary>Train boards repeated as many times as the copies file says (shared, not cloned).</summary>
    /// <summary>One CPU scorer is shared by the env-server processes in a vector environment.
    /// The run thread samples the same board used for the simulator potential.</summary>
    private sealed class RealPhiClient : IDisposable
    {
        private readonly System.Net.Sockets.NetworkStream _stream;
        private readonly BinaryReader _reader;
        private readonly Encoder _encoder;
        private readonly MemoryStream _record = new();
        private readonly BinaryWriter _writer;

        public RealPhiClient(string path, string hero, RunData data, Dictionary<Guid, int> vocab)
        {
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            _stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            _reader = new BinaryReader(_stream);
            _writer = new BinaryWriter(_record);
            _encoder = new Encoder(vocab, hero, data) { Positions = true, Extras = true };
            var ids = System.Text.Encoding.ASCII.GetBytes(string.Join("\n", vocab.OrderBy(p => p.Value).Select(p => p.Key)));
            var vocabHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ids));
            var header = JsonConvert.SerializeObject(new
                { G, E, F, O, P = 1, XE = Encoder.XE, X = Encoder.XO, hero, vocab_hash = vocabHash });
            _stream.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
            if (_reader.ReadByte() != 1) throw new InvalidDataException("Real Phi scorer rejected the observation schema");
        }

        public double Score(RunSimulator run)
        {
            _record.Position = 0;
            _encoder.Write(_writer, run.Observe(), null, 0, false, placement: run.Placement());
            _stream.Write(_record.GetBuffer(), 0, checked((int)_record.Position));
            return _reader.ReadDouble();
        }

        public void Dispose()
        {
            _reader.Dispose();  // owns the stream
            _writer.Dispose();  // owns the buffer
        }
    }

    private static GhostPool Weighted(string ghostsPath, string copiesPath, string? evalFrom)
    {
        var copies = File.ReadLines(copiesPath).Select(l => l.Split('\t'))
            .Where(f => f.Length >= 2 && int.TryParse(f[0], out _))
            .ToDictionary(f => int.Parse(f[0]), f => int.Parse(f[1]));
        var pool = GhostPool.Load(ghostsPath);
        var repeated = pool.Boards.SelectMany((b, i) => Enumerable.Repeat(b, copies.GetValueOrDefault(i))).ToList();
        pool.Boards.Clear();
        pool.Boards.AddRange(repeated);
        return pool.Where(b => GhostPool.Trains(b, evalFrom));
    }

    /// <summary>Run data, the opponents of the split, the bot's prior (train boards) and the vocabulary.</summary>
    private static (RunData, GhostPool, Prior, RunConfig, Dictionary<Guid, int>) World(
        string dbPath, string? ghostsPath, string hero, string split, string? evalFrom, string? tierFile)
    {
        var data = RunData.Load(dbPath);
        var all = GhostPool.Load(ghostsPath ?? throw new ArgumentException("--ghosts PATH"));
        var train = all.Where(b => GhostPool.Trains(b, evalFrom));
        var opponents = split switch
        {
            "eval" => all.Where(b => GhostPool.Evals(b, evalFrom)),
            "all" => all,
            _ => train,
        };
        var config = new RunConfig { Hero = hero };
        tierFile ??= RunConfig.DefaultEncounters;
        if (File.Exists(tierFile)) config.EncounterTiersByDay = JObject.Parse(File.ReadAllText(tierFile));
        var prior = new Prior(train, hero);
        Console.Error.WriteLine($"{opponents.Boards.Count} ghost boards as opponents ({split}), prior of {prior.Boards.Count} {hero} boards, {prior.LateBoards.Count} late ones as targets");
        return (data, opponents, prior, config, Vocabulary(VocabPath));
    }

    /// <summary>
    /// What the simulator deals, for checking against live play day by day
    /// (tools/bazaar_plugin/offer_audit.py): the sparring bot's runs, one JSON line per decision it
    /// made with the day, hour, kind and every option (kind, encounter, card, tier).
    ///
    ///   offer-audit --runs 20 [--seed 1] [--hero Vanessa] --ghosts PATH [--encounter-tiers PATH] --out offers.jsonl
    /// </summary>
    public static int OfferAudit(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var runs = int.TryParse(Arg("--runs"), out var r) ? r : 20;
        var baseSeed = int.TryParse(Arg("--seed"), out var s) ? s : 1;
        var (data, opponents, prior, config, _) = World(dbPath, Arg("--ghosts"), Arg("--hero") ?? "Vanessa", "all", null,
                                                        Arg("--encounter-tiers"));
        using var output = new StreamWriter(Arg("--out") ?? "offers.jsonl");
        for (var i = 0; i < runs; i++)
        {
            var seed = baseSeed + i;
            var sim = new RunSimulator(data, repo, opponents, prior, config, seed);
            sim.Recorder = (run, decision, chosen) =>
            {
                var at = run.Observe();
                output.WriteLine(JsonConvert.SerializeObject(new
                {
                    seed, day = at.Day, hour = at.Hour, level = at.Level, kind = decision.Kind, chosen,
                    options = decision.Options.Select(o => new object?[] { o.Kind, o.Encounter, o.Card, o.Tier }),
                    // An event's dealt steps the bot could not pay for (shown, not takeable; live lists them).
                    shut = run.PlayShut?.Select(o => new object?[] { o.Kind, o.Encounter, o.Card, o.Tier }),
                }));
            };
            sim.Run(seed);
        }
        return 0;
    }

    /// <summary>
    /// The sparring bot's decisions as training data for behaviour cloning (tools/rl/bc.py).
    ///
    ///   record-bot --runs 50 [--seed 1] [--hero Vanessa] --ghosts PATH [--split train] --out bot.bin
    ///
    /// Writes env-server's JSON header line (plus "row_bytes"), then per decision the bot made: the
    /// env record of that moment, int32 the option it took (encoded index), float32 the PvP wins
    /// the run still went on to get. A choice past the encoding's cut of long option lists is skipped.
    /// </summary>
    public static int RecordBot(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var runs = int.TryParse(Arg("--runs"), out var r) ? r : 50;
        var baseSeed = int.TryParse(Arg("--seed"), out var s) ? s : 1;
        var hero = Arg("--hero") ?? "Vanessa";
        var split = Arg("--split") ?? "train";
        var evalFrom = Arg("--eval-from");
        var (data, opponents, prior, config, vocab) = World(dbPath, Arg("--ghosts"), hero, split, evalFrom, Arg("--encounter-tiers"));
        var encoder = new Encoder(vocab, hero, data);
        using var file = new BinaryWriter(File.Create(Arg("--out") ?? "bot.bin"));
        var header = JsonConvert.SerializeObject(new
        {
            G, E, F, O, vocab = vocab.Count + 1, record_bytes = Record.Bytes, row_bytes = Record.Bytes + 8,
            hero, split, eval_from = evalFrom, decision_kinds = DecisionKinds, option_kinds = OptionKinds, heroes = Heroes,
        });
        file.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
        var decisions = 0;
        for (var i = 0; i < runs; i++)
        {
            var seed = baseSeed + i;
            var rows = new List<(byte[] Record, int Action, int WinsAt)>();
            var sim = new RunSimulator(data, repo, opponents, prior, config, seed);
            sim.Recorder = (run, decision, chosen) =>
            {
                var index = ToRecordIndex(decision.Options.Count, chosen);
                if (index < 0) return;
                var observation = run.Observe();
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                    encoder.Write(writer, observation, decision, 0, false);
                rows.Add((buffer.ToArray(), index, observation.Wins));
            };
            var wins = (int)sim.Run(seed)["wins"]!;
            foreach (var row in rows)
            {
                file.Write(row.Record);
                file.Write(row.Action);
                file.Write((float)(wins - row.WinsAt));
            }
            decisions += rows.Count;
            Console.Error.WriteLine($"run {i + 1}/{runs} seed {seed}: {wins} wins, {rows.Count} decisions");
        }
        Console.Error.WriteLine($"{decisions} decisions from {runs} runs");
        return 0;
    }

    /// <summary>A decision with more than O options is encoded as its first O-1 and its last
    /// (pass or reroll). These map between the option list and the encoded index (-1: not encodable).</summary>
    public static int ToRecordIndex(int count, int chosen)
        => count <= O ? chosen : chosen < O - 1 ? chosen : chosen == count - 1 ? O - 1 : -1;

    public static int FromRecordIndex(int count, int action)
        => count > O && action == O - 1 ? count - 1 : action;

    /// <summary>Every card, encounter and monster id in GameData, numbered from 1 (0 is "none").</summary>
    internal static Dictionary<Guid, int> Vocabulary(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        connection.Open();
        var ids = new List<Guid>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Data FROM cards";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (Guid.TryParse((string?)JObject.Parse(reader.GetString(0))["Id"], out var id)) ids.Add(id);
        }
        foreach (var table in new[] { "monsters" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT Data FROM {table}";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (Guid.TryParse((string?)JObject.Parse(reader.GetString(0))["Id"], out var id)) ids.Add(id);
        }
        return ids.Distinct().OrderBy(g => g).Select((g, i) => (g, i + 1)).ToDictionary(p => p.g, p => p.Item2);
    }

    /// <summary>The step's wins; with --sparring-reward a step that held a PvP gets (won + sparring wins) / (1 + fights).</summary>
    private static float PvpReward(Slot slot, int winsBefore, int lossesBefore, bool sparringReward)
    {
        var o = slot.Observation!;
        var won = o.Wins - winsBefore;
        if (!sparringReward || o.Wins + o.Losses - winsBefore - lossesBefore != 1 || slot.SparringWins.Fights == 0) return won;
        return (won + slot.SparringWins.Won) / (1f + slot.SparringWins.Fights);
    }

    /// <summary>exp-172: (won - q) * Gap for a step that held a PvP (q as PvpReward's sparring average), else 0.</summary>
    private static float Luck(Slot slot, RunObservation before, PvpLuck? table)
    {
        var o = slot.Observation!;
        if (table is null || o.Wins + o.Losses - before.Wins - before.Losses != 1) return 0;
        var won = o.Wins - before.Wins;
        var q = PvpReward(slot, before.Wins, before.Losses, true);
        return (float)((won - q) * table.Gap(before.Day, before.Prestige, before.Wins, before.FatesUsed));
    }

    /// <summary>One run on its own thread, paused at every decision.</summary>
    private sealed class Slot : IRunPolicy
    {
        private readonly Func<int, RunSimulator> _make;
        private readonly SemaphoreSlim _toRun = new(0), _toServer = new(0);
        private readonly int _firstSeed, _stride;
        private int _action, _episode;
        private int _seedOrigin;
        private int? _resetSeed;
        private sealed class ReplayRestart : Exception { }
        public int CurrentSeed { get; private set; }
        private RunSimulator? _sim;
        public RunSimulator? Sim => _sim;

        public Decision? Pending;
        public RunObservation? Observation;
        /// <summary>Start socket of each fighting board item when Observation was taken.</summary>
        public List<(Held Held, int Socket)>? Placement;
        public bool Finished;
        public (int Wins, int Losses, int Days) Totals;
        /// <summary>exp-171: the run's PotentialWins when Observation was taken.</summary>
        public (int Won, int Fights) SparringWins;

        private readonly RealPhiClient? _realPhi;
        private double _realPotential;
        public double ShapingPotential => _realPhi is null ? Observation!.Potential : _realPotential;

        public Slot(Func<int, RunSimulator> make, int firstSeed, int stride, RealPhiClient? realPhi)
            => (_make, _firstSeed, _seedOrigin, _stride, _realPhi) = (make, firstSeed, firstSeed, stride, realPhi);

        public int Choose(RunSimulator run, Decision decision)
        {
            Pending = decision;
            Observation = run.Observe();
            Placement = run.Placement();
            SparringWins = run.PotentialWins;
            _toServer.Release();
            _toRun.Wait();
            if (_resetSeed.HasValue) throw new ReplayRestart();
            return _action;
        }

        public void Begin()
        {
            new Thread(Loop) { IsBackground = true, Name = $"run-{_firstSeed}" }.Start();
            _toServer.Wait();
        }

        /// <summary>Answer the pending decision (or start the next run after one finished) and
        /// wait for the next decision or the end of the run.</summary>
        public void Step(int action)
        {
            _action = action;
            _sim?.InstallTransforms();
            _toRun.Release();
            _toServer.Wait();
        }

        public void ResetTo(int seed)
        {
            _resetSeed = seed;
            Step(0);
            // Step installed the old simulator's main-thread context. An empty
            // prefix still needs the newly constructed run's context for encoding.
            _sim?.InstallTransforms();
        }

        public void ReseedFuture(int futureSeed) => _sim?.ReseedFuture(futureSeed);

        private void Loop()
        {
            while (true)
            {
                if (_resetSeed is { } seed)
                {
                    _seedOrigin = seed;
                    _episode = 0;
                    _resetSeed = null;
                }
                Finished = false;
                CurrentSeed = _seedOrigin + _episode * _stride;
                _sim = _make(CurrentSeed);
                _sim.Policy = this;
                if (_realPhi is not null)
                {
                    _realPotential = 0;
                    _sim.ObservePotentialBoard = run => _realPotential = _realPhi.Score(run);
                }
                JObject result;
                try { result = _sim.Run(CurrentSeed); }
                catch (ReplayRestart) { continue; }
                _episode++;
                Observation = _sim.Observe();
                Placement = _sim.Placement();
                SparringWins = _sim.PotentialWins;
                Totals = ((int)result["wins"]!, (int)result["losses"]!, (int)result["lastDay"]!);
                Pending = null;
                Finished = true;
                _toServer.Release();
                _toRun.Wait();
            }
        }
    }

    /// <summary>Record layout, little-endian, packed:
    /// float32 global[G]; int32 ent_card[E], ent_tier[E], ent_type[E]; float32 ent_feat[E*F];
    /// int32 opt_kind[O], opt_card[O], opt_enc[O], opt_tier[O]; float32 opt_price[O]; float32 opt_feat[O*F];
    /// uint8 mask[O]; float32 reward; uint8 done; int32 ep_wins, ep_losses, ep_days;
    /// env-server only (header P=1): int32 ent_pos[E], 1 + the start socket of a fighting board item
    /// or of a socket effect, 0 otherwise (stash, skills, board items left out of the fight);
    /// then float32 ent_x[E*XE] (Encoder.Extra) and opt_x[O*XO] (the offered card's enchantment);
    /// then with --pools (header PL > 0) float32 opt_pool[O*PL] (EncounterPools), and (header PK) the
    /// PK likeliest cards each option's encounter deals: int32 opt_pool_card[O*PK], opt_pool_tier[O*PK],
    /// float32 opt_pool_w[O*PK] (share of the cards dealt).
    /// Header W=1: in shop decisions, entities of type 5 after the held ones are the offers the policy
    /// cannot afford yet (RunObservation.Window).</summary>
    internal static class Record
    {
        public const int Bytes = G * 4 + E * 4 * 3 + E * F * 4 + O * 4 * 4 + O * 4 + O * F * 4 + O + 4 + 1 + 12;
    }

    internal sealed class Encoder
    {
        private readonly Dictionary<Guid, int> _vocab;
        private readonly RunData _data;
        private readonly int _heroIndex;
        private readonly ConcurrentDictionary<(Guid, string), float[]> _features = new();

        /// <summary>Append ent_pos (env-server); record-bot keeps the old layout.</summary>
        public bool Positions;

        /// <summary>B1: the last PvP's board-strength potential in global[28] (env-server --phi-feature).</summary>
        public bool Phi;

        /// <summary>Whether the run's Fates (the one revival at prestige 0) are used, in global[30] (env-server).</summary>
        public bool Fates;

        /// <summary>B5: append opt_pool[O*PL] after ent_pos, ent_x and opt_x (env-server --pools).</summary>
        public EncounterPools? Pools;

        /// <summary>exp-085: how many likeliest pool cards per option go into the record.</summary>
        public const int PoolCards = 16;

        private static readonly HashSet<string> PoolKinds = new() { "merchant", "event", "pedestal", "step", "levelup" };

        /// <summary>Append ent_x and opt_x (env-server, after ent_pos); record-bot keeps the old layout.</summary>
        public bool Extras;

        /// <summary>Every enchantment in GameData (19.2), in a fixed order.</summary>
        public static readonly string[] Enchantments =
            { "Heavy", "Icy", "Turbo", "Shielded", "Toxic", "Fiery", "Mossy", "Restorative", "Obsidian", "Deadly", "Shiny", "Radiant", "Golden" };
        /// <summary>Per entity: enchantment one-hot, could take one (eligible, none yet), and the
        /// gains from events (Held.Gains: the permanent ones and the day's and hour's) in the
        /// FeatureAttributes, scaled the same. The CooldownMax slot is the change in the cooldown
        /// the card runs on (CooldownGain), so percent and flat reductions count in milliseconds.
        /// None of these show in the card's own numbers.</summary>
        /// Then two for the shop window (entity type 5, an offer the policy cannot buy now: too dear, or
        /// no room for it): 1, and (price - gold) / 20 (0 or less: affordable, but no room).
        public static readonly int XE = Enchantments.Length + 1 + FeatureAttributes.Length + 2 + RunState + CombatState;
        public static readonly int WindowSlot = Enchantments.Length + 1 + FeatureAttributes.Length;
        // Economic state only; the combat state is a separate input to BoardContext.
        public const int RunState = 9;
        public const int CombatState = BattleFeatures.Count;
        public static readonly int RunStateSlot = WindowSlot + 2;
        private static readonly ECardAttributeType[] Counters =
            { ECardAttributeType.Custom_0, ECardAttributeType.Custom_1, ECardAttributeType.Custom_2, ECardAttributeType.Custom_3 };
        /// <summary>Per option: the enchantment the offered card comes with (one-hot).</summary>
        public static readonly int XO = Enchantments.Length;
        private static readonly ECardAttributeType?[] DeltaTypes = FeatureAttributes
            .Select(a => Enum.TryParse<ECardAttributeType>(a, out var t) ? t : (ECardAttributeType?)null).ToArray();

        private float[] Extra(Held? h, int? shortBy = null, RunObservation? o = null)
        {
            var x = new float[XE];
            if (h is null) return x;
            if (h.Enchantment is { } e && Array.IndexOf(Enchantments, e) is var k and >= 0) x[k] = 1;
            x[Enchantments.Length] = h.Card.EnchantmentEligible && h.Enchantment is null ? 1 : 0;
            var gains = h.Gains;
            for (var a = 0; a < DeltaTypes.Length; a++)
                if (DeltaTypes[a] == ECardAttributeType.CooldownMax)
                    x[Enchantments.Length + 1 + a] = (float)(CooldownGain(h.Card, h.Tier, gains) / FeatureScale[a]);
                else if (DeltaTypes[a] is { } t && gains.TryGetValue(t, out var v))
                    x[Enchantments.Length + 1 + a] = (float)(v / FeatureScale[a]);
            if (shortBy is { } by) (x[WindowSlot], x[WindowSlot + 1]) = (1, by / 20f);
            var at = RunStateSlot;
            var quests = Quests(h.Card);
            for (var q = 0; q < 3; q++, at++)
                if (q < quests.Count)
                {
                    var (attribute, target) = quests[q];
                    var counter = CardRules.Attribute(h.Card, h.Tier, attribute.ToString()) + h.Gain(attribute);
                    x[at] = target <= 0 ? 1 : Math.Clamp(counter / (float)target, 0, 1);
                }
            foreach (var counter in Counters)
            {
                var value = EconomicCounter(h.Card.Name, counter) ? CardRules.Attribute(h.Card, h.Tier, counter.ToString()) + h.Gain(counter) : 0;
                x[at++] = !EconomicCounter(h.Card.Name, counter) ? 0
                    : CounterThresholds(h.Card).TryGetValue(counter, out var reached)
                    ? Progress(value, reached) : value / (float)(Math.Abs(value) + 20);
            }
            var sell = h.Card.Type != "Item" ? 0  // a skill is not sold
                : o?.SellValues.TryGetValue(h, out var known) == true ? known
                : Math.Max(0, _data.SellPrice(h.Card, h.Tier) + h.Gain(ECardAttributeType.SellPrice));
            x[at++] = sell / 20f;
            x[at++] = o?.BoughtThisVisit.Contains(h) == true ? 1 : 0;
            Array.Copy(BattleFeatures.Of(h), 0, x, at, CombatState);
            return x;
        }

        private static bool EconomicCounter(string name, ECardAttributeType attr) => (name, attr) switch
        {
            ("Bootstraps" or "Business Card" or "Gearnola Bar", ECardAttributeType.Custom_1) => true,
            ("Business Card" or "Tour Schedule" or "Treasure Map", ECardAttributeType.Custom_2) => true,
            ("Assembly Line" or "Lucky Clover", ECardAttributeType.Custom_0) => true,
            ("Wrench" or "Photo Booth" or "Angle Grinder Drone", ECardAttributeType.Custom_3) => true,
            _ => false,
        };

        /// <summary>The way from the last threshold reached to the next, 1 past the last.</summary>
        private static float Progress(int value, int[] reached)
        {
            var previous = 0;
            foreach (var next in reached)
            {
                if (value < next) return Math.Clamp((value - previous) / (float)(next - previous), 0, 1);
                previous = next;
            }
            return 1;
        }

        private static readonly ConcurrentDictionary<Guid, List<(ECardAttributeType Attribute, int Target)>> QuestsByCard = new();
        private static readonly ConcurrentDictionary<Guid, Dictionary<ECardAttributeType, int[]>> ThresholdsByCard = new();

        /// <summary>A card's quest entries in GameData's order: the counter and its target.</summary>
        private List<(ECardAttributeType Attribute, int Target)> Quests(RunData.CardMeta card) => QuestsByCard.GetOrAdd(card.Id, id =>
            (_data.CardRows.TryGetValue(card.Id, out var row) ? row["Quests"] as JArray : null)?.OfType<JObject>()
                .SelectMany(group => (group["Entries"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                .Where(entry => Enum.TryParse<ECardAttributeType>((string?)entry["AttributeType"], out var _))
                .Select(entry => (Enum.Parse<ECardAttributeType>((string)entry["AttributeType"]!),
                                  entry["Target"] is JObject t ? (int?)t["Value"] ?? 1 : (int?)entry["Target"] ?? 1))
                .ToList() ?? new());

        /// <summary>
        /// The values at which a card's own prerequisites on its Custom_0..3 start to hold, where they
        /// compare it to a constant above 0 (TPrerequisiteCardCount on TTargetCardSelf, TCardConditionalAttribute
        /// against TFixedValue): "at least N" and "equal to N" hold from N, "more than N" from N + 1.
        /// "Equal to 0" (a first-use flag) and "less than" ones say nothing about progress.
        /// </summary>
        private Dictionary<ECardAttributeType, int[]> CounterThresholds(RunData.CardMeta card) => ThresholdsByCard.GetOrAdd(card.Id, _ =>
        {
            var found = new Dictionary<ECardAttributeType, SortedSet<int>>();
            void Walk(JToken? token)
            {
                if (token is JArray array) { foreach (var item in array) Walk(item); return; }
                if (token is not JObject o) return;
                if ((string?)o["$type"] == "TPrerequisiteCardCount" && (string?)J.At(o, "Subject", "$type") == "TTargetCardSelf")
                    Conditions(J.At(o, "Subject", "Conditions"));
                foreach (var property in o.Properties()) Walk(property.Value);
            }
            void Conditions(JToken? token)
            {
                if (token is not JObject c) return;
                foreach (var inner in (c["Conditions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) Conditions(inner);
                if ((string?)c["$type"] != "TCardConditionalAttribute" || (string?)J.At(c, "ComparisonValue", "$type") != "TFixedValue"
                    || !Enum.TryParse<ECardAttributeType>((string?)c["Attribute"], out var attribute) || Array.IndexOf(Counters, attribute) < 0)
                    return;
                var value = (int)Math.Round((double?)J.At(c, "ComparisonValue", "Value") ?? 0);
                int? from = (string?)c["ComparisonOperator"] switch
                {
                    "GreaterThanOrEqual" or "Equal" when value > 0 => value,
                    "GreaterThan" when value >= 0 => value + 1,
                    _ => null,
                };
                if (from is { } f) (found.TryGetValue(attribute, out var set) ? set : found[attribute] = new SortedSet<int>()).Add(f);
            }
            if (_data.CardRows.TryGetValue(card.Id, out var row)) Walk(row["Abilities"]);
            return found.ToDictionary(p => p.Key, p => p.Value.ToArray());
        });

        /// <summary>
        /// What the run's gains do to a card's cooldown, in ms: the cooldown the engine runs it on
        /// with them (CardInstance.ReducedCooldown: printed CooldownMax less FlatCooldownReduction,
        /// then less PercentCooldownReduction percent of that, capped at 100%, never below 1 s unless
        /// printed lower) less the one without them, both from the tier's own numbers. A gain in
        /// CooldownMax alone comes out as itself, as before; Feather, Scrap Metal, Insect Wing,
        /// Translation Crystal, Clockwork Blades, Yetarian Cooler and steps like Hasten give percent
        /// (10% on a 6 s item: -600), Optimization Protocol and two other steps flat, which the
        /// observation did not show. Board auras and the enchantment stay out, as for the other
        /// slots (the enchantment has its one-hot; the base features read the tier without it). A
        /// card with no cooldown keeps its CooldownMax gain.
        /// </summary>
        internal static int CooldownGain(RunData.CardMeta card, string tier, IReadOnlyDictionary<ECardAttributeType, int> gains)
        {
            var cooldown = gains.GetValueOrDefault(ECardAttributeType.CooldownMax);
            var flat = gains.GetValueOrDefault(ECardAttributeType.FlatCooldownReduction);
            var percent = gains.GetValueOrDefault(ECardAttributeType.PercentCooldownReduction);
            var printed = CardRules.Attribute(card, tier, "CooldownMax");
            if (flat == 0 && percent == 0 || printed + cooldown <= 0 || printed <= 0) return cooldown;
            var baseFlat = CardRules.Attribute(card, tier, "FlatCooldownReduction");
            var basePercent = CardRules.Attribute(card, tier, "PercentCooldownReduction");
            return CardInstance.ReducedCooldown(printed + cooldown, baseFlat + flat, basePercent + percent)
                   - CardInstance.ReducedCooldown(printed, baseFlat, basePercent);
        }

        public Encoder(Dictionary<Guid, int> vocab, string hero, RunData data)
            => (_vocab, _heroIndex, _data) = (vocab, Array.IndexOf(Heroes, hero), data);

        private int Index(Guid? id) => id is { } g && _vocab.TryGetValue(g, out var i) ? i : 0;

        private static int TierIndex(string? tier) => tier is null ? 0 : Array.IndexOf(RunData.TierOrder, tier) + 1;

        /// <summary>A card's numbers at a tier: GameData lists each tier's changed attributes,
        /// so the value is the last one listed at or below the tier.</summary>
        internal float[] Features(RunData.CardMeta card, string tier) => _features.GetOrAdd((card.Id, tier), _ =>
        {
            var f = new float[F];
            f[0] = card.Cells / 3f;
            f[1] = TierIndex(tier) / 5f;
            f[2] = card.Type == "Item" ? 1 : 0;
            f[3] = card.Type == "Skill" ? 1 : 0;
            var upTo = Array.IndexOf(RunData.TierOrder, tier);
            for (var a = 0; a < FeatureAttributes.Length; a++)
            {
                double value = 0;
                for (var t = 0; t <= upTo && t < RunData.TierOrder.Length; t++)
                    if (J.At(card.TierData, RunData.TierOrder[t], "Attributes", FeatureAttributes[a]) is { } v)
                        value = (double)v;
                f[4 + a] = (float)(value / FeatureScale[a]);
            }
            return f;
        });

        /// <summary>A held card's numbers: its own cells (a Tiny card takes one size less).</summary>
        private float[] HeldFeatures(Held h)
        {
            var f = Features(h.Card, h.Tier);
            if (!h.IsTiny) return f;
            f = (float[])f.Clone();
            f[0] = h.Cells / 3f;
            return f;
        }

        /// <summary>The entity index Write gives the card being sold (Decision.Sold: board first, then stash, ten
        /// each), -1 if none or not among the entities.</summary>
        public int SoldEntity(RunObservation o, Decision? decision)
        {
            if (decision?.Sold is not { } sold) return -1;
            var board = o.Board.Take(10).ToList();
            var at = board.FindIndex(h => ReferenceEquals(h, sold));
            if (at >= 0) return at;
            at = o.Stash.Take(10).ToList().FindIndex(h => ReferenceEquals(h, sold));
            return at >= 0 && board.Count + at < E ? board.Count + at : -1;
        }

        /// <summary>The entity index Write gives each option in Decision.Targets (board first, then stash), -1 otherwise.</summary>
        public sbyte[] TargetEntities(RunObservation o, Decision? decision)
        {
            var map = new sbyte[O];
            Array.Fill(map, (sbyte)-1);
            if (decision?.Targets is not { } targets || targets.Count == 0) return map;
            var board = o.Board.Take(10).ToList();
            var stash = o.Stash.Take(10).ToList();
            var n = Math.Min(O, targets.Count);
            for (var i = 0; i < n; i++)
            {
                var t = targets[i];
                var at = board.FindIndex(h => ReferenceEquals(h, t));
                if (at < 0)
                {
                    var s = stash.FindIndex(h => ReferenceEquals(h, t));
                    if (s >= 0 && board.Count + s < E) at = board.Count + s;
                }
                map[i] = at >= 0 ? (sbyte)at : (sbyte)-1;
            }
            return map;
        }

        public void Write(BinaryWriter w, RunObservation o, Decision? decision, float reward, bool done,
                          (int Wins, int Losses, int Days) totals = default, List<(Held Held, int Socket)>? placement = null)
        {
            var global = new float[G];
            global[0] = o.Day / 20f; global[1] = o.Hour / 6f; global[2] = o.Gold / 50f; global[3] = o.Level / 10f;
            global[4] = o.Xp / 8f; global[5] = o.Income / 20f; global[6] = o.HealthMax / 3000f; global[7] = o.Prestige / 20f;
            global[8] = o.Wins / 10f; global[9] = o.Losses / 10f;
            global[10] = o.Board.Sum(h => h.Cells) / 10f;
            global[11] = Math.Min(10, 2 + 2 * o.Level) / 10f;
            if (_heroIndex >= 0) global[12 + _heroIndex] = 1;
            // Decision kinds one-hot in 20..27; "target" (F3) in 29, past Phi's 28.
            if (decision is not null && Array.IndexOf(DecisionKinds, decision.Kind) is var k and >= 0) global[k < 8 ? 20 + k : 21 + k] = 1;
            if (Phi) global[28] = (float)o.Potential;
            if (Fates && o.FatesUsed) global[30] = 1;
            foreach (var x in global) w.Write(x);

            // Entities: board items, skills, socket effects, stash items.
            var entities = new List<(int Card, int Tier, int Type, float[] Feat)>();
            var positions = new List<int>();
            var held = new List<Held>();  // the held cards behind the first entities (ent_x)
            foreach (var h in o.Board.Take(10))
            {
                entities.Add((Index(h.Card.Id), TierIndex(h.Tier), 1, HeldFeatures(h)));
                held.Add(h);
                var at = placement?.FindIndex(p => ReferenceEquals(p.Held, h)) ?? -1;
                positions.Add(at >= 0 ? placement![at].Socket + 1 : 0);
            }
            foreach (var h in o.Stash.Take(10)) { entities.Add((Index(h.Card.Id), TierIndex(h.Tier), 4, HeldFeatures(h))); held.Add(h); }
            foreach (var h in o.Skills.Take(12)) { entities.Add((Index(h.Card.Id), TierIndex(h.Tier), 2, Features(h.Card, h.Tier))); held.Add(h); }
            while (positions.Count < entities.Count) positions.Add(0);
            foreach (var (socket, card, tier) in o.Sockets.Take(E - entities.Count))
            {
                entities.Add((Index(card.Id), TierIndex(tier), 3, Features(card, tier)));
                positions.Add(socket + 1);
            }
            // The shop window: offers too dear to buy now (shop decisions only), after everything held.
            var window = new List<(Held Held, int ShortBy)>();
            foreach (var offer in (o.Window ?? new List<Offer>()).Take(E - entities.Count))
            {
                entities.Add((Index(offer.Card.Id), TierIndex(offer.Tier), 5, Features(offer.Card, offer.Tier)));
                positions.Add(0);
                window.Add((new Held { Card = offer.Card, Tier = offer.Tier, Enchantment = offer.Enchantment }, offer.Price - o.Gold));
            }
            for (var i = 0; i < E; i++) w.Write(i < entities.Count ? entities[i].Card : 0);
            for (var i = 0; i < E; i++) w.Write(i < entities.Count ? entities[i].Tier : 0);
            for (var i = 0; i < E; i++) w.Write(i < entities.Count ? entities[i].Type : 0);
            for (var i = 0; i < E; i++)
                for (var j = 0; j < F; j++) w.Write(i < entities.Count ? entities[i].Feat[j] : 0f);

            // Options. More than O (rare: a long shelf) keeps the first O-1 and the last (pass/reroll).
            var options = decision?.Options ?? new List<DecisionOption>();
            if (options.Count > O) options = options.Take(O - 1).Append(options[^1]).ToList();
            var cards = options.Select(op => op.Card is { } id && _data.Cards.TryGetValue(id, out var meta) ? meta : null).ToList();
            for (var i = 0; i < O; i++) w.Write(i < options.Count ? Math.Max(0, Array.IndexOf(OptionKinds, options[i].Kind)) : 0);
            for (var i = 0; i < O; i++) w.Write(i < options.Count ? Index(options[i].Card) : 0);
            for (var i = 0; i < O; i++) w.Write(i < options.Count ? Index(options[i].Encounter) : 0);
            for (var i = 0; i < O; i++) w.Write(i < options.Count ? TierIndex(options[i].Tier) : 0);
            for (var i = 0; i < O; i++) w.Write(i < options.Count ? options[i].Price / 20f : 0f);
            for (var i = 0; i < O; i++)
            {
                var feat = i < options.Count && cards[i] is { } meta ? Features(meta, options[i].Tier ?? meta.StartingTier) : null;
                for (var j = 0; j < F; j++) w.Write(feat?[j] ?? 0f);
            }
            for (var i = 0; i < O; i++) w.Write((byte)(i < options.Count ? 1 : 0));
            w.Write(reward);
            w.Write((byte)(done ? 1 : 0));
            w.Write(totals.Wins);
            w.Write(totals.Losses);
            w.Write(totals.Days);
            if (Positions)
                for (var i = 0; i < E; i++) w.Write(i < positions.Count ? positions[i] : 0);
            if (Extras)
            {
                var first = entities.Count - window.Count;  // held covers board, stash, skills; sockets get zeros
                for (var i = 0; i < E; i++)
                    foreach (var x in i >= first && i < entities.Count ? Extra(window[i - first].Held, window[i - first].ShortBy)
                                 : Extra(i < held.Count ? held[i] : null, null, o)) w.Write(x);
                for (var i = 0; i < O; i++)
                {
                    var at = i < options.Count && options[i].Enchantment is { } e ? Array.IndexOf(Enchantments, e) : -1;
                    for (var j = 0; j < XO; j++) w.Write(j == at ? 1f : 0f);
                }
            }
            if (Pools is not null)
                for (var i = 0; i < O; i++)
                {
                    var op = i < options.Count ? options[i] : null;
                    var source = op is null ? null : PoolKinds.Contains(op.Kind) ? op.Encounter : op.Kind == "reroll" ? decision!.Source : null;
                    var pool = source is { } id ? Pools.For(id, o) : null;
                    for (var j = 0; j < EncounterPools.PL; j++) w.Write(pool?[j] ?? 0f);
                }
            if (Pools is not null)
            {
                var tops = new List<(RunData.CardMeta Card, string Tier, float Share)>[O];
                for (var i = 0; i < O; i++)
                {
                    var op = i < options.Count ? options[i] : null;
                    var source = op is null ? null : PoolKinds.Contains(op.Kind) ? op.Encounter : op.Kind == "reroll" ? decision!.Source : null;
                    tops[i] = source is { } id ? Pools.Top(id, o, PoolCards) : new();
                }
                for (var i = 0; i < O; i++)
                    for (var j = 0; j < PoolCards; j++) w.Write(j < tops[i].Count ? Index(tops[i][j].Card.Id) : 0);
                for (var i = 0; i < O; i++)
                    for (var j = 0; j < PoolCards; j++) w.Write(j < tops[i].Count ? TierIndex(tops[i][j].Tier) : 0);
                for (var i = 0; i < O; i++)
                    for (var j = 0; j < PoolCards; j++) w.Write(j < tops[i].Count ? tops[i][j].Share : 0f);
            }
        }
    }
}
