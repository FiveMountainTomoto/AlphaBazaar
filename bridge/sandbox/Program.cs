using System.IO.Compression;
using System.Reflection;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Interfaces;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Cards.Skill;
using BazaarGameShared.Domain.Cards.Socket;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Serialization;
using BazaarSandbox.Analysis;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox;

public static class Program
{
    private const string DefaultClusters =
        "current_bazaar_research/bpp/archetype_clusters_2026-08-11_to_2026-08-17.json";

    /// <summary>
    /// Finds a file that lives in the repository rather than next to the binary.
    /// The default cluster path is repo-relative, so running from the sandbox
    /// directory instead of the repository root used to fail with "no cluster
    /// file" -- which looked like the file was missing rather than like the
    /// working directory being wrong.
    /// </summary>
    private static string RepoPath(string relative)
    {
        if (File.Exists(relative)) return relative;

        var directory = AppContext.BaseDirectory;
        for (var up = 0; up < 8 && directory is not null; up++)
        {
            var candidate = Path.Combine(directory, relative);
            if (File.Exists(candidate)) return candidate;
            directory = Directory.GetParent(directory)?.FullName;
        }
        return relative;
    }

    /// <summary>
    /// Skills attached to every simulated lineup, from --skills. Null means the
    /// BPP default: no skills at all, because the dataset does not record them.
    /// </summary>
    private static string? ActiveSkillSpec;

    private static readonly string DefaultDb = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "Tempo Storm", "The Bazaar", "prod", "cache", "GameData.db.zip");

    /// <summary>
    /// Off the Windows machine there is no game cache. The GameData snapshots live under
    /// current_bazaar_research/.cache/&lt;folder&gt;/GameData.db (downloaded from the same public
    /// address the client uses, or copied from the client's cache; never committed), and two are
    /// named here, never "the newest one": a snapshot dropped into .cache changes nothing until
    /// this line names it.
    ///   RulesData: what the rules run on (cards, encounters, monsters, prices: everything the
    ///     simulator computes). The live Season 20 data of 2026-11-20 (etag 2b4a742a, md5 58aeb2e1).
    ///   VocabData: what the RL vocabulary is numbered from (EnvServer.Vocabulary: every card and
    ///     monster id, sorted, from 1). The same data: Season 20 policies are trained anew, so the
    ///     vocabulary is rebuilt and checkpoints of the 19.2 / 10-23 vocabulary do not load.
    /// --db and --vocab-db replace them.
    /// </summary>
    internal const string RulesData = "gamedata_2026-11-20", VocabData = "gamedata_2026-11-20";

    /// <summary>The ghost cards' run gains (RunSim.GhostGains: .cache/&lt;folder&gt;/gains.json, built by
    /// tools/run_sim/ghost_gains.py). --ghost-gains PATH replaces it, --ghost-gains none leaves the ghosts
    /// bare (as before 2026-10-26, and for capturing the simulator's own boards).</summary>
    internal const string GhostGainsData = "ghost_gains_2026-10-26";

    /// <summary>.cache/&lt;folder&gt;/&lt;file&gt; in the nearest folder above the binary that has it.</summary>
    internal static string? CacheFile(string folder, string file)
    {
        var directory = AppContext.BaseDirectory;
        for (var up = 0; up < 10 && directory is not null; up++)
        {
            var path = Path.Combine(directory, ".cache", folder, file);
            if (File.Exists(path)) return path;
            directory = Directory.GetParent(directory)?.FullName;
        }
        return null;
    }

    /// <summary>.cache/&lt;folder&gt;/GameData.db in the nearest folder above the binary that has it.</summary>
    internal static string? CacheDb(string folder)
    {
        var directory = AppContext.BaseDirectory;
        for (var up = 0; up < 10 && directory is not null; up++)
        {
            var path = Path.Combine(directory, ".cache", folder, "GameData.db");
            if (File.Exists(path)) return path;
            directory = Directory.GetParent(directory)?.FullName;
        }
        return null;
    }

    public static int Main(string[] args)
    {
        var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "help";
        if (command == "replay-bridge-self-test")
            return ReplayBridgeAdapter.RunSelfTest();

        var dbPath = ArgValue(args, "--db") ?? (File.Exists(DefaultDb) ? DefaultDb : CacheDb(RulesData))
                     ?? throw new FileNotFoundException($"no .cache/{RulesData}/GameData.db above {AppContext.BaseDirectory} (or pass --db)");
        if (ArgValue(args, "--vocab-db") is { } vocabDb) RunSim.EnvServer.VocabDb = vocabDb;
        // Not found: said on stderr and the ghosts stay bare (the live bridge's copy has no .cache of its own).
        var ghostGains = ArgValue(args, "--ghost-gains");
        if (ghostGains != "none" && (ghostGains ?? CacheFile(GhostGainsData, "gains.json")) is { } gainsPath)
            RunSim.GhostPool.GainsTable = RunSim.GhostGains.Load(gainsPath);
        else if (ghostGains != "none")
            Console.Error.WriteLine($"no .cache/{GhostGainsData}/gains.json above {AppContext.BaseDirectory}: ghost cards carry no run gains");

        var repo = CardRepository.Load(dbPath);
        Console.WriteLine($"loaded {repo.Items.Count} items, {repo.Skills.Count} skills, "
                          + $"{repo.SocketEffects.Count} socket effects, "
                          + $"{repo.Monsters.Count} monsters from "
                          + $"{Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(dbPath)))}/{Path.GetFileName(dbPath)}");

        return command switch
        {
            "run" => RunSim.RunCommand.Execute(repo, dbPath, args),
            "offer-sim" => RunSim.RunCommand.OfferSim(repo, dbPath, args),
            "ghost-check" => RunSim.RunCommand.GhostCheck(repo, args),
            "real-fight" => RunSim.RealFight.Execute(repo, args),
            "param-coverage" => args.Contains("--self-test") ? ParameterCoverage.SelfTest(repo) : ParameterCoverage.Execute(repo),
            "run-trigger" => RunSim.RealFight.RunTrigger(repo, args),
            "bench" => RunSim.RealFight.Bench(repo, args),
            "place-check" => RunSim.PlacementCheck.Execute(repo, args),
            "place-label" => RunSim.PlacementLabel.Execute(repo, args),
            "place-data" => RunSim.PlacementData.Generate(repo, args),
            "place-score" => RunSim.PlacementData.Score(repo, args),
            "place-rank" => RunSim.PlacementData.Rank(repo, args),
            "place-gains-check" => RunSim.PlacementGains.Check(repo, args),
            "place-run" => RunSim.PlacementRunCommand.Execute(repo, dbPath, args),
            "env-server" => RunSim.EnvServer.Execute(repo, dbPath, args),
            "play" => RunSim.PlayServer.Execute(repo, dbPath, args),
            "record-bot" => RunSim.EnvServer.RecordBot(repo, dbPath, args),
            "offer-audit" => RunSim.EnvServer.OfferAudit(repo, dbPath, args),
            "rules-coverage" => RulesCoverage.Execute(repo, args),
            "s20-check" => RunSim.RunSimulator.Season20SelfTest(repo, dbPath),
            "pool-gains" => RunSim.PoolGains.Execute(repo, args),
            "pool-check" => RunSim.PoolCheck.Execute(repo, args),
            "rate-ghosts" => RunSim.RateGhosts.Execute(repo, args),
            "placement-probe" => RunSim.PlacementProbe.Execute(repo, args),
            "placement-arena" => RunSim.PlacementArena.Execute(repo, dbPath, args),
            "record-placement" => RunSim.PlacementArena.Record(repo, dbPath, args),
            "shop-pool" => RunSim.ShopPool.Execute(dbPath, args),
            "monster" => RunMonster(repo, args),
            "monsters" => ListMonsters(repo, args),
            "sweep" => Sweep(repo, args),
            "arena" => Arena(repo, args),
            "sandstorm" => Sandstorm(args),
            "bpp" => Bpp(repo, args),
            "lineup-analysis" => LineupAnalyzer.Run(repo, args),
            "replay-audit" => ReplayAuditor.Run(repo, args),
            "tournament" => Tournament(repo, args),
            "skills" => ListSkills(repo, args),
            "skill-audit" => SkillAudit(repo, args),
            "lab" => RunLab(repo, args),
            _ => Help(),
        };
    }

    private static int Help()
    {
        Console.WriteLine("""
            usage:
              monsters  [--day N]              list NPC boards
              skills    [--hero Dooley]        list skills, to get their names
              s20-check                        self-test of the Season 20 rules
              rules-coverage [--ghosts PATH]   list triggers, actions, conditions... on cards
                                               that can appear and that nothing publishes or reads
              pool-check --ghosts PATH         fight a pool's boards and compare their cards'
                                               start-of-fight attributes with the live ones
              param-coverage                   audit Duration and *Targets parameter consumers
              skill-audit                      attach every skill to real boards
                                               one at a time and report how many
                                               the engine actually runs
              monster   --name "Mr. Moo"       simulate one NPC board against a
                                               same-day reference opponent
              sweep                            run every NPC board and report the
                                               per-day output curve plus coverage
              arena                            test room: put your own board on the
                                               table and fight anything
              sandstorm                        dump the sandstorm schedule alone,
                                               on an empty table
              bpp                              run the BazaarPlusPlus endgame
                                               archetypes, with and without their
                                               enchantments
              lineup-analysis                  analyze one BPP representative with
                                               curves, card ablation, causal links
                                               and a two-card synergy matrix
              replay-audit                     compare saved real BPP combat replays
                                               with this simulator across common seeds
              replay-bridge-self-test           validate the version-isolated bridge
                                               comparator without loading GameData
              tournament                       play every lineup against a sample
                                               of the others and report win rate,
                                               which sees the boards DPS cannot
              lab       [--port 8848]          serve the editable UI: build both
                                               boards, tune any attribute on any
                                               card, run it, watch the replay

            tournament options:
              --top N              clusters per hero (default 5)
              --opponents N        sampled opponents per lineup (default 10)
              --hero NAME          restrict to one hero
              --hp N               health on both sides (default 3675)
              --samples N          seeds per fight (default 5)
              --curve              per-5s damage / shield / regen curves vs a dummy

            bpp options:
              --clusters PATH      cluster json (defaults to the checked-in file)
              --top N              clusters per hero, by prevalence (default 5)
              --hero NAME          restrict to one hero
              --hp N               reference opponent health (default 3675)
              --samples N          crit is a dice roll, so a board is measured
                                   over N seeds and the median is reported
                                   (default 5; use 1 for a single fixed run)
              --no-crit            turn crit off, to isolate its contribution
              --no-tempo           stop charging ability costs, i.e. go back to
                                   firing every paid ability for free
              --skills "SPEC"      attach skills to every lineup, e.g.
                                   "Karnok's Rage@Diamond". BPP does not record
                                   skills, so anything here is an assumption
              --curve              print the per-10s cumulative output curve
              --detail             print each board, its ledger and its coverage
              --per-enchant        isolate each enchantment type: rerun every
                                   board with only that type kept
              --vs "Mr. Moo"       fight a real NPC board instead of an inert
                                   dummy; control archetypes (slow/freeze) do
                                   nothing measurable against an empty board

            lineup-analysis options:
              --clusters PATH      version-matched BPP cluster json (required)
              --hero NAME          hero to analyze (default Dooley)
              --rank N             prevalence rank inside that hero (default 1)
              --samples N          common random seeds for all ablations (default 9)
              --seconds N          fixed measurement horizon (default 20)
              --defense-weight N   shield/heal/regen weight in score (default 0.5)
              --html PATH          standalone interactive report (required)
              --json PATH          optionally save the report payload too

            replay-audit options:
              --bpp-root PATH      BazaarPlusPlusV5 data directory (defaults to
                                   the local Steam installation)
              --samples N          simulator seeds per real battle (default 9)
              --bridge PATH        compare each matching battle with a
                                   replay-bridge/v1 file
              --bridge-only        audit only battleIds frozen in --bridge
              --json PATH          optionally save the audit payload

            arena options:
              --player "SPEC"      your board, see BOARD SPEC below
              --player-skills "SPEC"    your skills, same syntax minus enchantment
              --opponent-skills "SPEC"  their skills
              --opponent "SPEC"    the other board (empty if omitted)
              --vs "Mr. Moo"       use an NPC board as the opponent instead
              --hp N               your health (default 3500)
              --opponent-hp N      their health (defaults to --hp)
              --day N              run day, drives day-scaling references
              --trace              print the per-second health trace
              --storm [N]          print the first N sandstorm strikes (default 20)
              --html PATH          write a self-contained visual replay: both
                                   boards, health and shield bars, cooldowns,
                                   floating damage numbers, and a scrubbable
                                   timeline. Open the file in any browser.
              --art DIR            where the extracted card art lives; by
                                   default sandbox/art, produced by
                                   tools/extract_art.py

            skill-audit options:
              --boards N           how many probe boards, one per hero (default 6)
              --list-inert         print the skills that changed nothing

            sandstorm options:
              --hp N               health on both sides (default 1000000, which
                                   survives to the 120s cap; use 310 to replay
                                   the 2026-08-20 empty-board recording)
              --strikes N          how many strikes to print (default 20)

            BOARD SPEC: comma-separated "Name@Tier+Enchantment{Attr=Value}";
            tier, enchantment and the override block are all optional, and the
            name is matched case-insensitively and by unique substring.
              --player "Bar Tools@Diamond, Powder Keg@Gold+Toxic"

            The {} block tunes resolved attributes, for testing a board the data
            does not ship. Names are the game's own attribute names, plus
            "cd"/"cooldown" as aliases for CooldownMax; separate several with ;
            Cooldowns are milliseconds.

              Attr=N    replace the printed value
              Attr+=N   add to it -- this is the one that composes with derived
                        values, because an ability written as "damage equal to
                        this item's Shield" reads the tuned Shield

              --player "Pet Rock{cd=2000}, Powder Keg{DamageAmount+=50}"

            The board dump prints "cd=6000->8000ms" when something moved the
            cooldown at runtime, e.g. an Atomic Clock on the other side.

            options:
              --db PATH            override the GameData database
              --burn-decay flat    use the wiki's -1 per tick instead of 3%
            """);
        return 0;
    }

    /// <summary>
    /// Development entries that ship in the monster table alongside the real
    /// NPCs. "[Community Team] Training Dummy" carries five Katanas dealing 88888
    /// each; left in, it owns the output leaderboard outright and drags the day-1
    /// medians with it.
    ///
    /// Matched by name rather than by prefix on purpose: "[Jungle Expedition]"
    /// and "[Crash Site Expedition]" are bracketed too and are real content, and
    /// "Test Subject Alpha (Monster)" is named after an actual card.
    /// </summary>
    private static bool IsDevBoard(string name)
        => name.StartsWith("[Community Team]", StringComparison.Ordinal)
           || name.StartsWith("[DEBUG]", StringComparison.Ordinal)
           || name.StartsWith("[MONSTER LOADOUT TEMPLATE]", StringComparison.Ordinal)
           || name is "QA Test Monster" or "QA Test Radiant (Greg)"
                   or "Art Test Monster" or "Skill Board Test Monster";

    private static int ListMonsters(CardRepository repo, string[] args)
    {
        var dayFilter = ArgValue(args, "--day");
        foreach (var monster in repo.Monsters
                     .Where(m => dayFilter is null || m.Day.ToString() == dayFilter)
                     .OrderBy(m => m.Day).ThenBy(m => m.Name))
            Console.WriteLine($"  day {monster.Day,2}  hp {monster.Health,6}  "
                              + $"{monster.Name,-28} {monster.Board.Count} items");
        return 0;
    }

    private static int RunMonster(CardRepository repo, string[] args)
    {
        var name = ArgValue(args, "--name");
        var monster = repo.Monsters.FirstOrDefault(m =>
            string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (monster is null)
        {
            Console.Error.WriteLine($"no monster named {name}");
            return 1;
        }

        var rules = RulesFrom(args);
        var run = new RunContext { Day = (uint)Math.Max(1, monster.Day) };

        var dummy = ReferenceOpponent(monster.Health);
        var npc = BuildCombatant(repo, monster, ECombatantId.Opponent);

        run.Player = dummy;
        run.Opponent = npc;

        var engine = new CombatEngine(run, rules);
        var result = engine.Run();

        Console.WriteLine($"\n=== {monster.Name} (day {monster.Day}, hp {monster.Health}) ===");
        Console.WriteLine($"rules: {rules.Describe()}");
        Console.WriteLine($"board:");
        foreach (var card in npc.BoardCards)
            Console.WriteLine($"  slot {(int)card.LeftSocketId!,2}  {card}"
                              + (card.Enchantment is { } e ? $" ({e})" : "")
                              + (card.IsPassive ? "  [passive]" : CooldownText(card)
                              + $" fired={card.FireCount}"
                              + $" dmg={card.GetAttributeValue(ECardAttributeType.DamageAmount)}"));

        var damageWindow = Math.Max(1, result.ElapsedMs) / 1000f;
        Console.WriteLine($"{Environment.NewLine}result: {result.Winner} ({result.EndReason}) "
                          + $"at {result.ElapsedMs / 1000f:F1}s"
                          + (result.ReachedSandstorm ? " (sandstorm reached)" : ""));
        var total = CombatEngine.Offense(result.OpponentOutput);
        Console.WriteLine($"\noutput over {damageWindow:F1}s before sandstorm:");
        foreach (var (key, value) in result.OpponentOutput.OrderByDescending(k => k.Value))
            Console.WriteLine($"  {key,-12} {value,8}  ({value / damageWindow,7:F1}/s)");
        Console.WriteLine($"  {"TOTAL DPS",-12} {total,8}  ({total / damageWindow,7:F1}/s)");

        Console.WriteLine();
        Console.WriteLine(result.Coverage.Report());
        return 0;
    }

    /// <summary>
    /// Runs every NPC board against a same-day reference opponent and reports the
    /// output curve per day, plus the aggregate coverage. A day row whose
    /// coverage is not clean is a lower bound, not a measurement.
    /// </summary>
    private static int Sweep(CardRepository repo, string[] args)
    {
        var rules = RulesFrom(args);
        var aggregate = new Coverage();
        var rows = new List<(int Day, string Name, int Hp, float Dps, float Ttk, bool Clean)>();

        var skipped = repo.Monsters.Count(m => m.Day is >= 1 and <= 13 && IsDevBoard(m.Name));
        foreach (var monster in repo.Monsters.Where(m => m.Day is >= 1 and <= 13
                                                         && !IsDevBoard(m.Name)))
        {
            var run = new RunContext { Day = (uint)Math.Max(1, monster.Day) };
            run.Player = ReferenceOpponent(monster.Health);
            run.Opponent = BuildCombatant(repo, monster, ECombatantId.Opponent);

            var result = new CombatEngine(run, rules).Run();
            aggregate.MergeFrom(result.Coverage);

            var window = Math.Max(1, result.ElapsedMs) / 1000f;
            var total = CombatEngine.Offense(result.OpponentOutput);
            // Time-to-kill against a same-day opponent is the calibration check:
            // it should land inside the 120s window and mostly near the sandstorm.
            var ttk = result.Winner == monster.Name ? window : float.NaN;
            rows.Add((monster.Day, monster.Name, monster.Health, total / window, ttk,
                      result.Coverage.IsClean));
        }

        Console.WriteLine($"\nrules: {rules.Describe()}");
        Console.WriteLine($"\n{"Day",4} {"n",3} {"medHP",7} {"medDPS",8} {"medTTK",8} "
                          + $"{"killed",7} {"clean",8}");
        foreach (var group in rows.GroupBy(r => r.Day).OrderBy(g => g.Key))
        {
            var dps = group.Select(r => r.Dps).OrderBy(x => x).ToList();
            var hp = group.Select(r => r.Hp).OrderBy(x => x).ToList();
            var clean = group.Count(r => r.Clean);
            var kills = group.Where(r => !float.IsNaN(r.Ttk)).Select(r => r.Ttk)
                             .OrderBy(x => x).ToList();
            var ttk = kills.Count > 0 ? $"{kills[kills.Count / 2]:F1}s" : "-";
            Console.WriteLine($"{group.Key,4} {group.Count(),3} {hp[hp.Count / 2],7} "
                              + $"{dps[dps.Count / 2],8:F1} {ttk,8} "
                              + $"{kills.Count + "/" + group.Count(),7} "
                              + $"{clean + "/" + group.Count(),8}");
        }

        // 中位数会把同日的离散度完全藏起来，而那个离散度本身就是设计信息。
        if (args.Contains("--per-board"))
        {
            Console.WriteLine("PERBOARD day,name,hp,dps,ttk,clean");
            foreach (var r in rows.OrderBy(r => r.Day).ThenByDescending(r => r.Dps))
                Console.WriteLine("PERBOARD " + r.Day + ",\"" + r.Name + "\","
                                  + r.Hp + "," + r.Dps.ToString("F2") + ","
                                  + (float.IsNaN(r.Ttk) ? "" : r.Ttk.ToString("F2"))
                                  + "," + (r.Clean ? 1 : 0));
        }

        if (skipped > 0)
            Console.WriteLine($"\n{skipped} development board(s) excluded");

        Console.WriteLine($"\ntop boards by output:");
        foreach (var row in rows.OrderByDescending(r => r.Dps).Take(10))
            Console.WriteLine($"  day {row.Day,2}  {row.Dps,8:F1}/s  {row.Name}"
                              + (row.Clean ? "" : "   [INCOMPLETE]"));

        Console.WriteLine();
        Console.WriteLine(aggregate.Report());
        return 0;
    }


    /// <summary>
    /// The test room. Everything else in this tool measures boards that already
    /// exist in the database; this builds one from a string so a hypothesis can be
    /// tried directly. The opponent may be another hand-built board, a named NPC,
    /// or nothing at all -- an empty table is the cleanest sandstorm probe there
    /// is, which is exactly how the live footage was read.
    ///
    /// Skills are not simulated: the engine only ticks board cards, so a spec that
    /// depends on a hero skill will under-report rather than fail.
    /// </summary>
    private static int Arena(CardRepository repo, string[] args)
    {
        var rules = RulesFrom(args);
        var hp = int.TryParse(ArgValue(args, "--hp"), out var h) ? h : 3500;
        var day = uint.TryParse(ArgValue(args, "--day"), out var d) ? d : 10u;

        var player = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "player",
            HealthMax = hp,
            Health = hp,
        };
        if (ArgValue(args, "--player") is { } playerSpec && !Fill(repo, player, playerSpec))
            return 1;
        if (ArgValue(args, "--player-skills") is { } playerSkills
            && !FillSkills(repo, player, playerSkills))
            return 1;

        Combatant opponent;
        var npcName = ArgValue(args, "--vs");
        if (npcName is not null)
        {
            var monster = repo.Monsters.FirstOrDefault(m =>
                string.Equals(m.Name, npcName, StringComparison.OrdinalIgnoreCase));
            if (monster is null)
            {
                Console.Error.WriteLine($"no monster named {npcName}");
                return 1;
            }
            opponent = BuildCombatant(repo, monster, ECombatantId.Opponent);
            day = (uint)Math.Max(1, monster.Day);
        }
        else
        {
            var enemyHp = int.TryParse(ArgValue(args, "--opponent-hp"), out var eh) ? eh : hp;
            opponent = new Combatant
            {
                CombatantId = ECombatantId.Opponent,
                Label = "opponent",
                HealthMax = enemyHp,
                Health = enemyHp,
            };
            if (ArgValue(args, "--opponent") is { } enemySpec
                && !Fill(repo, opponent, enemySpec))
                return 1;
        }

        if (ArgValue(args, "--opponent-skills") is { } enemySkills
            && !FillSkills(repo, opponent, enemySkills))
            return 1;

        var run = new RunContext { Day = day, Player = player, Opponent = opponent };
        var result = new CombatEngine(run, rules).Run();

        if (ArgValue(args, "--html") is { } htmlPath)
            WriteReplay(htmlPath, result, rules, player, opponent, 12345, (int)day,
                        ArgValue(args, "--art"), LoadTranslations(repo.SourcePath, "zh-CN"));

        Console.WriteLine($"{Environment.NewLine}rules: {rules.Describe()}");
        Console.WriteLine($"{Environment.NewLine}=== day {day} ===");
        PrintBoard(player);
        PrintBoard(opponent);

        var window = Math.Max(1, result.ElapsedMs) / 1000f;
        Console.WriteLine($"{Environment.NewLine}result: {result.Winner} ({result.EndReason}) "
                          + $"at {result.ElapsedMs / 1000f:F1}s"
                          + (result.ReachedSandstorm
                              ? $" (sandstorm reached, {result.SandstormLog.Count} strikes)"
                              : ""));
        if (result.TempoSpent > 0 || result.TempoUnaffordable > 0)
            Console.WriteLine($"tempo: {result.TempoSpent} spent, "
                              + $"{result.TempoUnaffordable} abilities skipped as unaffordable"
                              + $"  (player pool {player.Tempo}, opponent pool {opponent.Tempo})");
        Console.WriteLine($"final hp: {player.Label} {player.Health}/{player.HealthMax}"
                          + $" (+{player.Shield} shield)   "
                          + $"{opponent.Label} {opponent.Health}/{opponent.HealthMax}"
                          + $" (+{opponent.Shield} shield)");

        PrintOutput(player.Label, result.PlayerOutput, window);
        PrintOutput(opponent.Label, result.OpponentOutput, window);

        if (args.Contains("--trace"))
        {
            Console.WriteLine($"{Environment.NewLine}{"t",6} {"player",8} {"pShield",8} "
                              + $"{"opponent",9} {"oShield",8}");
            foreach (var sample in result.Trace)
                Console.WriteLine($"{sample.Ms / 1000f,5:F0}s {sample.Player.Hp,8} "
                                  + $"{sample.Player.Shield,8} {sample.Opponent.Hp,9} "
                                  + $"{sample.Opponent.Shield,8}");
        }

        PrintSandstorm(result, args, rules);

        Console.WriteLine();
        Console.WriteLine(result.Coverage.Report());
        return 0;
    }

    /// <summary>
    /// Runs the sandstorm with nothing else on the table. Two empty boards mean
    /// every point of health lost is sandstorm damage, so the printed table is
    /// directly comparable to a frame-by-frame reading of a recording.
    /// </summary>
    private static int Sandstorm(string[] args)
    {
        var rules = RulesFrom(args);
        var hp = int.TryParse(ArgValue(args, "--hp"), out var h) ? h : 1_000_000;

        var run = new RunContext
        {
            Day = 10,
            Player = new Combatant
            {
                CombatantId = ECombatantId.Player,
                Label = "player",
                HealthMax = hp,
                Health = hp,
            },
            Opponent = new Combatant
            {
                CombatantId = ECombatantId.Opponent,
                Label = "opponent",
                HealthMax = hp,
                Health = hp,
            },
        };

        var result = new CombatEngine(run, rules).Run();
        Console.WriteLine($"{Environment.NewLine}rules: {rules.Describe()}");
        Console.WriteLine($"warning at {rules.SandstormWarningMs / 1000f:F0}s "
                          + $"(tick {rules.SandstormWarningMs / rules.FrameMs}), "
                          + $"first strike at {rules.SandstormDamageStartMs / 1000f:F0}s "
                          + $"(tick {rules.SandstormDamageStartMs / rules.FrameMs})");
        PrintSandstorm(result, args, rules, defaultRows: 20, always: true);

        var log = result.SandstormLog;
        if (log.Count > 0)
        {
            var last = log[^1];
            Console.WriteLine($"{Environment.NewLine}last strike: n={last.N} "
                              + $"at tick {last.Ms / rules.FrameMs} "
                              + $"({last.Ms / 1000f:F2}s) for {last.Damage}");
            Console.WriteLine($"cumulative: {log.Sum(x => (long)x.Damage)}");
            Console.WriteLine($"result: {result.Winner} ({result.EndReason}) "
                              + $"at {result.ElapsedMs / 1000f:F2}s, "
                              + $"hp {run.Player.Health} / {run.Opponent.Health}");
        }
        return 0;
    }

    private static void PrintSandstorm(CombatResult result, string[] args, CombatRules rules,
                                       int defaultRows = 20, bool always = false)
    {
        var index = Array.IndexOf(args, "--storm");
        if (!always && index < 0) return;

        var rows = defaultRows;
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var n))
            rows = n;
        if (int.TryParse(ArgValue(args, "--strikes"), out var strikes)) rows = strikes;

        if (result.SandstormLog.Count == 0)
        {
            Console.WriteLine($"{Environment.NewLine}no sandstorm strikes");
            return;
        }

        Console.WriteLine($"{Environment.NewLine}{"n",4} {"tick",6} {"time",8} {"dmg",5} "
                          + $"{"cumulative",11} {"gap",4} {"player",8} {"opponent",9}");
        var cumulative = 0L;
        var previous = 0;
        foreach (var strike in result.SandstormLog)
        {
            if (strike.N > rows) break;
            cumulative += strike.Damage;
            var gap = strike.N == 1 ? 0 : (strike.Ms - previous) / rules.FrameMs;
            Console.WriteLine($"{strike.N,4} {strike.Ms / rules.FrameMs,6} "
                              + $"{strike.Ms / 1000f,7:F2}s {strike.Damage,5} "
                              + $"{cumulative,11} {gap,4} "
                              + $"{strike.PlayerHp,8} {strike.OpponentHp,9}");
            previous = strike.Ms;
        }
    }

    private static void PrintBoard(Combatant side)
    {
        Console.WriteLine($"{side.Label} ({side.Health} hp):"
                          + (side.BoardCards.Any() ? "" : "  [empty board]"));
        foreach (var skill in side.Skills)
            Console.WriteLine($"  skill     {skill}");
        foreach (var card in side.BoardCards.OrderBy(c => (int)c.LeftSocketId!))
            Console.WriteLine($"  slot {(int)card.LeftSocketId!,2}  {card}"
                              + (card.Enchantment is { } e ? $" ({e})" : "")
                              + (card.IsPassive
                                  ? "  [passive]"
                                  : CooldownText(card)
                                    + $" fired={card.FireCount}"));
    }

    private static void PrintOutput(string label, Dictionary<string, long> output, float window)
    {
        if (output.Count == 0) return;
        var total = CombatEngine.Offense(output);
        Console.WriteLine($"{Environment.NewLine}{label} output over {window:F1}s:");
        foreach (var (key, value) in output.OrderByDescending(k => k.Value))
            Console.WriteLine($"  {key,-12} {value,8}  ({value / window,7:F1}/s)");
        Console.WriteLine($"  {"TOTAL DPS",-12} {total,8}  ({total / window,7:F1}/s)");
    }

    /// <summary>
    /// Answers "how much of the skill pool does this engine actually run?"
    ///
    /// Every skill is attached, one at a time, to a handful of real endgame
    /// boards. A skill that changes no ledger entry and no fight length on any of
    /// them is inert here -- either its mechanic is unimplemented (crit is the
    /// big one) or it needs state these probe boards do not produce. That is a
    /// measurement, not a proof of absence, so the probe boards are printed.
    /// </summary>
    private static int SkillAudit(CardRepository repo, string[] args)
    {
        var rules = RulesFrom(args);
        var path = ArgValue(args, "--clusters") ?? RepoPath(DefaultClusters);
        var boardCount = int.TryParse(ArgValue(args, "--boards"), out var b) ? b : 6;
        var hp = int.TryParse(ArgValue(args, "--hp"), out var h) ? h : 3675;

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"no cluster file at {path}");
            return 1;
        }

        // One top cluster per hero, so the probes span every archetype family.
        var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
        var probes = new List<(string Name, List<Newtonsoft.Json.Linq.JToken> Cards)>();
        foreach (var hero in root["heroes"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            if (probes.Count >= boardCount) break;
            var cluster = (hero["clusters"] ?? new Newtonsoft.Json.Linq.JArray()).FirstOrDefault();
            if (cluster is null) continue;
            probes.Add(((Str(hero["hero"]) ?? "?") + " #1",
                        (cluster["representative_cards"]
                         ?? (Newtonsoft.Json.Linq.JToken)new Newtonsoft.Json.Linq.JArray()).ToList()));
        }

        Console.WriteLine($"probe boards: {string.Join(", ", probes.Select(p => p.Name))}");
        Console.WriteLine($"reference opponent: {hp} hp, inert board");

        var baselines = probes.Select(p => Fingerprint(repo, rules, p.Cards, hp, null)).ToList();

        var live = new List<string>();
        var inert = new List<string>();
        foreach (var skill in repo.Skills.Values.OrderBy(k => k.InternalName))
        {
            var moved = false;
            for (var i = 0; i < probes.Count && !moved; i++)
                moved = Fingerprint(repo, rules, probes[i].Cards, hp, skill) != baselines[i];
            (moved ? live : inert).Add(skill.InternalName);
        }

        Console.WriteLine($"{Environment.NewLine}skills that changed at least one probe: "
                          + $"{live.Count} / {repo.Skills.Count} "
                          + $"({100.0 * live.Count / repo.Skills.Count:F0}%)");
        Console.WriteLine($"inert on every probe: {inert.Count}");

        if (args.Contains("--list-inert"))
            foreach (var name in inert)
                Console.WriteLine($"  {name}");
        return 0;
    }

    /// <summary>
    /// A fight reduced to one comparable string: the full ledger plus the length
    /// of the fight. The ledger includes shield, heal and regen on purpose here --
    /// a defensive skill is still a working skill even though it moves no DPS.
    /// </summary>
    private static string Fingerprint(CardRepository repo, CombatRules rules,
                                      List<Newtonsoft.Json.Linq.JToken> cards, int hp,
                                      TCardSkill? skill)
    {
        var board = new Combatant
        {
            CombatantId = ECombatantId.Opponent,
            Label = "probe",
            HealthMax = hp,
            Health = hp,
        };
        var placed = 0;
        foreach (var entry in cards)
        {
            if (Str(entry["id"]) is not { } id || !Guid.TryParse(id, out var guid)
                || !repo.Items.TryGetValue(guid, out var template)) continue;
            var tier = Enum.TryParse<ETier>(Str(entry["tier_name"]), out var t)
                ? t : LowestTier(template);
            EEnchantmentType? enchantment =
                Enum.TryParse<EEnchantmentType>(Str(entry["enchantment"]), out var e) ? e : null;
            var slot = (int?)entry["slot"] ?? placed;
            if (slot >= SocketedContainer.SocketCount) continue;
            board.HandInventory.AddItem(
                new CardInstance(template, tier, enchantment, (EContainerSocketId)slot)
                { Owner = board }, (EContainerSocketId)slot, true);
            placed++;
        }

        if (skill is not null)
            board.Skills.Add(new CardInstance(skill, LowestTier(skill), null,
                                              (EContainerSocketId)0) { Owner = board });

        var reference = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "reference",
            HealthMax = hp,
            Health = hp,
        };
        var run = new RunContext { Day = 13, Player = reference, Opponent = board };
        var result = new CombatEngine(run, rules).Run();

        return result.ElapsedMs + "|" + string.Join(",", result.OpponentOutput
            .OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value));
    }

    private static int ListSkills(CardRepository repo, string[] args)
    {
        var heroFilter = ArgValue(args, "--hero");
        foreach (var skill in repo.Skills.Values
                     .Where(k => heroFilter is null
                                 || k.Heroes.Any(h => h.ToString()
                                     .Contains(heroFilter, StringComparison.OrdinalIgnoreCase)))
                     .OrderBy(k => k.InternalName))
            Console.WriteLine($"  {skill.InternalName,-34} {skill.StartingTier,-10} "
                              + $"{string.Join("/", skill.Heroes)}");
        return 0;
    }

    /// <summary>
    /// Puts skills on a combatant. Skills have no cooldown and no enchantment;
    /// they contribute auras and trigger-driven abilities only, which is why they
    /// go into the skill list rather than onto the board.
    /// </summary>
    private static bool FillSkills(CardRepository repo, Combatant side, string spec)
    {
        var slot = 0;
        foreach (var raw in SplitSpec(spec))
        {
            var body = raw;
            if (!TakeOverrides(ref body, raw, out var overrides)) return false;

            var tier = ETier.Bronze;
            var explicitTier = false;
            var at = body.IndexOf('@');
            if (at >= 0)
            {
                var text = body[(at + 1)..].Trim();
                if (!Enum.TryParse(text, true, out tier))
                {
                    Console.Error.WriteLine($"unknown tier '{text}' in '{raw}'");
                    return false;
                }
                explicitTier = true;
                body = body[..at].Trim();
            }

            var matches = repo.Skills.Values
                .Where(k => string.Equals(k.InternalName, body, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
                matches = repo.Skills.Values
                    .Where(k => k.InternalName.Contains(body, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(k => k.InternalName.Length)
                    .ToList();
            if (matches.Count == 0)
            {
                Console.Error.WriteLine($"no skill matching '{body}'");
                return false;
            }

            var template = matches[0];
            if (!explicitTier) tier = LowestTier(template);
            // There is no skill section in the shipped enum, and skill auras are
            // declared ActiveIn HandOnly, so a skill reports itself as being in
            // hand. It never enters an Inventory, so no targeting query that walks
            // the board can pick it up as an item.
            var skill = new CardInstance(template, tier, null,
                                         (EContainerSocketId)slot, EInventorySection.Hand)
            {
                Owner = side,
            };
            Apply(skill, overrides);
            side.Skills.Add(skill);
            slot++;
        }
        return true;
    }

    /// <summary>
    /// Parses "Name@Tier+Enchantment, Name, ..." onto a board. Cards are laid out
    /// left to right and a Medium/Large card consumes its trailing sockets, so
    /// adjacency behaves the same as it does for a real hand.
    /// </summary>
    private static bool Fill(CardRepository repo, Combatant side, string spec)
    {
        var slot = 0;
        foreach (var raw in SplitSpec(spec))
        {
            var body = raw;
            if (!TakeOverrides(ref body, raw, out var overrides)) return false;

            EEnchantmentType? enchantment = null;
            var plus = body.IndexOf('+');
            if (plus >= 0)
            {
                var text = body[(plus + 1)..].Trim();
                if (!Enum.TryParse<EEnchantmentType>(text, true, out var parsed))
                {
                    Console.Error.WriteLine($"unknown enchantment '{text}' in '{raw}'");
                    return false;
                }
                enchantment = parsed;
                body = body[..plus].Trim();
            }

            var tier = ETier.Bronze;
            var explicitTier = false;
            var at = body.IndexOf('@');
            if (at >= 0)
            {
                var text = body[(at + 1)..].Trim();
                if (!Enum.TryParse(text, true, out tier))
                {
                    Console.Error.WriteLine($"unknown tier '{text}' in '{raw}'");
                    return false;
                }
                explicitTier = true;
                body = body[..at].Trim();
            }

            var template = Resolve(repo, body);
            if (template is null) return false;
            if (!explicitTier) tier = LowestTier(template);

            if (slot >= SocketedContainer.SocketCount)
            {
                Console.Error.WriteLine($"board is full, '{body}' does not fit");
                return false;
            }

            var card = new CardInstance(template, tier, enchantment, (EContainerSocketId)slot)
            {
                Owner = side,
            };
            Apply(card, overrides);
            side.HandInventory.AddItem(card, (EContainerSocketId)slot, true);
            slot += Math.Max(1, (int)template.Size);
        }
        return true;
    }

    // ---------------- lab ----------------

    /// <summary>
    /// The game ships each locale as its own SQLite file next to GameData, with a
    /// single hash -> text table. A card's display name is the translation of
    /// Localization.Title.Key, so this is all that is needed to run the UI in
    /// Chinese without touching the simulation, which stays keyed on InternalName.
    /// </summary>
    private static Dictionary<string, string> LoadTranslations(string dbPath, string locale)
    {
        var table = new Dictionary<string, string>();
        var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (directory is null) return table;

        var file = Path.Combine(directory, "translations", locale + ".bytes");
        if (!File.Exists(file)) return table;

        // Copied out because the game holds the original open while it is running.
        var working = Path.Combine(Path.GetTempPath(), $"bazaar_sandbox_{locale}.db");
        try
        {
            if (!File.Exists(working)
                || File.GetLastWriteTimeUtc(working) < File.GetLastWriteTimeUtc(file))
                File.Copy(file, working, overwrite: true);

            using var connection = new SqliteConnection($"Data Source={working};Mode=ReadOnly");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT hash, text FROM translation";
            using var reader = command.ExecuteReader();
            while (reader.Read()) table[reader.GetString(0)] = reader.GetString(1);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"could not read {locale} translations: {error.Message}");
        }
        return table;
    }


    /// <summary>
    /// Serves the editable UI. The catalog is built once up front because it is
    /// the same for every request; the fight is rebuilt from scratch each time,
    /// so nothing leaks between runs.
    /// </summary>
    private static int RunLab(CardRepository repo, string[] args)
    {
        var port = int.TryParse(ArgValue(args, "--port"), out var p) ? p : 8848;
        var art = ArtLibrary.Open(ArgValue(args, "--art"));
        if (art is null)
            Console.Error.WriteLine("no card art found; run tools/extract_art.py to add it");

        var chinese = LoadTranslations(repo.SourcePath, "zh-CN");
        Console.WriteLine($"{chinese.Count} zh-CN strings");

        return Lab.Serve(port, BuildCatalog(repo, art, chinese),
                         request => SimulateRequest(repo, request, art, chinese),
                         key => art?.Bytes(key));
    }

    /// <summary>
    /// Everything the palette and the tuner need. Attributes are sent per tier,
    /// not just for the lowest one: the tuner shows the printed value as the
    /// placeholder behind each box, and a stale placeholder is worse than none.
    /// </summary>
    private static JObject BuildCatalog(CardRepository repo, ArtLibrary? art,
                                        Dictionary<string, string> chinese)
    {
        JObject Describe(TCardBase template)
        {
            var tiers = new JArray();
            var attrs = new JObject();
            foreach (var tier in new[] { ETier.Bronze, ETier.Silver, ETier.Gold,
                                         ETier.Diamond, ETier.Legendary })
            {
                if (!((IHasTierData)template).Tiers.ContainsKey(tier)) continue;
                tiers.Add(tier.ToString());
                var resolved = new JObject();
                foreach (var (key, value) in TierResolver.Resolve(template, tier, null)
                                                         .OrderBy(k => k.Key.ToString()))
                    resolved[key.ToString()] = value;
                attrs[tier.ToString()] = resolved;
            }

            var lowest = LowestTier(template);
            var cooldown = TierResolver.Resolve(template, lowest, null)
                                       .GetValueOrDefault(ECardAttributeType.CooldownMax);
            var titleKey = template.Localization?.Title?.Key;
            var localised = titleKey is not null && chinese.TryGetValue(titleKey, out var zh)
                ? zh
                : null;

            return new JObject
            {
                ["name"] = template.InternalName,
                ["zh"] = localised,
                ["size"] = Math.Max(1, (int)template.Size),
                ["cd"] = cooldown,
                ["tiers"] = tiers,
                ["attrs"] = attrs,
                ["heroes"] = new JArray(template.Heroes.Where(h => h != EHero.Common)
                                                       .Select(h => h.ToString())),
                ["tags"] = new JArray(template.Tags.Select(t => t.ToString())),
                ["hidden"] = new JArray(template.HiddenTags.Select(t => t.ToString())),
                ["hasArt"] = art?.Card(template.InternalName) is not null,
            };
        }

        // Debug and placeholder entries would only clutter the palette.
        static bool Shippable(TCardBase template)
            => !template.InternalName.StartsWith("[")
               && !template.InternalName.Contains("DEBUG", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(template.InternalName, "Unused Card", StringComparison.OrdinalIgnoreCase);

        return new JObject
        {
            ["items"] = new JArray(repo.Items.Values.Where(Shippable)
                                                    .OrderBy(i => i.InternalName)
                                                    .Select(i => Describe(i))),
            ["skills"] = new JArray(repo.Skills.Values.Where(Shippable)
                                                      .OrderBy(s => s.InternalName)
                                                      .Select(s => Describe(s))),
            ["monsters"] = new JArray(repo.Monsters.OrderBy(m => m.Day).ThenBy(m => m.Name)
                                          .Select(m => new JObject
                                          {
                                              ["name"] = m.Name,
                                              ["day"] = m.Day,
                                          })),
            ["enchants"] = new JArray(Enum.GetNames<EEnchantmentType>()),
            ["tags"] = new JArray(Enum.GetNames<ECardTag>().OrderBy(n => n)),
            ["hiddenTags"] = new JArray(Enum.GetNames<EHiddenTag>().OrderBy(n => n)),
            ["sizes"] = new JArray("Small", "Medium", "Large"),
            ["attributes"] = new JArray(Enum.GetNames<ECardAttributeType>().OrderBy(n => n)),
            ["heroes"] = new JArray(Enum.GetNames<EHero>().Where(h => h != "Common")),
            ["artCount"] = art?.CardCount ?? 0,
        };
    }

    /// <summary>
    /// Builds both sides from the posted description and runs one fight. Bad
    /// input throws; the server turns that into a 4xx the page can display,
    /// which is better than silently simulating something the user did not ask for.
    /// </summary>
    private static JObject SimulateRequest(CardRepository repo, JObject request, ArtLibrary? art,
                                           Dictionary<string, string> chinese)
    {
        var rules = new CombatRules
        {
            BurnDecayIsPercent = (string?)request["burnDecay"] != "flat",
            CritEnabled = (bool?)request["crit"] ?? true,
            TempoEnabled = (bool?)request["tempo"] ?? true,
        };
        var seed = (int?)request["seed"] ?? 12345;
        var day = (uint)Math.Clamp((int?)request["day"] ?? 10, 1, 13);

        var posted = request["sides"] as JArray
            ?? throw new ArgumentException("request has no sides");

        var player = BuildSide(repo, posted.ElementAtOrDefault(0) as JObject,
                               ECombatantId.Player, "player");

        Combatant opponent;
        var enemy = posted.ElementAtOrDefault(1) as JObject;
        if ((string?)enemy?["vs"] is { Length: > 0 } npcName)
        {
            var monster = repo.Monsters.FirstOrDefault(m =>
                string.Equals(m.Name, npcName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"no monster named {npcName}");
            opponent = BuildCombatant(repo, monster, ECombatantId.Opponent);
            day = (uint)Math.Max(1, monster.Day);
        }
        else
        {
            opponent = BuildSide(repo, enemy, ECombatantId.Opponent, "opponent");
        }

        var run = new RunContext { Day = day, Player = player, Opponent = opponent };
        var result = new CombatEngine(run, rules, seed).Run();
        return BuildFight(result, rules, player, opponent, seed, (int)day, art, chinese);
    }

    private static Combatant BuildSide(CardRepository repo, JObject? posted,
                                       ECombatantId id, string label)
    {
        var hp = Math.Max(1, (int?)posted?["hp"] ?? 3500);
        var side = new Combatant
        {
            CombatantId = id,
            Label = label,
            HealthMax = hp,
            Health = hp,
        };
        if (posted is null) return side;

        var slot = 0;
        foreach (var entry in posted["cards"] as JArray ?? new JArray())
        {
            var card = BuildEntry(repo, (JObject)entry, skill: false, slot);
            if (slot >= SocketedContainer.SocketCount)
                throw new ArgumentException($"board is full, '{card.Name}' does not fit");
            card.Owner = side;
            side.HandInventory.AddItem(card, (EContainerSocketId)slot, true);
            slot += Math.Max(1, (int)card.Size);
        }

        var skillSlot = 0;
        foreach (var entry in posted["skills"] as JArray ?? new JArray())
        {
            var skill = BuildEntry(repo, (JObject)entry, skill: true, skillSlot++);
            skill.Owner = side;
            side.Skills.Add(skill);
        }
        return side;
    }

    private static CardInstance BuildEntry(CardRepository repo, JObject entry, bool skill, int slot)
    {
        var name = (string?)entry["name"] ?? throw new ArgumentException("card entry has no name");
        TCardBase template = skill
            ? repo.Skills.Values.FirstOrDefault(s =>
                  string.Equals(s.InternalName, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new ArgumentException($"no skill named {name}")
            : Resolve(repo, name) ?? throw new ArgumentException($"no card named {name}");

        var tier = Enum.TryParse<ETier>((string?)entry["tier"], true, out var parsedTier)
            && ((IHasTierData)template).Tiers.ContainsKey(parsedTier)
                ? parsedTier
                : LowestTier(template);

        EEnchantmentType? enchantment = null;
        if (!skill && (string?)entry["ench"] is { Length: > 0 } enchantName
            && Enum.TryParse<EEnchantmentType>(enchantName, true, out var parsedEnchant))
            enchantment = parsedEnchant;

        var card = new CardInstance(template, tier, enchantment, (EContainerSocketId)slot,
                                    EInventorySection.Hand);

        foreach (var (property, value) in (entry["set"] as JObject) ?? new JObject())
            if (ResolveAttribute(property) is { } type) card.Override(type, (int)value!);
        foreach (var (property, value) in (entry["add"] as JObject) ?? new JObject())
            if (ResolveAttribute(property) is { } type) card.Nudge(type, (int)value!);

        return card;
    }

    /// <summary>
    /// Card faces and hero portraits pulled out of the local game install by
    /// tools/extract_art.py. The directory is the user's own copy of the game's
    /// assets and is not in version control, so everything here degrades to a
    /// styled placeholder when it is absent.
    /// </summary>
    private sealed class ArtLibrary
    {
        private readonly string _root;
        private readonly JObject _index;

        private ArtLibrary(string root, JObject index) { _root = root; _index = index; }

        public static ArtLibrary? Open(string? overridePath)
        {
            foreach (var candidate in Candidates(overridePath))
            {
                var index = Path.Combine(candidate, "index.json");
                if (!File.Exists(index)) continue;
                try
                {
                    return new ArtLibrary(candidate, JObject.Parse(File.ReadAllText(index)));
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"art index at {index} is unreadable: {error.Message}");
                    return null;
                }
            }
            return null;
        }

        /// <summary>
        /// The exe runs out of bin/Debug/netN.O, so the art directory that sits
        /// next to the sources is a few levels up rather than beside the binary.
        /// </summary>
        private static IEnumerable<string> Candidates(string? overridePath)
        {
            if (overridePath is not null) yield return overridePath;
            var dir = AppContext.BaseDirectory;
            for (var depth = 0; depth < 6 && dir is not null; depth++)
            {
                yield return Path.Combine(dir, "art");
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
        }

        /// <summary>Strips everything but letters and digits, as the extractor does.</summary>
        private static string Key(string name)
        {
            var buffer = new char[name.Length];
            var length = 0;
            foreach (var ch in name)
                if (char.IsLetterOrDigit(ch)) buffer[length++] = char.ToLowerInvariant(ch);
            return new string(buffer, 0, length);
        }

        private string? DataUri(string group, string name)
        {
            if (_index[group]?[Key(name)]?["file"]?.ToString() is not { } relative) return null;
            var path = Path.Combine(_root, relative);
            if (!File.Exists(path)) return null;
            return "data:image/webp;base64," + Convert.ToBase64String(File.ReadAllBytes(path));
        }

        public string? Card(string name) => DataUri("cards", name);
        public string? Hero(string name) => DataUri("heroes", name);

        /// <summary>Raw bytes for the lab, which serves images rather than inlining them.</summary>
        public byte[]? Bytes(string name)
        {
            foreach (var group in new[] { "cards", "heroes" })
            {
                if (_index[group]?[Key(name)]?["file"]?.ToString() is not { } relative) continue;
                var path = Path.Combine(_root, relative);
                if (File.Exists(path)) return File.ReadAllBytes(path);
            }
            return null;
        }
        public int CardCount => (_index["cards"] as JObject)?.Count ?? 0;
    }

    /// <summary>
    /// The hero a board belongs to, by majority of its hero-locked cards. The
    /// arena builds boards from card names alone, so this is the only way to put
    /// the right portrait on the nameplate.
    /// </summary>
    private static string? DominantHero(Combatant side)
        => side.BoardCards.Concat(side.Skills)
               .SelectMany(card => card.Heroes)
               .Where(hero => hero != EHero.Common)
               .GroupBy(hero => hero)
               .OrderByDescending(group => group.Count())
               .ThenBy(group => group.Key.ToString())
               .FirstOrDefault()?.Key.ToString();

    /// <summary>
    /// Writes a self-contained replay: the shipped player template with this
    /// fight's data spliced in. No external files and no server -- open it in a
    /// browser and it plays.
    /// </summary>
    private static void WriteReplay(string path, CombatResult result, CombatRules rules,
                                    Combatant player, Combatant opponent, int seed, int day,
                                    string? artPath, Dictionary<string, string> chinese)
    {
        var art = ArtLibrary.Open(artPath);
        if (art is null)
            Console.Error.WriteLine("no card art found; run tools/extract_art.py to add it");

        var fight = BuildFight(result, rules, player, opponent, seed, day, art, chinese);

        // The placeholders sit inside JS comments in the template, so the raw
        // template is still a valid page and can be edited on its own.
        var html = ReadAsset("replay.html")
            .Replace("/*__CSS__*/", ReadAsset("arena.css"))
            .Replace("/*__PLAYER__*/", ReadAsset("player.js"))
            .Replace("/*__FIGHT__*/null", fight.ToString(Newtonsoft.Json.Formatting.None));

        File.WriteAllText(path, html);
        Console.WriteLine($"replay written to {Path.GetFullPath(path)} "
                          + $"({result.Events.Count} events, {result.Frames.Count} frames, "
                          + $"{html.Length / 1024}KB)");
    }

    /// <summary>
    /// The replay payload. Shared by the static export and the lab, so both show
    /// exactly the same fight from exactly the same numbers.
    /// </summary>
    private static JObject BuildFight(CombatResult result, CombatRules rules,
                                      Combatant player, Combatant opponent,
                                      int seed, int day, ArtLibrary? art,
                                      Dictionary<string, string> chinese)
    {
        return new JObject
        {
            ["seed"] = seed,
            ["day"] = day,
            ["frameMs"] = rules.FrameMs,
            ["rulesLine"] = rules.Describe(),
            ["sandstorm"] = new JObject
            {
                ["warnMs"] = rules.SandstormWarningMs,
                ["startMs"] = rules.SandstormDamageStartMs,
            },
            ["sides"] = new JArray
            {
                SideJson(player, result.PlayerOutput, art, chinese),
                SideJson(opponent, result.OpponentOutput, art, chinese),
            },
            ["frames"] = new JArray(result.Frames.Select(f =>
                new JArray(new[] { f.Ms }.Concat(f.Pools).Cast<object>().ToArray()))),
            ["events"] = new JArray(result.Events.Select(e =>
                new JArray(e.Ms, e.Kind, e.Side, e.Slot, e.Amount, e.Detail))),
            ["result"] = new JObject
            {
                ["winner"] = result.Winner,
                ["reason"] = result.EndReason.ToString(),
                ["ms"] = result.ElapsedMs,
            },
        };
    }

    private static JObject SideJson(Combatant side, Dictionary<string, long> ledger,
                                    ArtLibrary? art, Dictionary<string, string> chinese)
    {
        var hero = DominantHero(side);
        return new JObject
        {
            ["label"] = side.Label,
            ["maxHp"] = side.HealthMax,
            ["hero"] = hero,
            ["heroArt"] = hero is null ? null : art?.Hero(hero),
            ["cards"] = new JArray(side.BoardCards.Select(c => new JObject
            {
                ["slot"] = (int)c.LeftSocketId!.Value,
                ["name"] = c.Name,
                ["zh"] = c.Template.Localization?.Title?.Key is { } key
                         && chinese.TryGetValue(key, out var localised) ? localised : null,
                ["tier"] = c.Tier.ToString(),
                ["ench"] = c.Enchantment?.ToString(),
                ["size"] = Math.Max(1, (int)c.Size),
                ["cd"] = CombatEngine.EffectiveCooldown(c, CombatRules.DefaultFrameMs),
                ["art"] = art?.Card(c.Name),
            })),
            ["ledger"] = new JObject(ledger.OrderByDescending(k => k.Value)
                                           .Select(k => new JProperty(k.Key, k.Value))),
        };
    }

    private static string ReadAsset(string name)
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is missing from the build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Splits a board spec on the commas BETWEEN entries. Commas inside an
    /// {overrides} block belong to that block, so a plain Split(',') would tear
    /// "Pet Rock{CooldownMax=3000, DamageAmount=99}" in half.
    /// </summary>
    private static IEnumerable<string> SplitSpec(string spec)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < spec.Length; i++)
        {
            if (spec[i] == '{') depth++;
            else if (spec[i] == '}') depth = Math.Max(0, depth - 1);
            else if (spec[i] == ',' && depth == 0)
            {
                var piece = spec[start..i].Trim();
                if (piece.Length > 0) yield return piece;
                start = i + 1;
            }
        }

        var tail = spec[start..].Trim();
        if (tail.Length > 0) yield return tail;
    }

    /// <summary>
    /// Strips a "{CooldownMax=3000; DamageAmount=99}" block off one entry and
    /// returns the pairs. Called before the '@' and '+' are read, because both of
    /// those characters can legitimately appear inside the block.
    /// </summary>
    private static bool TakeOverrides(ref string body, string raw,
                                      out List<CardTweak> overrides)
    {
        overrides = new List<CardTweak>();
        var open = body.IndexOf('{');
        if (open < 0) return true;

        var close = body.LastIndexOf('}');
        if (close < open)
        {
            Console.Error.WriteLine($"unclosed brace in '{raw}'");
            return false;
        }

        var inner = body[(open + 1)..close];
        body = (body[..open] + body[(close + 1)..]).Trim();

        foreach (var pair in inner.Split(new[] { ';', ',' },
                                         StringSplitOptions.RemoveEmptyEntries
                                         | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                Console.Error.WriteLine($"override '{pair}' in '{raw}' is not Attribute=Value");
                return false;
            }

            // "Attr=N" replaces the printed value, "Attr+=N" adds to it. The
            // second form is the one that composes with derived values.
            var additive = eq > 0 && pair[eq - 1] == '+';
            var name = pair[..(additive ? eq - 1 : eq)].Trim();
            var text = pair[(eq + 1)..].Trim();
            if (!int.TryParse(text, out var value))
            {
                Console.Error.WriteLine($"override '{pair}' in '{raw}': '{text}' is not a whole number");
                return false;
            }

            var type = ResolveAttribute(name);
            if (type is null)
            {
                Console.Error.WriteLine($"unknown attribute '{name}' in '{raw}'");
                var near = Enum.GetNames<ECardAttributeType>()
                    .Where(n => n.Contains(name, StringComparison.OrdinalIgnoreCase))
                    .Take(6).ToList();
                if (near.Count > 0)
                    Console.Error.WriteLine("  did you mean: " + string.Join(", ", near));
                return false;
            }

            overrides.Add(new CardTweak(type.Value, value, additive));
        }
        return true;
    }

    /// <param name="Additive">true for "Attr+=N", false for "Attr=N".</param>
    private readonly record struct CardTweak(ECardAttributeType Type, int Value, bool Additive);

    private static void Apply(CardInstance card, List<CardTweak> tweaks)
    {
        foreach (var tweak in tweaks)
        {
            if (tweak.Additive) card.Nudge(tweak.Type, tweak.Value);
            else card.Override(tweak.Type, tweak.Value);
        }
    }

    /// <summary>
    /// Attribute names are the shipped enum, matched case-insensitively, plus
    /// "cd" and "cooldown" for the one everybody actually wants to change.
    /// </summary>
    private static ECardAttributeType? ResolveAttribute(string name)
    {
        if (string.Equals(name, "cd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "cooldown", StringComparison.OrdinalIgnoreCase))
            return ECardAttributeType.CooldownMax;
        return Enum.TryParse<ECardAttributeType>(name, true, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// "cd=6000ms", or "cd=6000->8000ms" once cooldown reduction has moved it.
    /// That second form is the only place an Atomic Clock shows up in the dump.
    /// </summary>
    private static string CooldownText(CardInstance card)
    {
        var printed = card.PrintedCooldown ?? 0;
        var effective = CombatEngine.EffectiveCooldown(card, CombatRules.DefaultFrameMs);
        return effective == printed ? $"  cd={printed}ms" : $"  cd={printed}->{effective}ms";
    }

    /// <summary>
    /// A card only carries the tiers it can actually be at, so defaulting to Bronze
    /// would hand a Legendary-only card an empty attribute block.
    /// </summary>
    private static ETier LowestTier(TCardBase template)
    {
        foreach (var tier in new[] { ETier.Bronze, ETier.Silver, ETier.Gold,
                                     ETier.Diamond, ETier.Legendary })
            if (((IHasTierData)template).Tiers.ContainsKey(tier)) return tier;
        return ETier.Bronze;
    }

    private static TCardItem? Resolve(CardRepository repo, string name)
    {
        var exact = repo.Items.Values
            .Where(i => string.Equals(i.InternalName, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count >= 1) return exact[0];

        var partial = repo.Items.Values
            .Where(i => i.InternalName.Contains(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.InternalName.Length)
            .ToList();
        if (partial.Count == 1) return partial[0];
        if (partial.Count == 0)
        {
            Console.Error.WriteLine($"no card matching '{name}'");
            return null;
        }

        Console.Error.WriteLine($"'{name}' is ambiguous, {partial.Count} matches:");
        foreach (var item in partial.Take(10))
            Console.Error.WriteLine($"  {item.InternalName}");
        return null;
    }

    /// <summary>
    /// Simulates the BazaarPlusPlus endgame archetypes.
    ///
    /// The cluster file already carries a real representative board per cluster,
    /// including tier, enchantment and slot, so nothing here is invented: the
    /// enchanted run is what players actually submitted, and the plain run is the
    /// same board with the enchantment overlay removed. Running both is the only
    /// way to separate "this archetype is strong" from "this archetype's
    /// enchantments are strong".
    ///
    /// Two things are structurally missing and make every number a lower bound:
    /// hero skills are not in the dataset and are not ticked by the engine, and a
    /// board whose coverage is not clean skipped at least one action.
    /// </summary>
    private static int Bpp(CardRepository repo, string[] args)
    {
        var rules = RulesFrom(args);
        var path = ArgValue(args, "--clusters") ?? RepoPath(DefaultClusters);
        var top = int.TryParse(ArgValue(args, "--top"), out var t) ? t : 5;
        var hp = int.TryParse(ArgValue(args, "--hp"), out var h) ? h : 3675;
        var heroFilter = ArgValue(args, "--hero");
        var wantCurve = args.Contains("--curve");
        ActiveSkillSpec = ArgValue(args, "--skills");

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"no cluster file at {path}");
            return 1;
        }

        MonsterSpec? foil = null;
        if (ArgValue(args, "--vs") is { } foilName)
        {
            foil = repo.Monsters.FirstOrDefault(m =>
                string.Equals(m.Name, foilName, StringComparison.OrdinalIgnoreCase));
            if (foil is null)
            {
                Console.Error.WriteLine($"no monster named {foilName}");
                return 1;
            }
        }

        var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
        Console.WriteLine($"clusters from {Path.GetFileName(path)}, window "
                          + $"{root["window"]?["start"]} .. {root["window"]?["end"]}");
        Console.WriteLine($"rules: {rules.Describe()}");
        Console.WriteLine($"reference opponent: "
                          + (foil is null
                              ? $"{hp} hp, inert board"
                              : $"{foil.Name} (day {foil.Day}, {foil.Health} hp)")
                          + $"{Environment.NewLine}skills are NOT simulated; "
                          + "unclean coverage means the row is a lower bound");

        var seeds = Seeds(args);
        Console.WriteLine($"samples: {seeds.Length} seed(s), median reported");
        var rows = new List<LineupRow>();

        foreach (var hero in root["heroes"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            var heroName = Str(hero["hero"]) ?? "?";
            if (heroFilter is not null
                && !heroName.Contains(heroFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            var rank = 0;
            foreach (var cluster in hero["clusters"] ?? new Newtonsoft.Json.Linq.JArray())
            {
                rank++;
                if (rank > top) break;

                var cards = (cluster["representative_cards"]
                             ?? (Newtonsoft.Json.Linq.JToken)new Newtonsoft.Json.Linq.JArray())
                            .ToList();

                var enchanted = Measure(repo, rules, cards, hp, true, foil, seeds,
                                        null, ActiveSkillSpec);
                var plain = Measure(repo, rules, cards, hp, false, foil, seeds,
                                    null, ActiveSkillSpec);

                rows.Add(new LineupRow(
                    heroName, rank,
                    (float?)cluster["hero_completed_run_prevalence_percent"] ?? 0f,
                    (float?)cluster["ten_win_rate_percent"] ?? 0f,
                    cards.Count(c => Str(c["enchantment"]) is not null),
                    enchanted, plain));

                if (wantCurve)
                    PrintCurve(heroName, rank, enchanted, plain);
                if (args.Contains("--detail"))
                    PrintDetail(heroName, rank, enchanted);
            }
        }

        PrintLineupTable(rows);
        PrintEnchantmentEffect(rows);
        if (args.Contains("--per-enchant"))
            PrintPerEnchantment(repo, rules, root, top, hp, heroFilter, foil, seeds);
        return 0;
    }

    /// <summary>
    /// Isolates each enchantment type by rerunning every board with only that
    /// type kept and the rest stripped. Comparing against the fully unenchanted
    /// board attributes the gain to one type rather than to the mix, which the
    /// all-on / all-off pair cannot do.
    ///
    /// Boards where the type does not appear contribute nothing, so a type's row
    /// counts only the boards that actually run it.
    /// </summary>
    private static void PrintPerEnchantment(CardRepository repo, CombatRules rules,
                                            Newtonsoft.Json.Linq.JObject root, int top, int hp,
                                            string? heroFilter, MonsterSpec? foil,
                                            int[] seeds)
    {
        var lineups = new List<List<Newtonsoft.Json.Linq.JToken>>();
        foreach (var hero in root["heroes"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            if (heroFilter is not null
                && !(Str(hero["hero"]) ?? "").Contains(heroFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var rank = 0;
            foreach (var cluster in hero["clusters"] ?? new Newtonsoft.Json.Linq.JArray())
            {
                if (++rank > top) break;
                lineups.Add((cluster["representative_cards"]
                             ?? (Newtonsoft.Json.Linq.JToken)new Newtonsoft.Json.Linq.JArray())
                            .ToList());
            }
        }

        Console.WriteLine($"{Environment.NewLine}per-enchantment uplift "
                          + "(only that type kept, vs the same board with none):");
        Console.WriteLine($"{"enchantment",-13} {"boards",7} {"median",8} {"max",8} {"totalDPS+",10}");

        var results = new List<(string Name, int Boards, float Median, float Max, float Gain)>();
        foreach (var type in Enum.GetValues<EEnchantmentType>())
        {
            var ratios = new List<float>();
            var gain = 0f;
            foreach (var cards in lineups)
            {
                var uses = cards.Any(c => Str(c["enchantment"]) == type.ToString());
                if (!uses) continue;

                var with = Measure(repo, rules, cards, hp, true, foil, seeds, type);
                var without = Measure(repo, rules, cards, hp, false, foil, seeds);
                gain += with.Dps - without.Dps;
                if (without.Dps > 0.01f) ratios.Add(with.Dps / without.Dps);
            }
            if (ratios.Count == 0) continue;
            ratios.Sort();
            results.Add((type.ToString(), ratios.Count, ratios[ratios.Count / 2], ratios[^1], gain));
        }

        foreach (var row in results.OrderByDescending(r => r.Median).ThenByDescending(r => r.Gain))
            Console.WriteLine($"{row.Name,-13} {row.Boards,7} {row.Median,7:F2}x "
                              + $"{row.Max,7:F2}x {row.Gain,10:F0}");
    }

    private sealed record Lineup(float Dps, float DpsLow, float DpsHigh, int Crits,
                                 long Output, long Shield, long Heal, float Ttk,
                                 bool Won, bool Clean, int Missing, int Cards,
                                 Dictionary<string, long> Ledger,
                                 List<TraceSample> Curve,
                                 Combatant Board, string CoverageReport);

    private sealed record LineupRow(string Hero, int Rank, float Prevalence, float TenWin,
                                    int EnchantCount, Lineup Enchanted, Lineup Plain);

    /// <summary>
    /// The metric that finally sees the boards DPS cannot see.
    ///
    /// A shield-and-heal lineup measures near zero output and still wins its real
    /// games, because the sandstorm kills whoever runs out of effective health
    /// first. Damage per second is blind to that by construction; a win rate is
    /// not. Every lineup therefore plays a sample of the other lineups plus one
    /// inert dummy, and the sampled win rate is compared against the ten-win rate
    /// the same archetype posts in real runs.
    ///
    /// The opponent sample is drawn from a fixed seed, so the bracket is the same
    /// on every run; --opponents controls how many.
    /// </summary>
    private static int Tournament(CardRepository repo, string[] args)
    {
        var rules = RulesFrom(args);
        var path = ArgValue(args, "--clusters") ?? RepoPath(DefaultClusters);
        var top = int.TryParse(ArgValue(args, "--top"), out var t) ? t : 5;
        var opponents = int.TryParse(ArgValue(args, "--opponents"), out var o) ? o : 10;
        var hp = int.TryParse(ArgValue(args, "--hp"), out var h) ? h : 3675;
        var heroFilter = ArgValue(args, "--hero");
        var seeds = Seeds(args);
        ActiveSkillSpec = ArgValue(args, "--skills");

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"no cluster file at {path}");
            return 1;
        }

        var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
        var entrants = new List<Entrant>();
        foreach (var hero in root["heroes"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            var heroName = Str(hero["hero"]) ?? "?";
            var rank = 0;
            foreach (var cluster in hero["clusters"] ?? new Newtonsoft.Json.Linq.JArray())
            {
                if (++rank > top) break;
                entrants.Add(new Entrant(heroName, rank,
                    (float?)cluster["hero_completed_run_prevalence_percent"] ?? 0f,
                    (float?)cluster["ten_win_rate_percent"] ?? 0f,
                    (cluster["representative_cards"]
                     ?? (Newtonsoft.Json.Linq.JToken)new Newtonsoft.Json.Linq.JArray()).ToList()));
            }
        }

        Console.WriteLine($"rules: {rules.Describe()}");
        Console.WriteLine($"{entrants.Count} lineups, {opponents} sampled opponents each "
                          + $"+ 1 inert dummy, {seeds.Length} seed(s) per fight, "
                          + "each pairing played from both seats");

        // 压制率不拿木桩当分母：木桩不行动，对手的陷阱和反击也全不触发，
        // 它自己就是最强的「压制者」，比出来一片负数。改成同一个对手打不同盘面时的
        // 速率互比——打我 vs 打别人差多少，这才是我这套盘对他的影响。
        var duels = new List<(Entrant Att, Entrant Def, float Dps)>();

        var bracket = new Random(20260820);
        var rows = new List<TournamentRow>();

        foreach (var me in entrants)
        {
            if (heroFilter is not null
                && !me.Hero.Contains(heroFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            var pool = entrants.Where(e => !ReferenceEquals(e, me))
                               .OrderBy(_ => bracket.Next())
                               .Take(opponents)
                               .ToList();

            // Each pairing is played twice with the sides swapped. Within a frame
            // the player's cards resolve before the opponent's, and for a board
            // that heals itself on use that is a real disadvantage: the first
            // mover heals at full health and wastes it, the second mover heals
            // after taking the hit. A mirror match is not a draw because of it, so
            // a single-sided bracket would measure the seat, not the board.
            int wins = 0, draws = 0, played = 0;
            var survived = 0f;

            foreach (var foe in pool)
                foreach (var seed in seeds)
                {
                    foreach (var (first, second, sign) in
                             new[] { (me, foe, 1), (foe, me, -1) })
                    {
                        var duel = Duel(repo, rules, first, second, hp, seed);
                        var winner = duel.Winner;
                        played++;
                        if (winner * sign == 1) wins++;
                        else if (winner == 0) draws++;
                        survived += duel.Elapsed;

                        // second 是被 first 压制的一方。只在 me 当 first 时记，
                        // 也就是「我对对手的影响」，不是「对手对我的影响」。
                        if (ReferenceEquals(first, me))
                            duels.Add((me, second, duel.FoeDps));
                    }
                }

            var dummy = Solo(repo, rules, me, hp, seeds);
            rows.Add(new TournamentRow(me, played == 0 ? 0f : 100f * wins / played,
                                       played == 0 ? 0f : 100f * draws / played,
                                       played == 0 ? 0f : survived / played, dummy, 0f));

            if (args.Contains("--curve")) PrintLineupCurves(me, dummy);
        }

        // 每个防守方在全部对局里的平均输出速率，当成「打一个典型盘面」的基线。
        var defenderMean = duels.GroupBy(d => d.Def)
                                .ToDictionary(g => g.Key, g => g.Average(d => d.Dps));
        rows = rows.Select(row =>
        {
            var mine = duels.Where(d => ReferenceEquals(d.Att, row.Who))
                            .Where(d => defenderMean[d.Def] > 0.01f)
                            .Select(d => 1f - d.Dps / defenderMean[d.Def])
                            .ToList();
            return row with { Suppression = mine.Count == 0 ? 0f : 100f * mine.Average() };
        }).ToList();

        PrintTournamentTable(rows);
        PrintCorrelation(rows);
        return 0;
    }

    private sealed record Entrant(string Hero, int Rank, float Prevalence, float TenWin,
                                  List<Newtonsoft.Json.Linq.JToken> Cards);

    private sealed record TournamentRow(Entrant Who, float WinRate, float DrawRate,
                                        float AvgLength, CombatResult Dummy,
                                        float Suppression);

    /// <summary>
    /// One lineup against another. Returns 1 if the first won, -1 if the second
    /// did, 0 for a draw or a timeout -- the sandstorm makes a true timeout rare,
    /// and a mutual kill on the same strike is a genuine draw.
    /// </summary>
    private static (int Winner, float Elapsed, float FoeDps) Duel(
                                     CardRepository repo, CombatRules rules,
                                     Entrant a, Entrant b, int hp, int seed)
    {
        var (mine, _) = Rebuild(repo, a.Cards, hp, true, null, ActiveSkillSpec);
        var (theirs, _) = Rebuild(repo, b.Cards, hp, true, null, ActiveSkillSpec);
        var left = Retitle(mine, ECombatantId.Player, $"{a.Hero}#{a.Rank}");
        var right = Retitle(theirs, ECombatantId.Opponent, $"{b.Hero}#{b.Rank}");

        var run = new RunContext { Day = 13, Player = left, Opponent = right };
        var result = new CombatEngine(run, rules, seed).Run();
        var elapsed = result.ElapsedMs / 1000f;

        // b 这一侧的输出速率。除以时长而不是看总量：我把对手秒了，他总量当然低，
        // 那是节奏不是压制。按速率比才隔离得出减速/冰冻/加冷却真正削掉了多少。
        var foeDps = CombatEngine.Offense(result.OpponentOutput)
                     / Math.Max(0.05f, elapsed);
        if (result.Winner == left.Label) return (1, elapsed, foeDps);
        if (result.Winner == right.Label) return (-1, elapsed, foeDps);
        return (0, elapsed, foeDps);
    }

    /// <summary>
    /// Rebuild produces an Opponent-side board with a fixed label; a duel needs
    /// both sides, so the cards are re-homed onto a combatant with the right id.
    /// </summary>
    private static Combatant Retitle(Combatant source, ECombatantId id, string label)
    {
        var side = new Combatant
        {
            CombatantId = id,
            Label = label,
            HealthMax = source.HealthMax,
            Health = source.Health,
        };
        foreach (var card in source.BoardCards.ToList())
        {
            card.Owner = side;
            side.HandInventory.AddItem(card, card.LeftSocketId!.Value, true);
        }
        return side;
    }

    /// <summary>The inert-dummy run, kept for the curves and the output number.</summary>
    private static CombatResult Solo(CardRepository repo, CombatRules rules, Entrant me,
                                     int hp, int[] seeds)
    {
        CombatResult? median = null;
        var best = float.MinValue;
        var scored = new List<(float, CombatResult)>();
        foreach (var seed in seeds)
        {
            var (board, _) = Rebuild(repo, me.Cards, hp, true, null, ActiveSkillSpec);
            var dummy = new Combatant
            {
                CombatantId = ECombatantId.Player,
                Label = "dummy",
                HealthMax = hp,
                Health = hp,
            };
            var run = new RunContext { Day = 13, Player = dummy, Opponent = board };
            var r = new CombatEngine(run, rules, seed).Run();
            scored.Add((CombatEngine.Offense(r.OpponentOutput), r));
        }
        scored.Sort((x, y) => x.Item1.CompareTo(y.Item1));
        median = scored[scored.Count / 2].Item2;
        _ = best;
        return median;
    }

    /// <summary>
    /// Per-5s curves for one lineup against the dummy. Output rows are cumulative
    /// (they only grow); pool rows are the live value at that second, which is why
    /// shield and regen can go back down.
    /// </summary>
    private static void PrintLineupCurves(Entrant me, CombatResult dummy)
    {
        Console.WriteLine($"{Environment.NewLine}--- {me.Hero} #{me.Rank} vs dummy ---");
        Console.WriteLine($"{"t",5} {"damage",8} {"burn",7} {"poison",7} {"shieldGain",11} "
                          + $"{"heal",7} {"regenGain",10} | {"hp",6} {"shield",7} {"regen",6}");
        foreach (var sample in dummy.Trace)
        {
            if (sample.Ms % 5000 != 0) continue;
            var me2 = sample.Opponent;
            Console.WriteLine($"{sample.Ms / 1000,4}s {Key(me2, "damage"),8} {Key(me2, "burn"),7} "
                              + $"{Key(me2, "poison"),7} {Key(me2, "shield"),11} "
                              + $"{Key(me2, "heal"),7} {Key(me2, "regen"),10} | "
                              + $"{me2.Hp,6} {me2.Shield,7} {me2.Regen,6}");
        }
    }

    private static long Key(SideSample sample, string key)
        => sample.Ledger.GetValueOrDefault(key);

    private static void PrintTournamentTable(List<TournamentRow> rows)
    {
        Console.WriteLine($"{Environment.NewLine}{"hero",-10} {"#",2} {"share",7} {"10win",7} "
                          + $"{"simWin",7} {"draw",6} {"avgLen",7} {"dmgVsDummy",11} "
                          + $"{"shield",8} {"heal+regen",11} {"suppress",9}");
        foreach (var row in rows.OrderByDescending(r => r.WinRate))
        {
            var led = row.Dummy.OpponentOutput;
            var sustain = led.GetValueOrDefault("heal") + led.GetValueOrDefault("regen");
            Console.WriteLine($"{row.Who.Hero,-10} {row.Who.Rank,2} {row.Who.Prevalence,6:F2}% "
                              + $"{row.Who.TenWin,6:F1}% {row.WinRate,6:F1}% {row.DrawRate,5:F1}% "
                              + $"{row.AvgLength,6:F1}s {CombatEngine.Offense(led),11} "
                              + $"{led.GetValueOrDefault("shield"),8} {sustain,11} "
                              + $"{row.Suppression,8:F1}%");
        }
    }

    /// <summary>
    /// The point of the whole exercise: if simulated win rate tracks the real
    /// ten-win rate, the simulation is measuring something. Pearson correlation is
    /// reported alongside the same figure for raw damage, because the interesting
    /// claim is that win rate beats DPS as a predictor.
    /// </summary>
    private static void PrintCorrelation(List<TournamentRow> rows)
    {
        if (rows.Count < 3) return;
        var real = rows.Select(r => (double)r.Who.TenWin).ToList();
        var sim = rows.Select(r => (double)r.WinRate).ToList();
        var dps = rows.Select(r => (double)CombatEngine.Offense(r.Dummy.OpponentOutput)).ToList();

        Console.WriteLine($"{Environment.NewLine}correlation with the real ten-win rate "
                          + $"(n={rows.Count}):");
        Console.WriteLine($"  simulated win rate   r = {Pearson(sim, real):F3}");
        Console.WriteLine($"  damage vs the dummy  r = {Pearson(dps, real):F3}");
    }

    private static double Pearson(List<double> x, List<double> y)
    {
        var n = x.Count;
        var mx = x.Average();
        var my = y.Average();
        var cov = x.Zip(y, (a, b) => (a - mx) * (b - my)).Sum();
        var vx = Math.Sqrt(x.Sum(a => (a - mx) * (a - mx)));
        var vy = Math.Sqrt(y.Sum(b => (b - my) * (b - my)));
        return vx * vy == 0 ? 0 : cov / (vx * vy);
    }

    /// <summary>
    /// Builds a representative board from the cluster entry. Returns the board and
    /// (cards not found in the current database, cards actually placed).
    /// </summary>
    private static (Combatant, (int, int)) Rebuild(CardRepository repo,
                                                   List<Newtonsoft.Json.Linq.JToken> cards,
                                                   int hp, bool keepEnchantments,
                                                   EEnchantmentType? only,
                                                   string? skills = null)
    {
        var board = new Combatant
        {
            CombatantId = ECombatantId.Opponent,
            Label = "lineup",
            HealthMax = hp,
            Health = hp,
        };
        var missing = 0;
        var placed = 0;

        foreach (var entry in cards)
        {
            var id = Str(entry["id"]);
            if (id is null || !Guid.TryParse(id, out var guid)
                || !repo.Items.TryGetValue(guid, out var template))
            {
                missing++;
                continue;
            }

            var tier = Enum.TryParse<ETier>(Str(entry["tier_name"]), out var parsedTier)
                ? parsedTier
                : LowestTier(template);
            EEnchantmentType? enchantment = null;
            if (keepEnchantments
                && Enum.TryParse<EEnchantmentType>(Str(entry["enchantment"]), out var parsedEnchant)
                && (only is null || parsedEnchant == only))
                enchantment = parsedEnchant;

            var slot = (int?)entry["slot"] ?? placed;
            if (slot >= SocketedContainer.SocketCount) { missing++; continue; }

            board.HandInventory.AddItem(
                new CardInstance(template, tier, enchantment, (EContainerSocketId)slot)
                { Owner = board }, (EContainerSocketId)slot, true);
            placed++;
        }

        // BPP never records which skills a run carried, so lineups are skill-less
        // by default. Heroes whose identity lives in a skill (Karnok's Rage is the
        // clear case) are badly under-measured that way, so --skills lets a spec be
        // attached on purpose. Anything attached here is an assumption, not data.
        if (skills is not null) FillSkills(repo, board, skills);
        return (board, (missing, placed));
    }

    /// <summary>
    /// Builds one representative board and measures it against an inert reference.
    /// The reference has no board of its own, so every point in the ledger came
    /// from the archetype and the measurement window is the archetype's own
    /// time-to-kill rather than a mutual race.
    /// </summary>
    private static Lineup Measure(CardRepository repo, CombatRules rules,
                                  List<Newtonsoft.Json.Linq.JToken> cards, int hp,
                                  bool keepEnchantments, MonsterSpec? foil,
                                  int[] seeds, EEnchantmentType? only = null,
                                  string? skills = null)
    {
        var (board, counts) = Rebuild(repo, cards, hp, keepEnchantments, only, skills);
        var (missing, placed) = counts;

        // The board is rebuilt per seed: a fight mutates card state, so reusing
        // one Combatant across seeds would carry the first run's gains forward.
        var samples = new List<(float Dps, CombatResult Result, Combatant Board)>();
        foreach (var seed in seeds)
        {
            var (fresh, _) = Rebuild(repo, cards, hp, keepEnchantments, only, skills);
            var reference = foil is null
                ? new Combatant
                {
                    CombatantId = ECombatantId.Player,
                    Label = "reference",
                    HealthMax = hp,
                    Health = hp,
                }
                : BuildCombatant(repo, foil, ECombatantId.Player);
            var run = new RunContext { Day = 13, Player = reference, Opponent = fresh };
            var r = new CombatEngine(run, rules, seed).Run();
            samples.Add((CombatEngine.Offense(r.OpponentOutput)
                         / (Math.Max(1, r.ElapsedMs) / 1000f), r, fresh));
        }

        samples.Sort((a, c) => a.Dps.CompareTo(c.Dps));
        var mid = samples[samples.Count / 2];
        var result = mid.Result;
        var window = Math.Max(1, result.ElapsedMs) / 1000f;
        var output = CombatEngine.Offense(result.OpponentOutput);
        return new Lineup(
            mid.Dps, samples[0].Dps, samples[^1].Dps, result.OpponentCrits,
            output,
            result.OpponentOutput.GetValueOrDefault("shield"),
            result.OpponentOutput.GetValueOrDefault("heal"),
            result.Winner == board.Label ? window : float.NaN,
            result.Winner == board.Label, result.Coverage.IsClean, missing, placed,
            result.OpponentOutput, result.Trace, mid.Board, result.Coverage.Report());
    }

    /// <summary>
    /// Board, ledger and coverage for one lineup. A surprisingly low DPS is
    /// usually one of three things and this tells them apart: the board really is
    /// defensive, an action was skipped (coverage), or the output is going
    /// somewhere the damage ledger does not count.
    /// </summary>
    private static void PrintDetail(string hero, int rank, Lineup lineup)
    {
        Console.WriteLine($"{Environment.NewLine}--- {hero} #{rank} ---");
        foreach (var card in lineup.Board.BoardCards.OrderBy(c => (int)c.LeftSocketId!))
            Console.WriteLine($"  slot {(int)card.LeftSocketId!,2}  {card,-34}"
                              + (card.Enchantment is { } e ? $" ({e})" : "")
                              + (card.IsPassive
                                  ? "  [passive]"
                                  : CooldownText(card)
                                    + $" fired={card.FireCount}"));
        foreach (var (key, value) in lineup.Ledger.OrderByDescending(k => k.Value))
            Console.WriteLine($"  {key,-12} {value,8}");
        Console.WriteLine($"  {lineup.CoverageReport}");
    }

    private static void PrintCurve(string hero, int rank, Lineup enchanted, Lineup plain)
    {
        Console.WriteLine($"{Environment.NewLine}--- {hero} #{rank} cumulative output ---");
        Console.WriteLine($"{"t",5} {"enchanted",10} {"plain",10}");
        for (var second = 0; second < 121; second += 5)
        {
            var e = At(enchanted.Curve, second);
            var p = At(plain.Curve, second);
            // A board that kills early simply has no later samples; an em dash
            // there means the fight was already over, not that output was zero.
            if (e is null && p is null) break;
            Console.WriteLine($"{second,4}s {(e is null ? "--" : e.ToString()),10} "
                              + $"{(p is null ? "--" : p.ToString()),10}");
        }
    }

    private static long? At(List<TraceSample> curve, int second)
    {
        foreach (var point in curve)
            if (point.Ms == second * 1000)
                return CombatEngine.Offense(point.Opponent.Ledger);
        return null;
    }

    private static void PrintLineupTable(List<LineupRow> rows)
    {
        Console.WriteLine($"{Environment.NewLine}{"hero",-10} {"#",2} {"share",7} {"10win",7} "
                          + $"{"ench",4} {"DPS+e",9} {"DPS-e",9} {"uplift",7} "
                          + $"{"spread",13} {"crit",5} {"TTK+e",7} {"won",4} {"flags",6}");
        foreach (var row in rows)
        {
            var uplift = row.Plain.Dps > 0.01f
                ? $"{row.Enchanted.Dps / row.Plain.Dps:F2}x"
                : "-";
            var ttk = float.IsNaN(row.Enchanted.Ttk) ? "-" : $"{row.Enchanted.Ttk:F1}s";
            var flags = (row.Enchanted.Clean ? "" : "C")
                        + (row.Enchanted.Missing > 0 ? $"M{row.Enchanted.Missing}" : "");
            Console.WriteLine($"{row.Hero,-10} {row.Rank,2} {row.Prevalence,6:F2}% "
                              + $"{row.TenWin,6:F1}% {row.EnchantCount,4} "
                              + $"{row.Enchanted.Dps,9:F1} {row.Plain.Dps,9:F1} {uplift,7} "
                              + $"{row.Enchanted.DpsLow,6:F0}-{row.Enchanted.DpsHigh,-6:F0} "
                              + $"{row.Enchanted.Crits,5} {ttk,7} "
                              + $"{(row.Enchanted.Won ? "Y" : "n"),4} {flags,6}");
        }
        Console.WriteLine("flags: C = coverage not clean (lower bound), "
                          + "Mn = n cards not in the current database");
    }

    /// <summary>
    /// The whole point of running both passes: how much of an archetype's output
    /// is the enchantments rather than the cards. Reported per hero because the
    /// answer is not uniform -- a burn archetype gains from Fiery in a way a
    /// shield archetype does not.
    /// </summary>
    private static void PrintEnchantmentEffect(List<LineupRow> rows)
    {
        var usable = rows.Where(r => r.Plain.Dps > 0.01f && r.EnchantCount > 0).ToList();
        if (usable.Count == 0) return;

        Console.WriteLine($"{Environment.NewLine}enchantment uplift by hero "
                          + "(enchanted DPS / same board unenchanted):");
        Console.WriteLine($"{"hero",-10} {"n",3} {"median",8} {"min",8} {"max",8}");
        foreach (var group in usable.GroupBy(r => r.Hero).OrderByDescending(g =>
                     Median(g.Select(r => r.Enchanted.Dps / r.Plain.Dps).ToList())))
        {
            var ratios = group.Select(r => r.Enchanted.Dps / r.Plain.Dps).OrderBy(x => x).ToList();
            Console.WriteLine($"{group.Key,-10} {ratios.Count,3} {Median(ratios),7:F2}x "
                              + $"{ratios[0],7:F2}x {ratios[^1],7:F2}x");
        }

        var all = usable.Select(r => r.Enchanted.Dps / r.Plain.Dps).OrderBy(x => x).ToList();
        Console.WriteLine($"{"ALL",-10} {all.Count,3} {Median(all),7:F2}x "
                          + $"{all[0],7:F2}x {all[^1],7:F2}x");
    }

    /// <summary>Absent json fields arrive as JTokenType.Null, not as a missing property.</summary>
    private static string? Str(Newtonsoft.Json.Linq.JToken? token)
        => token is null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null
            ? null
            : token.ToString();

    private static float Median(List<float> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        return sorted.Count == 0 ? 0f : sorted[sorted.Count / 2];
    }

    /// <summary>
    /// Reference opponent for output measurement. Its health must be realistic:
    /// several cards deal a percentage of the enemy's Max Health (Powder Keg is
    /// 40%), so an artificially huge dummy makes those boards report absurd
    /// numbers. Mirroring the board's own health keeps the comparison honest.
    /// </summary>
    private static Combatant ReferenceOpponent(int health) => new()
    {
        CombatantId = ECombatantId.Player,
        Label = "reference",
        HealthMax = health,
        Health = health,
    };

    internal static Combatant BuildCombatant(CardRepository repo, MonsterSpec monster,
                                            ECombatantId id)
    {
        var combatant = new Combatant
        {
            CombatantId = id,
            Label = monster.Name,
            HealthMax = monster.Health,
            Health = monster.Health,
            IsMonsterBoard = true,
            RageMax = monster.RageMax,
            EnragedDurationMaxMs = monster.EnragedDurationMaxMs,
        };

        foreach (var entry in monster.Board)
        {
            if (!repo.Items.TryGetValue(entry.TemplateId, out var template)) continue;
            var card = new CardInstance(template, entry.Tier, entry.Enchantment, entry.Socket)
            {
                Owner = combatant,
            };
            foreach (var (type, value) in entry.Attributes ?? new Dictionary<ECardAttributeType, int>()) card.Override(type, value);
            combatant.HandInventory.AddItem(card, entry.Socket, true);
        }

        foreach (var entry in monster.Skills)
        {
            if (!repo.Skills.TryGetValue(entry.TemplateId, out var template)) continue;
            combatant.Skills.Add(new CardInstance(template, entry.Tier, null, entry.Socket)
            {
                Owner = combatant,
            });
        }
        return combatant;
    }

    /// <summary>
    /// Burn decays 3% of its stacks per tick. The wiki's -1 per tick is kept
    /// selectable so the two can be measured against each other rather than
    /// argued about; it diverges only above 33 stacks.
    /// </summary>
    private static CombatRules RulesFrom(string[] args) => new()
    {
        BurnDecayIsPercent = ArgValue(args, "--burn-decay") != "flat",
        CritEnabled = !args.Contains("--no-crit"),
        TempoEnabled = !args.Contains("--no-tempo"),
    };

    /// <summary>
    /// Crit turned the engine stochastic, so a board is measured over several
    /// seeds instead of one. The seeds are fixed, so a run is still reproducible;
    /// what changes is that a single number is now a median, not the answer.
    /// </summary>
    private static int[] Seeds(string[] args)
    {
        var count = int.TryParse(ArgValue(args, "--samples"), out var n) ? Math.Max(1, n) : 5;
        return Enumerable.Range(0, count).Select(i => 12345 + i * 7919).ToArray();
    }

    private static string? ArgValue(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

public sealed record BoardEntry(Guid TemplateId, ETier Tier, EEnchantmentType? Enchantment,
                                EContainerSocketId Socket)
{
    /// <summary>What the monster record sets on the card itself (Eight Arm Davvy's eight Tiny Cutlasses;
    /// 13 monsters in S20 data), over its template's values.</summary>
    public IReadOnlyDictionary<ECardAttributeType, int>? Attributes { get; init; }
}

public sealed record MonsterSpec(string Name, int Day, int Health, List<BoardEntry> Board,
                                List<BoardEntry> Skills, int? RageMax, int? EnragedDurationMaxMs)
{
    /// <summary>The monsters-table id that combat encounters point at.</summary>
    public Guid Id { get; init; }
}

public sealed class CardRepository
{
    public Dictionary<Guid, TCardItem> Items { get; } = new();
    public Dictionary<Guid, TCardSkill> Skills { get; } = new();

    /// <summary>
    /// Board-socket effects: Jules' Cooler and Stove and The Dragons' A-G Notes. They sit on a
    /// board socket under whatever item is there and act on it through TTargetCardOccupying
    /// (see CombatEngine.CardsOf).
    /// </summary>
    public Dictionary<Guid, TCardSocketEffect> SocketEffects { get; } = new();
    public List<MonsterSpec> Monsters { get; } = new();

    /// <summary>The raw SpawnContext of every TActionCardTransform ability, by card and ability id,
    /// so the run layer's spawn-query evaluator can pick what a card turns into mid-fight.</summary>
    public Dictionary<(Guid Card, string Ability), JObject> TransformContexts { get; } = new();

    /// <summary>The raw SpawnContext of every TActionGameDealCards ability (Globe).</summary>
    public Dictionary<(Guid Card, string Ability), JObject> DealContexts { get; } = new();

    /// <summary>The raw SpawnContext of every TActionGameSpawnCards ability (top level or in a
    /// TActionAnd), by card and ability id: the run phase deals what a card spawns (Supply Cache's
    /// daily Loot item) with the run layer's spawn-query evaluator.</summary>
    public Dictionary<(Guid Card, string Ability), JObject> SpawnContexts { get; } = new();

    /// <summary>The spawn's raw Attributes (a Tiny package hands over a Tiny item): the shipped
    /// TActionGameSpawnCards has no such member, so the typed card drops it without an error.</summary>
    public Dictionary<(Guid Card, string Ability), JObject> SpawnAttributes { get; } = new();

    /// <summary>Where this came from; the translation files sit beside it.</summary>
    public string SourcePath { get; private set; } = "";

    public static CardRepository Load(string dbPath)
    {
        // The converter builds its type map by scanning loaded assemblies, so the
        // domain assembly has to be in memory before it is first constructed.
        Assembly.Load("BazaarGameShared");
        var settings = new JsonSerializerSettings
        {
            Converters = { new BazaarJsonDerivedTypeConverter() },
            MissingMemberHandling = MissingMemberHandling.Ignore,
        };

        var working = dbPath;
        if (dbPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            working = Path.Combine(Path.GetTempPath(), "bazaar_sandbox_gamedata.db");

            // Re-extract only when the archive is newer than what is already
            // unpacked. Recreating it unconditionally meant a long-running
            // process (the lab) held the file open and every other invocation
            // died with a sharing violation.
            if (!File.Exists(working)
                || File.GetLastWriteTimeUtc(working) < File.GetLastWriteTimeUtc(dbPath))
            {
                var staged = working + "." + Environment.ProcessId + ".tmp";
                using (var archive = ZipFile.OpenRead(dbPath))
                using (var source = archive.Entries[0].Open())
                using (var target = File.Create(staged))
                    source.CopyTo(target);

                try { File.Move(staged, working, overwrite: true); }
                catch (IOException)
                {
                    // Someone else unpacked it first and is holding it open. Their
                    // copy came from the same archive, so it is the same bytes.
                    File.Delete(staged);
                }
            }
        }

        var repo = new CardRepository { SourcePath = dbPath };
        using var connection = new SqliteConnection($"Data Source={working};Mode=ReadOnly");
        connection.Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Data FROM game_modes";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (JObject.Parse(reader.GetString(0))["StandardPrices"] is JObject prices) TierResolver.StandardPrices = prices;
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Data FROM cards";
            using var reader = command.ExecuteReader();
            var serializer = JsonSerializer.Create(settings);
            while (reader.Read())
            {
                var json = reader.GetString(0);
                var card = DeserializeTolerant(json, serializer, repo.Dropped);
                if (card is not null && json.Contains("TActionCardTransform", StringComparison.Ordinal))
                    foreach (var ability in (JObject.Parse(json)["Abilities"] as JObject)?.Properties()
                                            ?? Enumerable.Empty<JProperty>())
                        if ((string?)ability.Value.SelectToken("Action.$type") is "TActionCardTransform" or "TActionCardTransformDestroyed"
                            && ability.Value.SelectToken("Action.SpawnContext") is JObject spawn)
                            repo.TransformContexts[(card.Id, ability.Name)] = spawn;
                if (card is not null && json.Contains("TActionGameDealCards", StringComparison.Ordinal))
                    foreach (var ability in (JObject.Parse(json)["Abilities"] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                        if ((string?)ability.Value.SelectToken("Action.$type") == "TActionGameDealCards"
                            && ability.Value.SelectToken("Action.SpawnContext") is JObject deal)
                            repo.DealContexts[(card.Id, ability.Name)] = deal;
                // Quest rewards and completion effects spawn too (Treasure Map's q1, Recycling Truck's ce1).
                if (card is not null && json.Contains("TActionGameSpawnCards", StringComparison.Ordinal))
                    foreach (var ability in (JObject.Parse(json).SelectTokens("$.Abilities")
                                 .Concat(JObject.Parse(json).SelectTokens("$.Quests[*].Entries[*].Reward.Abilities"))
                                 .Concat(JObject.Parse(json).SelectTokens("$.Quests[*].Entries[*].CompletionEffects")))
                                 .OfType<JObject>().SelectMany(abilities => abilities.Properties()))
                        if (ability.Value.SelectTokens("$..Action").Concat(ability.Value.SelectTokens("$.Action.Actions[*]"))
                                .OfType<JObject>().FirstOrDefault(a => (string?)a["$type"] == "TActionGameSpawnCards")
                            is { } spawnAction && spawnAction["SpawnContext"] is JObject spawnContext)
                        {
                            repo.SpawnContexts[(card.Id, ability.Name)] = spawnContext;
                            if (spawnAction["Attributes"] is JObject { Count: > 0 } attributes)
                                repo.SpawnAttributes[(card.Id, ability.Name)] = attributes;
                        }
                if (card is TCardItem item) repo.Items[item.Id] = item;
                else if (card is TCardSkill skill) repo.Skills[skill.Id] = skill;
                else if (card is TCardSocketEffect socketEffect) repo.SocketEffects[socketEffect.Id] = socketEffect;
                // Rage is not engine code in this data, it is a card. See
                // CombatEngine.AttachPlayerEffects.
                else if (card is { InternalName: "Base Rage Effect" })
                    RunContext.BaseRageEffect = card;
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Data FROM monsters";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                repo.Monsters.Add(AtCardTiers(repo, ParseMonster(reader.GetString(0))));
        }

        if (repo.Dropped.Count > 0)
        {
            var cards = repo.Dropped.Select(d => d.Card).Distinct().Count();
            Console.Error.WriteLine(
                $"warning: this BazaarGameShared.dll is older than {Path.GetFileName(dbPath)}; "
                + $"dropped {repo.Dropped.Count} unknown fields on {cards} cards "
                + $"(abilities/auras whose types it does not know are removed whole). "
                + $"Kinds: {string.Join(", ", repo.Dropped.GroupBy(d => d.Reason).OrderByDescending(g => g.Count()).Take(8).Select(g => $"{g.Key} x{g.Count()}"))}");
        }
        return repo;
    }

    /// <summary>One field the shared DLL could not read and the loader removed.</summary>
    public readonly record struct DroppedField(string Card, string Path, string Reason);

    /// <summary>Everything the loader had to remove to read newer data with an older DLL.</summary>
    public List<DroppedField> Dropped { get; } = new();

    /// <summary>
    /// Newer GameData ships types and enum values that an older BazaarGameShared.dll
    /// does not know (a new trigger, a new hidden tag), and one unknown token fails
    /// the whole card. Instead of refusing the database, remove what failed and try
    /// again: an unknown enum value inside a list is dropped on its own, anything
    /// else inside an ability or aura takes that whole ability or aura with it, so
    /// the engine never sees a half-built effect. Every removal is recorded.
    /// </summary>
    private static TCardBase? DeserializeTolerant(string json, JsonSerializer serializer,
                                                  List<DroppedField> dropped)
    {
        var root = JObject.Parse(json);
        var name = root["InternalName"]?.ToString() ?? root["Id"]?.ToString() ?? "?";
        for (var attempt = 0; attempt < 64; attempt++)
        {
            try
            {
                return root.ToObject<TCardBase>(serializer);
            }
            catch (JsonSerializationException ex)
            {
                var reason = ex.InnerException?.Message ?? ex.Message;
                var unknownType = reason.Contains("Unknown type", StringComparison.Ordinal);
                var token = string.IsNullOrEmpty(ex.Path) ? null : root.SelectToken(ex.Path);
                // Unknown $type errors carry no useful path: find the object by its type name.
                if (unknownType)
                {
                    var typeName = reason[(reason.LastIndexOf(':') + 1)..].Trim();
                    token = root.Descendants().OfType<JProperty>()
                        .FirstOrDefault(p => p.Name == "$type" && p.Value.ToString() == typeName)
                        ?.Parent;
                    reason = "type " + typeName;
                }
                else if (reason.StartsWith("Requested value", StringComparison.Ordinal))
                {
                    reason = "value " + reason.Split('\'')[1];
                }
                if (token is null) throw;
                var removed = token;
                if (!(token.Parent is JArray && !unknownType))
                {
                    // Climb to the whole ability / aura: Abilities.{key} or Auras.{key}.
                    for (var node = token; node is not null; node = node.Parent)
                    {
                        if (node is JProperty { Parent: JObject owner } property
                            && owner.Parent is JProperty { Name: "Abilities" or "Auras" })
                        {
                            removed = property;
                            break;
                        }
                    }
                }
                dropped.Add(new DroppedField(name, removed.Path, reason));
                if (removed is JProperty prop) prop.Remove();
                else if (removed.Parent is JProperty holder) holder.Remove();
                else removed.Remove();
            }
        }
        throw new InvalidDataException($"card {name}: too many unreadable fields");
    }

    private static MonsterSpec ParseMonster(string json)
    {
        // Monsters are stored in a save-game shape rather than the card shape, so
        // they are read with plain JSON rather than the domain converter. Absent
        // fields arrive as JTokenType.Null rather than a missing property, so
        // every read goes through Str() instead of a plain null check.
        var root = Newtonsoft.Json.Linq.JObject.Parse(json);
        var name = Str(root["InternalName"]) ?? "?";
        var attributes = root["Player"]?["Attributes"];
        var day = (int?)attributes?["Level"] ?? 0;
        var health = (int?)attributes?["HealthMax"] ?? 0;
        var rageMax = (int?)attributes?["RageMax"];
        var enragedMs = (int?)attributes?["EnragedDurationMax"];

        var board = new List<BoardEntry>();
        var slot = 0;
        foreach (var entry in root["Player"]?["Hand"]?["Items"]
                              ?? (Newtonsoft.Json.Linq.JToken)new Newtonsoft.Json.Linq.JArray())
        {
            var templateId = Str(entry["TemplateId"]);
            if (templateId is null) continue;

            var tier = Enum.TryParse<ETier>(Str(entry["Tier"]), out var t) ? t : ETier.Bronze;
            EEnchantmentType? enchantment =
                Enum.TryParse<EEnchantmentType>(Str(entry["EnchantmentType"]), out var e)
                    ? e : null;
            var socket = Enum.TryParse<EContainerSocketId>(Str(entry["SocketId"]), out var s)
                ? s
                : (EContainerSocketId)Math.Min(slot, SocketedContainer.SocketCount - 1);

            Dictionary<ECardAttributeType, int>? own = null;
            foreach (var (attribute, value) in entry["Attributes"] as JObject ?? new JObject())
                if (Enum.TryParse<ECardAttributeType>(attribute, out var type)) (own ??= new())[type] = (int)value!;
            board.Add(new BoardEntry(Guid.Parse(templateId), tier, enchantment, socket) { Attributes = own });
            slot++;
        }

        // 155 of the 171 NPCs carry a skill, and every one of them was being
        // dropped on the floor: the loader only ever read Hand.Items. Skills have
        // no socket of their own, so they are numbered in list order.
        var skills = new List<BoardEntry>();
        var skillSlot = 0;
        // Skills are an inventory object on most records and a bare array on a
        // few, so the shape is read rather than assumed.
        var skillNode = root["Player"]?["Skills"];
        var skillItems = skillNode as Newtonsoft.Json.Linq.JArray
                         ?? skillNode?["Items"] as Newtonsoft.Json.Linq.JArray
                         ?? new Newtonsoft.Json.Linq.JArray();
        foreach (var entry in skillItems)
        {
            var templateId = Str(entry["TemplateId"]);
            if (templateId is null) continue;
            var tier = Enum.TryParse<ETier>(Str(entry["Tier"]), out var t) ? t : ETier.Bronze;
            skills.Add(new BoardEntry(Guid.Parse(templateId), tier, null,
                                      (EContainerSocketId)Math.Min(skillSlot++, 9)));
        }

        return new MonsterSpec(name, day, health, board, skills, rageMax, enragedMs)
        {
            Id = Guid.TryParse(Str(root["Id"]), out var id) ? id : Guid.Empty,
        };
    }

    private static readonly ETier[] TierOrder =
        { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary };

    /// <summary>
    /// A few monster records list a card below the card's lowest tier: Grandfather Klok's
    /// Precision Tools at Bronze (Silver and up), Unibou's Snow Wisp, Wildman's Warpaint, Drone
    /// Operator's Relay Drone at Silver (Gold and up), and four more. Live, the card is always at its
    /// lowest tier, in the fight and in the loot: Precision Tools Silver with Silver's value in all
    /// 22 recorded Klok runs, Snow Wisp Gold in all 18 Unibou runs. Read as listed, the card had no
    /// tier block (no abilities in the fight) and a loot take was dropped at the next Begin.
    /// Legendary entries are not below anything and stay.
    /// </summary>
    private static MonsterSpec AtCardTiers(CardRepository repo, MonsterSpec monster)
    {
        BoardEntry Raise(BoardEntry entry)
        {
            IHasTierData? template = repo.Items.TryGetValue(entry.TemplateId, out var item) ? item
                : repo.Skills.TryGetValue(entry.TemplateId, out var skill) ? skill : null;
            if (template is null) return entry;
            var lowest = TierOrder.FirstOrDefault(t => template.Tiers.ContainsKey(t), entry.Tier);
            return Array.IndexOf(TierOrder, entry.Tier) < Array.IndexOf(TierOrder, lowest)
                ? entry with { Tier = lowest } : entry;
        }
        return monster with { Board = monster.Board.Select(Raise).ToList(),
                              Skills = monster.Skills.Select(Raise).ToList() };
    }

    private static string? Str(Newtonsoft.Json.Linq.JToken? token)
        => token is null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null
            ? null
            : token.ToString();
}
