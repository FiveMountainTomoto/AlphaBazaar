using System.IO.Compression;
using System.Reflection;
using BazaarGameShared;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Analysis;

/// <summary>
/// Uses BazaarPlusPlus' saved opening snapshots and authoritative server combat
/// messages as a calibration set. The server RNG state is not present in the
/// payload, so each recorded battle is replayed over common seeds and compared
/// as a distribution instead of pretending that one local seed is exact truth.
/// </summary>
public static class ReplayAuditor
{
    private static readonly string DefaultBppRoot =
        Environment.GetEnvironmentVariable("BAZAAR_BPP_DIR") ?? "";

    private static readonly MessagePackSerializerOptions PayloadOptions =
        MessagePackSerializerOptions.Standard.WithResolver(
            ContractlessStandardResolverAllowPrivate.Instance);

    private static readonly MessagePackSerializerOptions GameMessageOptions =
        CreateGameMessageOptions();

    private sealed class ReplayPayload
    {
        public string BattleId { get; set; } = string.Empty;
        public int Version { get; set; }
        public byte[] SpawnMessageBytes { get; set; } = Array.Empty<byte>();
        public byte[] CombatMessageBytes { get; set; } = Array.Empty<byte>();
        public byte[] DespawnMessageBytes { get; set; } = Array.Empty<byte>();
    }

    private sealed record ReplayRow(string BattleId, int Day, string PlayerHero,
                                    string OpponentHero, string Winner,
                                    string PlayerHand, string PlayerSkills,
                                    string OpponentHand, string OpponentSkills);

    private sealed record SnapshotEndpoint(int Side, int Slot, string Kind, string Name)
    {
        // Side/kind/slot is the stable identity across live snapshots and our
        // rebuilt board. Display-name casing differs between the two sources.
        public string Key => $"{Side}/{Kind}/{Slot}";
    }

    private sealed record TriggerPair(string From, string To);
    private sealed record TriggerPathSample(int Seed, HashSet<TriggerPair> Pairs);
    private sealed record TriggerPathScore(int Seed, double Recall, double Precision,
                                           double F1, HashSet<TriggerPair> Pairs);

    private sealed record BuiltSide(Combatant Combatant, int Missing,
                                    Dictionary<string, SnapshotEndpoint> Endpoints);

    private sealed record ObservedPoolTotals(long DamageTaken, long HealingRequested,
                                             long HealingRealized, long ShieldAdded);

    private sealed record ObservedPools(ObservedPoolTotals Player,
                                        ObservedPoolTotals Opponent)
    {
        public ObservedPoolTotals Combined => new(
            Player.DamageTaken + Opponent.DamageTaken,
            Player.HealingRequested + Opponent.HealingRequested,
            Player.HealingRealized + Opponent.HealingRealized,
            Player.ShieldAdded + Opponent.ShieldAdded);
    }

    private sealed record SampleOutput(int Seed, string Winner,
                                       double DamageTaken,
                                       double HealingRequested,
                                       double HealingRealized,
                                       double ShieldAdded);

    private sealed record SnapshotPresentation(JArray Cards,
        Dictionary<string, string> Labels);

    public static int Run(CardRepository repo, string[] args)
    {
        var root = Path.GetFullPath(ArgValue(args, "--bpp-root") ?? DefaultBppRoot);
        var database = Path.Combine(root, "bazaarplusplus.db");
        var replayDirectory = Path.Combine(root, "CombatReplays");
        var sampleCount = ParseInt(args, "--samples", 9, 1, 1000);
        var seedBase = ParseInt(args, "--seed", 12345, 0, int.MaxValue);
        var seedStride = ParseInt(args, "--seed-stride", 7919, 1, int.MaxValue);
        var bridge = ArgValue(args, "--bridge") is { } bridgePath
            ? ReplayBridgeAdapter.Load(bridgePath) : null;
        if (!File.Exists(database) || !Directory.Exists(replayDirectory))
        {
            Console.Error.WriteLine($"no BazaarPlusPlus replay corpus at {root}");
            return 1;
        }

        var rows = ReadRows(database);
        if (int.TryParse(ArgValue(args, "--day"), out var onlyDay))
            rows = rows.Where(row => row.Day == onlyDay).ToList();
        if (args.Contains("--bridge-only", StringComparer.Ordinal))
        {
            if (bridge is null)
            {
                Console.Error.WriteLine("--bridge-only requires --bridge PATH");
                return 1;
            }
            rows = rows.Where(row => bridge.ContainsBattle(row.BattleId)).ToList();
        }
        if (rows.Count == 0)
        {
            Console.Error.WriteLine("BazaarPlusPlus has no battles with opening snapshots");
            return 1;
        }
        var display = DisplayCatalog.Load(repo);

        var reports = new JArray();
        var decodeFailures = new List<string>();
        var matches = 0;
        var serverOutcomesObserved = 0;
        var totalMissing = 0;
        double recallSum = 0, precisionSum = 0;
        double bestPathRecallSum = 0, bestPathPrecisionSum = 0;
        double outputErrorSum = 0;
        var recallCount = 0;
        var precisionCount = 0;
        var outputErrorCount = 0;
        var triggerBestPathBattlesPassing = 0;
        var battlesWithEnoughMatchingOutcomes = 0;
        var bridgeBattlesCompared = 0;
        var bridgeBestSamplesMatched = 0;
        var bridgeUnobservableServerAdjustmentRows = 0;
        var bridgeInputGaps = new HashSet<string>(StringComparer.Ordinal);
        var bridgeFirstDivergenceKinds = new Dictionary<string, int>(StringComparer.Ordinal);
        var replayBattlesNotInBridge = new List<string>();
        const int minimumMatchingOutcomeSamples = 3;

        Console.WriteLine($"{Environment.NewLine}{"天",4} {"服务器",7} {"本地胜/负/平",15} "
                          + $"{"多数",7} {"吻合",6} {"帧数",7} {"卡牌",7} "
                          + $"{"触发召回/精确",15} {"动作覆盖",10}");

        foreach (var row in rows)
        {
            var path = Path.Combine(replayDirectory, row.BattleId + ".payload.mpack.gz");
            if (!File.Exists(path))
            {
                decodeFailures.Add(row.BattleId + ": payload missing");
                continue;
            }

            ReplayPayload payload;
            NetMessageGameSim opening;
            NetMessageCombatSim authoritative;
            try
            {
                payload = ReadPayload(path);
                opening = MessagePackSerializer.Deserialize<NetMessageGameSim>(
                    payload.SpawnMessageBytes, GameMessageOptions);
                authoritative = MessagePackSerializer.Deserialize<NetMessageCombatSim>(
                    payload.CombatMessageBytes, GameMessageOptions);
            }
            catch (Exception exception)
            {
                decodeFailures.Add(row.BattleId + ": " + ExceptionChain(exception));
                continue;
            }

            var serverEndpoints = SnapshotEndpoints(repo, row);
            var presentation = SnapshotCards(repo, display, row);
            var serverPairCounts = ServerTriggerPairCounts(authoritative.Data, serverEndpoints);
            var serverPairs = serverPairCounts.Keys.ToHashSet();
            var serverStats = AggregateStats(authoritative.Data);
            var serverPools = ObservePoolMovement(opening.Data, authoritative.Data);
            var serverObserved = serverPools.Combined;
            var bridgeInputCoverage = new ReplayBridgeAdapter.InputCoverage(
                opening.Data.Player.Attributes.ContainsKey(
                    EPlayerAttributeType.HealthRegen),
                opening.Data.Opponent.Attributes.ContainsKey(
                    EPlayerAttributeType.HealthRegen));
            var serverFinal = FinalPools(opening.Data, authoritative.Data);

            var playerWins = 0;
            var opponentWins = 0;
            var draws = 0;
            var missing = 0;
            var coverage = new Coverage();
            var sampledPairs = new HashSet<TriggerPair>();
            var sampledPairSets = new List<TriggerPathSample>();
            var sampledPairCounts = new Dictionary<TriggerPair, long>();
            var sampledUses = new Dictionary<string, long>(StringComparer.Ordinal);
            var sampledSourceOutput = new Dictionary<string, Dictionary<string, long>>(
                StringComparer.Ordinal);
            var sampledSidePools = new long[2, 4]; // damage, realized heal, shield, requested heal
            var sampleOutputs = new List<SampleOutput>();
            var sampleRuns = new JArray();
            var bridgeComparisons = new List<ReplayBridgeAdapter.Comparison>();
            var representativeEvents = new JArray();
            var representativeInteractions = new JArray();
            double directDamage = 0, shield = 0, heal = 0, requestedHealing = 0,
                   regen = 0, uses = 0;
            double playerFinalHp = 0, opponentFinalHp = 0;
            double elapsedMs = 0;

            for (var sample = 0; sample < sampleCount; sample++)
            {
                var player = BuildSide(repo, row.PlayerHand, row.PlayerSkills,
                                       opening.Data.Player.Attributes,
                                       ECombatantId.Player, row.PlayerHero);
                var opponent = BuildSide(repo, row.OpponentHand, row.OpponentSkills,
                                         opening.Data.Opponent.Attributes,
                                         ECombatantId.Opponent, row.OpponentHero);
                missing = Math.Max(missing, player.Missing + opponent.Missing);
                var seed = unchecked(seedBase + sample * seedStride);
                var engine = new CombatEngine(new RunContext
                {
                    Day = opening.Data.Run.Day > 0 ? opening.Data.Run.Day : (uint)row.Day,
                    Player = player.Combatant,
                    Opponent = opponent.Combatant,
                }, new CombatRules(), seed);
                engine.CalibrateAuraResolvedOpeningSnapshot();
                var result = engine.Run();
                var bridgeComparison = bridge is not null
                                       && bridge.ContainsBattle(row.BattleId)
                    ? bridge.Compare(row.BattleId, seed, result,
                                     bridgeInputCoverage) : null;
                if (bridgeComparison is not null)
                    bridgeComparisons.Add(bridgeComparison);

                coverage.MergeFrom(result.Coverage);
                if (result.Winner == "Player") playerWins++;
                else if (result.Winner == "Opponent") opponentWins++;
                else draws++;

                var runDamage = result.Events
                    .Where(e => e.Kind is "damage" or "unblockable").Sum(e => (double)e.Amount);
                var runShield = result.Events.Where(e => e.Kind == "shield")
                    .Sum(e => (double)e.Amount);
                var runHeal = result.Events.Where(e => e.Kind == "heal")
                    .Sum(e => (double)e.Amount);
                var runRequestedHealing = result.PlayerOutput.GetValueOrDefault("heal")
                                        + result.OpponentOutput.GetValueOrDefault("heal")
                                        + result.PlayerOutput.GetValueOrDefault("regen")
                                        + result.OpponentOutput.GetValueOrDefault("regen");
                sampleOutputs.Add(new SampleOutput(seed, result.Winner, runDamage,
                    runRequestedHealing, runHeal, runShield));

                // Compare realized pool movement to the authoritative frame
                // updates. Per-card CardStats and our source ledgers use different
                // accounting for overkill, DoT and multicast, so mixing them would
                // manufacture a large error even when the pools moved identically.
                directDamage += runDamage;
                shield += runShield;
                heal += runHeal;
                requestedHealing += runRequestedHealing;
                sampledSidePools[0, 3] += result.PlayerOutput.GetValueOrDefault("heal")
                                        + result.PlayerOutput.GetValueOrDefault("regen");
                sampledSidePools[1, 3] += result.OpponentOutput.GetValueOrDefault("heal")
                                        + result.OpponentOutput.GetValueOrDefault("regen");
                regen += result.PlayerOutput.GetValueOrDefault("regen")
                         + result.OpponentOutput.GetValueOrDefault("regen");
                uses += result.Events.Count(e => e.Kind == "use");
                playerFinalHp += player.Combatant.Health;
                opponentFinalHp += opponent.Combatant.Health;
                elapsedMs += result.ElapsedMs;

                foreach (var use in result.Events.Where(e => e.Kind == "use" && e.Slot >= 0))
                {
                    var key = $"{use.Side}/item/{use.Slot}";
                    sampledUses[key] = sampledUses.GetValueOrDefault(key) + 1;
                }
                foreach (var e in result.Events)
                {
                    if (e.Side is < 0 or > 1) continue;
                    if (e.Kind is "damage" or "unblockable") sampledSidePools[e.Side, 0] += e.Amount;
                    else if (e.Kind == "heal") sampledSidePools[e.Side, 1] += e.Amount;
                    else if (e.Kind == "shield") sampledSidePools[e.Side, 2] += e.Amount;
                }
                foreach (var interaction in result.Interactions.Where(e =>
                             e.Kind is "damage" or "shield" or "heal" or "heal-requested"))
                {
                    var sourceKey = EndpointKey(interaction.Source);
                    if (!sampledSourceOutput.TryGetValue(sourceKey, out var values))
                        sampledSourceOutput[sourceKey] = values = new Dictionary<string, long>();
                    values[interaction.Kind] = values.GetValueOrDefault(interaction.Kind)
                                                   + interaction.Amount;
                }

                var runPairGroups = result.Interactions.Where(e => e.Kind == "trigger"
                             && e.Source.Kind is "item" or "skill"
                             && e.Target.Kind is "item" or "skill"
                             && EndpointKey(e.Source) != EndpointKey(e.Target))
                             .GroupBy(e => new TriggerPair(EndpointKey(e.Source),
                                                          EndpointKey(e.Target)))
                             .ToList();
                var runPairs = runPairGroups.Select(group => group.Key).ToHashSet();
                sampledPairSets.Add(new TriggerPathSample(seed, runPairs));
                foreach (var group in runPairGroups)
                {
                    sampledPairs.Add(group.Key);
                    sampledPairCounts[group.Key] = sampledPairCounts.GetValueOrDefault(group.Key)
                                                       + group.Count();
                }
                var sampleRun = new JObject
                {
                    ["seed"] = seed,
                    ["winner"] = result.Winner,
                    ["elapsedMs"] = result.ElapsedMs,
                    ["playerHp"] = player.Combatant.Health,
                    ["playerShield"] = player.Combatant.Shield,
                    ["opponentHp"] = opponent.Combatant.Health,
                    ["opponentShield"] = opponent.Combatant.Shield,
                    ["uses"] = result.Events.Count(e => e.Kind == "use"),
                    ["damageTaken"] = Round(runDamage),
                    ["healingRequested"] = Round(runRequestedHealing),
                    ["healingRealized"] = Round(runHeal),
                    ["shieldAdded"] = Round(runShield),
                    ["firstUseMsByCard"] = FirstUseTimesJson(
                        result.Events, presentation.Labels, "use"),
                    ["firstCritMsByCard"] = FirstUseTimesJson(
                        result.Events, presentation.Labels, "crit"),
                    ["openingFreezeTargets"] = OpeningStatusTargetsJson(
                        result.Interactions, "Freeze", presentation.Labels),
                    ["openingSlowTargets"] = OpeningStatusTargetsJson(
                        result.Interactions, "Slow", presentation.Labels),
                };
                if (bridgeComparison is not null)
                    sampleRun["bridge"] = bridgeComparison.ToJson();
                sampleRuns.Add(sampleRun);
                if (sample == 0)
                {
                    foreach (var e in result.Events)
                    {
                        var key = e.Slot >= 0 ? $"{e.Side}/item/{e.Slot}" : null;
                        representativeEvents.Add(new JObject
                        {
                            ["ms"] = e.Ms,
                            ["kind"] = e.Kind,
                            ["side"] = e.Side,
                            ["slot"] = e.Slot,
                            ["name"] = key is null
                                ? e.Detail : presentation.Labels.GetValueOrDefault(key, e.Detail),
                            ["amount"] = e.Amount,
                            ["detail"] = e.Detail,
                        });
                    }
                    foreach (var e in result.Interactions)
                    {
                        var sourceKey = EndpointKey(e.Source);
                        var targetKey = EndpointKey(e.Target);
                        representativeInteractions.Add(new JObject
                        {
                            ["ms"] = e.Ms,
                            ["kind"] = e.Kind,
                            ["source"] = presentation.Labels.GetValueOrDefault(sourceKey,
                                e.Source.Name),
                            ["target"] = presentation.Labels.GetValueOrDefault(targetKey,
                                TranslatePool(e.Target.Name)),
                            ["sourceKey"] = sourceKey,
                            ["targetKey"] = targetKey,
                            ["amount"] = e.Amount,
                            ["detail"] = e.Detail,
                        });
                    }
                }
            }

            totalMissing += missing;
            var majority = Majority(playerWins, opponentWins, draws);
            var match = string.Equals(majority, row.Winner, StringComparison.OrdinalIgnoreCase);
            if (match) matches++;
            var serverOutcomeObserved = row.Winner switch
            {
                "Player" => playerWins > 0,
                "Opponent" => opponentWins > 0,
                "Draw" => draws > 0,
                _ => false,
            };
            if (serverOutcomeObserved) serverOutcomesObserved++;
            var intersection = serverPairs.Intersect(sampledPairs).Count();
            var recall = serverPairs.Count == 0 ? (double?)null
                : 100.0 * intersection / serverPairs.Count;
            var precision = sampledPairs.Count == 0 ? (double?)null
                : 100.0 * intersection / sampledPairs.Count;
            if (recall.HasValue) { recallSum += recall.Value; recallCount++; }
            if (precision.HasValue) { precisionSum += precision.Value; precisionCount++; }
            var bestPath = sampledPairSets
                .Select(sample => ScoreTriggerPath(sample, serverPairs))
                .OrderByDescending(score => score.F1)
                .ThenByDescending(score => score.Recall)
                .ThenByDescending(score => score.Precision)
                .First();
            bestPathRecallSum += bestPath.Recall;
            bestPathPrecisionSum += bestPath.Precision;
            if (bestPath.Recall >= 90 && bestPath.Precision >= 90)
                triggerBestPathBattlesPassing++;

            var averageDirectDamage = directDamage / sampleCount;
            var averageShield = shield / sampleCount;
            var averageHeal = heal / sampleCount;
            var averageRequestedHealing = requestedHealing / sampleCount;
            var averageRegen = regen / sampleCount;
            var matchingOutcomeOutputs = sampleOutputs.Where(output =>
                    string.Equals(output.Winner, row.Winner,
                        StringComparison.OrdinalIgnoreCase))
                .ToList();
            var hasEnoughMatchingOutcomes = matchingOutcomeOutputs.Count
                                            >= minimumMatchingOutcomeSamples;
            if (hasEnoughMatchingOutcomes) battlesWithEnoughMatchingOutcomes++;
            var outputErrors = new Dictionary<string, double?>
            {
                ["damage"] = RelativeErrorPercent(
                    averageDirectDamage, serverObserved.DamageTaken),
                ["shield"] = RelativeErrorPercent(
                    averageShield, serverObserved.ShieldAdded),
                ["heal"] = RelativeErrorPercent(
                    averageHeal, serverObserved.HealingRealized),
            };
            var distributionFitErrors = new Dictionary<string, double?>
            {
                ["damage"] = hasEnoughMatchingOutcomes
                    ? DistributionFitErrorPercent(
                        matchingOutcomeOutputs.Select(output => output.DamageTaken),
                        serverObserved.DamageTaken) : null,
                ["shield"] = hasEnoughMatchingOutcomes
                    ? DistributionFitErrorPercent(
                        matchingOutcomeOutputs.Select(output => output.ShieldAdded),
                        serverObserved.ShieldAdded) : null,
                ["heal"] = hasEnoughMatchingOutcomes
                    ? DistributionFitErrorPercent(
                        matchingOutcomeOutputs.Select(output => output.HealingRealized),
                        serverObserved.HealingRealized) : null,
            };
            foreach (var error in distributionFitErrors.Values.Where(value => value.HasValue))
            {
                outputErrorSum += error!.Value;
                outputErrorCount++;
            }

            var bestBridgeComparison = bridgeComparisons
                .OrderByDescending(comparison => comparison.Matched)
                .ThenByDescending(comparison => comparison.FirstDivergenceFrame)
                .ThenByDescending(comparison =>
                    comparison.MatchedConstraintsBeforeDivergence)
                .ThenBy(comparison => comparison.Seed)
                .FirstOrDefault();
            JObject? bridgeComparisonJson = null;
            if (bestBridgeComparison is not null)
            {
                bridgeBattlesCompared++;
                bridgeUnobservableServerAdjustmentRows +=
                    bestBridgeComparison.UnobservableServerAdjustmentRows;
                foreach (var gap in bestBridgeComparison.InputGaps)
                    bridgeInputGaps.Add(gap);
                if (bestBridgeComparison.Matched) bridgeBestSamplesMatched++;
                else
                {
                    var kind = bestBridgeComparison.FirstDivergence!.Kind;
                    bridgeFirstDivergenceKinds[kind] =
                        bridgeFirstDivergenceKinds.GetValueOrDefault(kind) + 1;
                }
                bridgeComparisonJson = new JObject
                {
                    ["schema"] = ReplayBridgeAdapter.Schema,
                    ["source"] = bridge!.SourcePath,
                    ["mode"] = "read-only outcome comparison; no seed or target injection",
                    ["selection"] = "latest first divergence, then largest matched prefix",
                    ["bestSample"] = bestBridgeComparison.ToJson(),
                };
            }
            else if (bridge is not null)
            {
                replayBattlesNotInBridge.Add(row.BattleId);
                bridgeComparisonJson = new JObject
                {
                    ["schema"] = ReplayBridgeAdapter.Schema,
                    ["source"] = bridge.SourcePath,
                    ["status"] = "not-in-bridge",
                    ["battleId"] = row.BattleId,
                };
            }

            var cardCount = serverEndpoints.Count;
            Console.WriteLine($"{row.Day,4} {WinnerLabel(row.Winner),7} "
                              + $"{playerWins + "/" + opponentWins + "/" + draws,15} "
                              + $"{WinnerLabel(majority),7} {(match ? "是" : "否"),6} "
                              + $"{authoritative.Data.Frames.Count,7} "
                              + $"{cardCount - missing + "/" + cardCount,7} "
                              + $"{Percent(bestPath.Recall) + "/" + Percent(bestPath.Precision),15} "
                              + $"{(coverage.IsClean ? "完整" : "部分"),10}");
            if (bestBridgeComparison is not null)
                Console.WriteLine(bestBridgeComparison.Matched
                    ? $"     结果桥：seed {bestBridgeComparison.Seed} 全约束吻合"
                    : $"     结果桥：seed {bestBridgeComparison.Seed} 首分叉 "
                      + $"frame {bestBridgeComparison.FirstDivergence!.Frame} "
                      + $"{bestBridgeComparison.FirstDivergence.Kind}；"
                      + $"此前吻合 {bestBridgeComparison.MatchedConstraintsBeforeDivergence} 条");

            reports.Add(new JObject
            {
                ["battleId"] = row.BattleId,
                ["day"] = row.Day,
                ["payloadVersion"] = payload.Version,
                ["serverWinner"] = row.Winner,
                ["serverWinnerFromPayload"] = authoritative.Data.Winner.ToString(),
                ["serverFrameCount"] = authoritative.Data.Frames.Count,
                ["serverTimeline"] = ServerTimelineJson(
                    authoritative.Data, serverEndpoints, presentation.Labels),
                ["bridgeComparison"] = bridgeComparisonJson,
                ["cards"] = presentation.Cards,
                ["openingAttributes"] = new JObject
                {
                    ["player"] = PlayerAttributesJson(opening.Data.Player.Attributes),
                    ["opponent"] = PlayerAttributesJson(opening.Data.Opponent.Attributes),
                },
                ["serverFinal"] = new JObject
                {
                    ["playerHp"] = serverFinal.PlayerHp,
                    ["playerShield"] = serverFinal.PlayerShield,
                    ["opponentHp"] = serverFinal.OpponentHp,
                    ["opponentShield"] = serverFinal.OpponentShield,
                },
                ["simulation"] = new JObject
                {
                    ["samples"] = sampleCount,
                    ["playerWins"] = playerWins,
                    ["opponentWins"] = opponentWins,
                    ["draws"] = draws,
                    ["majorityWinner"] = majority,
                    ["majorityMatches"] = match,
                    ["serverOutcomeObserved"] = serverOutcomeObserved,
                    ["matchingOutcomeSamples"] = matchingOutcomeOutputs.Count,
                    ["minimumMatchingOutcomeSamples"] = minimumMatchingOutcomeSamples,
                    ["averagePlayerFinalHp"] = Round(playerFinalHp / sampleCount),
                    ["averageOpponentFinalHp"] = Round(opponentFinalHp / sampleCount),
                    ["averageDirectDamage"] = Round(averageDirectDamage),
                    ["averageShield"] = Round(averageShield),
                    ["averageHeal"] = Round(averageHeal),
                    ["averageRequestedHealing"] = Round(averageRequestedHealing),
                    ["averageRegen"] = Round(averageRegen),
                    ["averageUses"] = Round(uses / sampleCount),
                    ["averageElapsedMs"] = Round(elapsedMs / sampleCount),
                    ["runs"] = sampleRuns,
                    ["outputDistribution"] = new JObject
                    {
                        ["allSamples"] = OutputDistributionJson(
                            sampleOutputs, serverObserved),
                        ["matchingServerOutcome"] = OutputDistributionJson(
                            matchingOutcomeOutputs, serverObserved),
                    },
                    ["representativeEvents"] = representativeEvents,
                    ["representativeInteractions"] = representativeInteractions,
                    ["poolMovementBySide"] = SimulationPoolsJson(sampledSidePools,
                                                                  sampleCount),
                    ["cardActivity"] = SimulationCardActivityJson(
                        serverEndpoints, presentation.Labels, sampledUses,
                        sampledSourceOutput, sampleCount),
                },
                ["serverStats"] = StatsJson(serverStats),
                ["serverCardStats"] = ServerCardStatsJson(
                    authoritative.Data, serverEndpoints, presentation.Labels),
                ["serverObservedPoolMovement"] = new JObject
                {
                    ["damageTaken"] = serverObserved.DamageTaken,
                    ["healingRequested"] = serverObserved.HealingRequested,
                    ["healingRealized"] = serverObserved.HealingRealized,
                    ["shieldAdded"] = serverObserved.ShieldAdded,
                    ["bySide"] = ServerPoolsJson(serverPools),
                },
                ["outputRelativeErrorPercent"] = new JObject
                {
                    ["note"] = "仅保留作诊断：本地所有种子的算术均值与服务端单次随机结果比较，不参与迁移门禁",
                    ["damage"] = NullableNumber(outputErrors["damage"]),
                    ["shield"] = NullableNumber(outputErrors["shield"]),
                    ["heal"] = NullableNumber(outputErrors["heal"]),
                },
                ["matchingOutcomeDistributionFitErrorPercent"] = new JObject
                {
                    ["note"] = "服务端值到本地同胜负样本第10至第90百分位区间的距离；落在区间内为0",
                    ["damage"] = NullableNumber(distributionFitErrors["damage"]),
                    ["shield"] = NullableNumber(distributionFitErrors["shield"]),
                    ["heal"] = NullableNumber(distributionFitErrors["heal"]),
                },
                ["mapping"] = new JObject
                {
                    ["snapshotCards"] = cardCount,
                    ["missingCards"] = missing,
                },
                ["triggerPairs"] = new JObject
                {
                    ["serverUnique"] = serverPairs.Count,
                    ["simulationUnique"] = sampledPairs.Count,
                    ["intersection"] = intersection,
                    ["unionRecallPercent"] = recall.HasValue ? Round(recall.Value) : null,
                    ["unionPrecisionPercent"] = precision.HasValue ? Round(precision.Value) : null,
                    ["unionNote"] = "所有随机样本的边集合并，只用于发现服务器边是否可达，不参与迁移门禁",
                    ["bestMatchingSample"] = new JObject
                    {
                        ["seed"] = bestPath.Seed,
                        ["recallPercent"] = Round(bestPath.Recall),
                        ["precisionPercent"] = Round(bestPath.Precision),
                        ["f1Percent"] = Round(bestPath.F1),
                        ["serverOnly"] = PairArray(serverPairs.Except(bestPath.Pairs)),
                        ["simulationOnly"] = PairArray(bestPath.Pairs.Except(serverPairs)),
                    },
                    ["server"] = PairArray(serverPairs),
                    ["simulation"] = PairArray(sampledPairs),
                    ["serverOnly"] = PairArray(serverPairs.Except(sampledPairs)),
                    ["simulationOnly"] = PairArray(sampledPairs.Except(serverPairs)),
                    ["countComparison"] = PairCountComparisonJson(
                        serverPairCounts, sampledPairCounts, sampleCount,
                        presentation.Labels),
                },
                ["coverage"] = coverage.Report(),
                ["coverageClean"] = coverage.IsClean,
            });
        }

        var decoded = reports.Count;
        var averageRecall = recallCount == 0 ? (double?)null : recallSum / recallCount;
        var averagePrecision = precisionCount == 0 ? (double?)null : precisionSum / precisionCount;
        var averageBestPathRecall = decoded == 0 ? (double?)null
            : bestPathRecallSum / decoded;
        var averageBestPathPrecision = decoded == 0 ? (double?)null
            : bestPathPrecisionSum / decoded;
        var averageDistributionFitError = outputErrorCount == 0
            ? (double?)null : outputErrorSum / outputErrorCount;
        var allCoverageClean = reports.OfType<JObject>()
            .All(report => (bool?)report["coverageClean"] == true);
        var migrationChecks = new JObject
        {
            ["allRecordedReplaysDecoded"] = decoded > 0 && decoded == rows.Count,
            ["allCardsMapped"] = totalMissing == 0,
            ["allCoverageClean"] = allCoverageClean,
            ["serverOutcomeObservedAllBattles"] = decoded > 0
                                                     && serverOutcomesObserved == decoded,
            ["atLeastThreeMatchingOutcomeSamplesAllBattles"] = decoded > 0
                && battlesWithEnoughMatchingOutcomes == decoded,
            ["bestTriggerPathAtLeast90PercentAllBattles"] = decoded > 0
                && triggerBestPathBattlesPassing == decoded,
            ["matchingOutcomeDistributionFitErrorAtMost25Percent"] =
                averageDistributionFitError <= 25,
        };
        var migrationFailures = new JArray();
        AddFailure(migrationFailures, !(bool)migrationChecks["allRecordedReplaysDecoded"]!,
            "并非所有已记录回放都能解码");
        AddFailure(migrationFailures, !(bool)migrationChecks["allCardsMapped"]!,
            "开场快照仍有卡牌无法映射");
        AddFailure(migrationFailures, !(bool)migrationChecks["allCoverageClean"]!,
            "至少一场回放命中了未实现规则");
        AddFailure(migrationFailures,
            !(bool)migrationChecks["serverOutcomeObservedAllBattles"]!,
            $"服务端胜负只在本地随机样本中出现 {serverOutcomesObserved}/{decoded} 场");
        AddFailure(migrationFailures,
            !(bool)migrationChecks["atLeastThreeMatchingOutcomeSamplesAllBattles"]!,
            $"只有 {battlesWithEnoughMatchingOutcomes}/{decoded} 场至少采到 "
            + $"{minimumMatchingOutcomeSamples} 个与服务端同胜负的样本，分布不足以校准");
        AddFailure(migrationFailures,
            !(bool)migrationChecks["bestTriggerPathAtLeast90PercentAllBattles"]!,
            $"只有 {triggerBestPathBattlesPassing}/{decoded} 场能找到召回率和精确率均至少 90% 的单一样本触发路径");
        AddFailure(migrationFailures, averageDistributionFitError.HasValue
            && !(bool)migrationChecks["matchingOutcomeDistributionFitErrorAtMost25Percent"]!,
            $"同胜负样本输出分布偏差 {Percent(averageDistributionFitError)} 高于 25%");
        var migrationReady = migrationFailures.Count == 0;
        var summary = new JObject
        {
            ["sourceDatabase"] = database,
            ["replayDirectory"] = replayDirectory,
            ["recordedBattles"] = rows.Count,
            ["decodedBattles"] = decoded,
            ["decodeFailures"] = new JArray(decodeFailures),
            ["samplesPerBattle"] = sampleCount,
            ["majorityWinnerMatches"] = matches,
            ["majorityWinnerMatchPercent"] = decoded == 0 ? 0 : Round(100.0 * matches / decoded),
            ["serverOutcomeObservedBattles"] = serverOutcomesObserved,
            ["serverOutcomeObservedPercent"] = decoded == 0 ? 0
                : Round(100.0 * serverOutcomesObserved / decoded),
            ["battlesWithAtLeastThreeMatchingOutcomeSamples"] =
                battlesWithEnoughMatchingOutcomes,
            ["averageBestTriggerPathRecallPercent"] = NullableNumber(averageBestPathRecall),
            ["averageBestTriggerPathPrecisionPercent"] = NullableNumber(averageBestPathPrecision),
            ["unionTriggerRecallPercent"] = NullableNumber(averageRecall),
            ["unionTriggerPrecisionPercent"] = NullableNumber(averagePrecision),
            ["matchingOutcomeDistributionFitErrorPercent"] =
                NullableNumber(averageDistributionFitError),
            ["missingCards"] = totalMissing,
            ["migrationReady"] = migrationReady,
            ["migrationGate"] = migrationChecks,
            ["migrationBlockers"] = migrationFailures,
            ["gameData"] = repo.SourcePath,
            ["replayBridge"] = bridge is null
                ? new JObject { ["enabled"] = false }
                : new JObject
                {
                    ["enabled"] = true,
                    ["schema"] = ReplayBridgeAdapter.Schema,
                    ["source"] = bridge.SourcePath,
                    ["bridgeBattles"] = bridge.BattleCount,
                    ["comparedBattles"] = bridgeBattlesCompared,
                    ["bestSamplesMatchedAllConstraints"] = bridgeBestSamplesMatched,
                    ["bestSampleFirstDivergenceKinds"] = JObject.FromObject(
                        bridgeFirstDivergenceKinds),
                    ["unobservableServerAdjustmentRows"] =
                        bridgeUnobservableServerAdjustmentRows,
                    ["inputGaps"] = new JArray(bridgeInputGaps.OrderBy(
                        value => value, StringComparer.Ordinal)),
                    ["replayBattlesNotInBridge"] = new JArray(
                        replayBattlesNotInBridge),
                    ["bridgeBattlesNotInReplay"] = new JArray(
                        bridge.BattleIds.Except(rows.Select(row => row.BattleId),
                            StringComparer.Ordinal).OrderBy(value => value,
                                StringComparer.Ordinal)),
                    ["affectsMigrationGate"] = false,
                },
        };
        var output = new JObject { ["summary"] = summary, ["battles"] = reports };
        if (ArgValue(args, "--json") is { } jsonPath)
        {
            var fullPath = Path.GetFullPath(jsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, output.ToString(Formatting.Indented));
            Console.WriteLine($"audit payload written to {fullPath}");
        }

        Console.WriteLine($"{Environment.NewLine}真实回放审计：解码 {decoded}/{rows.Count}，"
                          + $"多数胜负吻合 {matches}/{decoded}，"
                          + $"最佳触发路径平均召回 {Percent(averageBestPathRecall)}，"
                          + $"平均精确 {Percent(averageBestPathPrecision)}，"
                          + $"缺卡 {totalMissing}");
        Console.WriteLine($"迁移闸门：{(migrationReady ? "允许" : "关闭")}");
        foreach (var failure in migrationFailures) Console.WriteLine("  " + failure);
        foreach (var failure in decodeFailures) Console.WriteLine("  " + failure);
        // A blocked migration gate is an audit finding, not a command failure.
        // Non-zero remains reserved for an unreadable/incomplete calibration corpus.
        return decoded == rows.Count && totalMissing == 0 ? 0 : 2;
    }

    private static List<ReplayRow> ReadRows(string database)
    {
        var rows = new List<ReplayRow>();
        // BazaarPlusPlus keeps its database under the game directory. On Windows
        // the live file can reject even a read-only SQLite handle, so query an
        // exact temporary snapshot. The source database is never opened for write.
        var snapshotDirectory = Path.Combine(Path.GetTempPath(),
            "bazaar-sandbox-replay-audit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(snapshotDirectory);
        var snapshot = Path.Combine(snapshotDirectory, "bazaarplusplus.db");
        File.Copy(database, snapshot, true);
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = snapshot,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            using (var connection = new SqliteConnection(builder.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT b.battle_id, COALESCE(b.day, 0), COALESCE(b.player_hero, ''),
                           COALESCE(b.opponent_hero, ''), COALESCE(b.winner_combatant_id, ''),
                           s.player_hand_json, s.player_skills_json,
                           s.opponent_hand_json, s.opponent_skills_json
                    FROM battles b
                    JOIN battle_snapshots s ON s.battle_id = b.battle_id
                    WHERE b.has_local_payload = 1
                    ORDER BY b.recorded_at_utc
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    rows.Add(new ReplayRow(reader.GetString(0), reader.GetInt32(1),
                        reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.GetString(5), reader.GetString(6), reader.GetString(7),
                        reader.GetString(8)));
            }
        }
        finally
        {
            if (Directory.Exists(snapshotDirectory))
                Directory.Delete(snapshotDirectory, true);
        }
        return rows;
    }

    private static ReplayPayload ReadPayload(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gzip.CopyTo(buffer);
        return MessagePackSerializer.Deserialize<ReplayPayload>(buffer.ToArray(), PayloadOptions);
    }

    private static MessagePackSerializerOptions CreateGameMessageOptions()
    {
        // BazaarGameShared contains source-generated formatters for its union
        // interfaces, but the generated resolver is internal. The Unity client
        // registers it during bootstrap; a standalone console must prepend the
        // same resolver explicitly.
        var resolverType = typeof(NetMessageGameSim).Assembly.GetType(
            "MessagePack.GeneratedMessagePackResolver", throwOnError: true)!;
        var generated = (IFormatterResolver)(resolverType.GetField("Instance",
            BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("Bazaar generated resolver is unavailable"));
        return MessagePackConfig.Options.WithResolver(
            CompositeResolver.Create(generated, StandardResolver.Instance));
    }

    private static BuiltSide BuildSide(CardRepository repo, string handJson,
                                       string skillJson,
                                       Dictionary<EPlayerAttributeType, int> attributes,
                                       ECombatantId id, string heroName)
    {
        var side = NewCombatant(attributes, id, heroName);
        var endpoints = new Dictionary<string, SnapshotEndpoint>(StringComparer.Ordinal);
        var missing = 0;
        var itemIndex = 0;
        foreach (var entry in Items(handJson))
        {
            var slot = Enum.TryParse((string?)entry["socket"], true,
                                     out EContainerSocketId parsedSocket)
                ? (int)parsedSocket : itemIndex;
            if (!TryBuildCard(repo, entry, skill: false, slot, side, out var card))
            {
                missing++;
                continue;
            }
            side.HandInventory.AddItem(card!, (EContainerSocketId)slot, true);
            AddEndpoint(endpoints, entry, id, slot, "item", card!.Name);
            itemIndex++;
        }

        var skillIndex = 0;
        foreach (var entry in Items(skillJson))
        {
            if (!TryBuildCard(repo, entry, skill: true, skillIndex, side, out var card))
            {
                missing++;
                continue;
            }
            side.Skills.Add(card!);
            AddEndpoint(endpoints, entry, id, 100 + skillIndex, "skill", card!.Name);
            skillIndex++;
        }
        return new BuiltSide(side, missing, endpoints);
    }

    private static Combatant NewCombatant(Dictionary<EPlayerAttributeType, int> attributes,
                                           ECombatantId id, string heroName)
    {
        Enum.TryParse(heroName, true, out EHero hero);
        var openingHealth = attributes.GetValueOrDefault(EPlayerAttributeType.Health);
        var openingHealthMax = attributes.GetValueOrDefault(
            EPlayerAttributeType.HealthMax, openingHealth > 0 ? openingHealth : 1);
        var side = new Combatant
        {
            CombatantId = id,
            Hero = hero,
            Label = id.ToString(),
            HealthMax = openingHealthMax,
            Health = attributes.GetValueOrDefault(EPlayerAttributeType.Health,
                       openingHealthMax),
            Shield = attributes.GetValueOrDefault(EPlayerAttributeType.Shield),
            Burn = attributes.GetValueOrDefault(EPlayerAttributeType.Burn),
            Poison = attributes.GetValueOrDefault(EPlayerAttributeType.Poison),
            Regen = attributes.GetValueOrDefault(EPlayerAttributeType.HealthRegen),
            Tempo = attributes.GetValueOrDefault(EPlayerAttributeType.Tempo),
            // These are optional thresholds. Dictionary.GetValueOrDefault
            // turned an omitted player-side field into an explicit zero;
            // AddRage then clamped that to 1 and a 3-Rage skill immediately
            // enraged the player. Missing means use the engine defaults.
            RageMax = attributes.TryGetValue(EPlayerAttributeType.RageMax,
                out var rageMax) ? rageMax : null,
            EnragedDurationMaxMs = attributes.TryGetValue(
                EPlayerAttributeType.EnragedDurationMax, out var enragedDuration)
                    ? enragedDuration : null,
        };
        foreach (var (type, value) in attributes)
            if (type is not EPlayerAttributeType.Health and not EPlayerAttributeType.HealthMax
                and not EPlayerAttributeType.Shield and not EPlayerAttributeType.Burn
                and not EPlayerAttributeType.Poison and not EPlayerAttributeType.HealthRegen
                and not EPlayerAttributeType.Tempo)
                side.Extra[type] = value;
        return side;
    }

    private static bool TryBuildCard(CardRepository repo, JObject entry, bool skill,
                                     int slot, Combatant owner, out CardInstance? card)
    {
        card = null;
        if (!Guid.TryParse((string?)entry["template_id"], out var id)) return false;
        TCardBase? template = skill
            ? repo.Skills.GetValueOrDefault(id)
            : repo.Items.GetValueOrDefault(id);
        if (template is null) return false;
        var tier = Enum.TryParse((string?)entry["tier"], true, out ETier parsedTier)
            ? parsedTier : ETier.Bronze;
        EEnchantmentType? enchantment = !skill
            && Enum.TryParse((string?)entry["enchant"], true,
                             out EEnchantmentType parsedEnchantment)
                ? parsedEnchantment : null;
        card = new CardInstance(template, tier, enchantment, (EContainerSocketId)slot)
        {
            Owner = owner,
        };
        var knownAttributes = card.KnownAttributes.ToHashSet();
        int? ammo = null;
        foreach (var property in (entry["attributes"] as JObject)?.Properties()
                                 ?? Enumerable.Empty<JProperty>())
            if (Enum.TryParse(property.Name, true, out ECardAttributeType type)
                && property.Value.Type == JTokenType.Integer)
            {
                var value = property.Value.Value<int>();
                if (type == ECardAttributeType.Ammo)
                {
                    if (card.HasAmmoAttribute) ammo = value;
                    continue;
                }
                // BPP writes a common zero-filled presentation schema for every
                // card. Attribute presence has gameplay meaning (especially
                // AmmoMax), so an absent zero must not create a new attribute.
                if (value != 0 || knownAttributes.Contains(type))
                    card.Override(type, value);
            }
        if (ammo.HasValue) card.Ammo = ammo.Value;

        if (entry["tags"] is JArray tags)
        {
            card.BaseTags.Clear();
            card.Tags.Clear();
            foreach (var tag in tags.Values<string>())
                if (Enum.TryParse(tag, true, out ECardTag parsedTag))
                {
                    card.BaseTags.Add(parsedTag);
                    card.Tags.Add(parsedTag);
                }
        }
        return true;
    }

    private static IEnumerable<JObject> Items(string json)
        => (JObject.Parse(json)["items"] as JArray ?? new JArray()).OfType<JObject>();

    private static SnapshotPresentation SnapshotCards(CardRepository repo,
                                                        DisplayCatalog display,
                                                        ReplayRow row)
    {
        var cards = new JArray();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        AddSnapshotCards(cards, labels, repo, display, row.PlayerHand,
                         ECombatantId.Player, "item");
        AddSnapshotCards(cards, labels, repo, display, row.PlayerSkills,
                         ECombatantId.Player, "skill");
        AddSnapshotCards(cards, labels, repo, display, row.OpponentHand,
                         ECombatantId.Opponent, "item");
        AddSnapshotCards(cards, labels, repo, display, row.OpponentSkills,
                         ECombatantId.Opponent, "skill");
        return new SnapshotPresentation(cards, labels);
    }

    private static void AddSnapshotCards(JArray cards, Dictionary<string, string> labels,
                                         CardRepository repo, DisplayCatalog display,
                                         string json, ECombatantId side, string kind)
    {
        var index = 0;
        foreach (var entry in Items(json))
        {
            var slot = kind == "item"
                       && Enum.TryParse((string?)entry["socket"], true,
                                        out EContainerSocketId parsed)
                ? (int)parsed : 100 + index;
            var key = $"{(int)side}/{kind}/{slot}";
            TCardBase? template = null;
            if (Guid.TryParse((string?)entry["template_id"], out var id))
                template = kind == "skill" ? repo.Skills.GetValueOrDefault(id)
                                           : repo.Items.GetValueOrDefault(id);
            var internalName = template?.InternalName ?? (string?)entry["name"] ?? "?";
            var name = template is null ? internalName : display.Name(template);
            labels[key] = name;

            var attributes = new JObject();
            foreach (var property in (entry["attributes"] as JObject)?.Properties()
                                     ?? Enumerable.Empty<JProperty>())
                if (property.Value.Type == JTokenType.Integer
                    && property.Value.Value<long>() != 0)
                    attributes[property.Name] = property.Value.DeepClone();

            cards.Add(new JObject
            {
                ["key"] = key,
                ["instanceId"] = (string?)entry["instance_id"],
                ["side"] = (int)side,
                ["sideName"] = side == ECombatantId.Player ? "玩家" : "对手",
                ["slot"] = slot,
                ["kind"] = kind,
                ["name"] = name,
                ["internalName"] = internalName,
                ["tier"] = (string?)entry["tier"],
                ["enchantment"] = (string?)entry["enchant"],
                ["art"] = kind == "item" ? display.ArtDataUri(internalName) : null,
                ["attributes"] = attributes,
                ["tags"] = entry["tags"]?.DeepClone() ?? new JArray(),
            });
            index++;
        }
    }

    private static JArray ServerCardStatsJson(CombatSim combat,
        Dictionary<string, SnapshotEndpoint> endpoints,
        Dictionary<string, string> labels)
    {
        var result = new JArray();
        foreach (var (instanceId, stats) in combat.CardStats)
        {
            endpoints.TryGetValue(instanceId, out var endpoint);
            var key = endpoint?.Key ?? "unmapped/" + instanceId;
            var row = new JObject
            {
                ["key"] = key,
                ["name"] = labels.GetValueOrDefault(key, endpoint?.Name ?? "未映射效果"),
                ["stats"] = StatsJson(stats.ToDictionary(pair => pair.Key,
                                                           pair => (long)pair.Value)),
            };
            result.Add(row);
        }
        return new JArray(result.OfType<JObject>()
            .OrderByDescending(row => (long?)row["stats"]?["ShieldAdded"] ?? 0)
            .ThenByDescending(row => (long?)row["stats"]?["HealAdded"] ?? 0)
            .ThenByDescending(row => (long?)row["stats"]?["DamageDone"] ?? 0));
    }

    private static JArray ServerTimelineJson(CombatSim combat,
        Dictionary<string, SnapshotEndpoint> endpoints,
        Dictionary<string, string> labels)
    {
        var result = new JArray();
        for (var index = 0; index < combat.Frames.Count; index++)
        {
            var frame = combat.Frames[index];
            var triggered = frame.Events.OfType<CombatSimEventEffectTriggered>()
                .Select(effect =>
                {
                    var sourceId = effect.Source?.ToString();
                    var triggerId = effect.TriggerSource?.ToString();
                    var sourceKey = sourceId is not null
                                    && endpoints.TryGetValue(sourceId, out var source)
                        ? source.Key : null;
                    var triggerKey = triggerId is not null
                                     && endpoints.TryGetValue(triggerId, out var trigger)
                        ? trigger.Key : null;
                    return new JObject
                    {
                        ["executionContextId"] = effect.ExecutionContextId,
                        ["effectId"] = effect.EffectId,
                        ["source"] = sourceKey is null ? "系统"
                            : labels.GetValueOrDefault(sourceKey, sourceKey),
                        ["sourceKey"] = sourceKey,
                        ["triggerSource"] = triggerKey is null ? null
                            : labels.GetValueOrDefault(triggerKey, triggerKey),
                        ["triggerSourceKey"] = triggerKey,
                        ["targets"] = new JArray(effect.Targets.Select(target =>
                            EffectTargetJson(target, endpoints, labels))),
                    };
                }).ToList();
            var effects = frame.Events.OfType<CombatSimEventEffectExecuted>()
                .Select(effect =>
                {
                    var sourceId = effect.Source?.ToString();
                    var triggerId = effect.TriggerSource?.ToString();
                    var sourceKey = sourceId is not null
                                    && endpoints.TryGetValue(sourceId, out var source)
                        ? source.Key : null;
                    var triggerKey = triggerId is not null
                                     && endpoints.TryGetValue(triggerId, out var trigger)
                        ? trigger.Key : null;
                    var target = EffectTargetJson(effect.Target, endpoints, labels);
                    return new JObject
                    {
                        ["executionContextId"] = effect.ExecutionContextId,
                        ["effectId"] = effect.EffectId,
                        ["source"] = sourceKey is null ? "系统"
                            : labels.GetValueOrDefault(sourceKey, sourceKey),
                        ["sourceKey"] = sourceKey,
                        ["triggerSource"] = triggerKey is null ? null
                            : labels.GetValueOrDefault(triggerKey, triggerKey),
                        ["triggerSourceKey"] = triggerKey,
                        ["target"] = target["name"],
                        ["targetKey"] = target["key"],
                        ["action"] = effect.ActionType.ToString(),
                    };
                }).ToList();
            var playerAdjustments = AdjustmentJson(frame.PlayerUpdates);
            var opponentAdjustments = AdjustmentJson(frame.OpponentUpdates);
            var cardUpdates = ObservedCardUpdatesJson(frame.CardUpdates, endpoints, labels);
            if (triggered.Count == 0 && effects.Count == 0 && playerAdjustments.Count == 0
                                   && opponentAdjustments.Count == 0
                                   && cardUpdates.Count == 0) continue;
            result.Add(new JObject
            {
                ["frame"] = index,
                ["triggered"] = new JArray(triggered),
                ["effects"] = new JArray(effects),
                ["playerAdjustments"] = playerAdjustments,
                ["opponentAdjustments"] = opponentAdjustments,
                ["cardUpdates"] = cardUpdates,
            });
        }
        return result;
    }

    private static JArray ObservedCardUpdatesJson(
        Dictionary<InstanceId, CombatSimCardUpdate> updates,
        Dictionary<string, SnapshotEndpoint> endpoints,
        Dictionary<string, string> labels)
    {
        var result = new JArray();
        foreach (var (instanceId, update) in updates)
        {
            foreach (var attribute in update.Attributes.Values)
            {
                if (attribute.AttributeType is not (ECardAttributeType.Cooldown
                    or ECardAttributeType.CooldownMax
                    or ECardAttributeType.Multicast
                    or ECardAttributeType.DamageAmount
                    or ECardAttributeType.HealAmount
                    or ECardAttributeType.ShieldApplyAmount
                    or ECardAttributeType.FlatCooldownReduction
                    or ECardAttributeType.PercentCooldownReduction)) continue;
                var id = instanceId.ToString();
                var key = endpoints.TryGetValue(id, out var endpoint)
                    ? endpoint.Key : "unmapped/" + id;
                result.Add(new JObject
                {
                    ["key"] = key,
                    ["name"] = labels.GetValueOrDefault(key, endpoint?.Name ?? "未映射物品"),
                    ["attribute"] = attribute.AttributeType.ToString(),
                    ["previous"] = attribute.PreviousValue,
                    ["current"] = attribute.CurrentValue,
                    ["delta"] = attribute.Delta,
                });
            }
        }
        return result;
    }

    private static JObject EffectTargetJson(IEffectTarget? target,
        Dictionary<string, SnapshotEndpoint> endpoints,
        Dictionary<string, string> labels)
    {
        if (target is EffectTargetCard card)
        {
            var id = card.Target.ToString();
            if (endpoints.TryGetValue(id, out var endpoint))
                return new JObject
                {
                    ["key"] = endpoint.Key,
                    ["name"] = labels.GetValueOrDefault(endpoint.Key, endpoint.Name),
                };
            return new JObject { ["key"] = "unmapped/" + id, ["name"] = "未映射物品" };
        }
        if (target is EffectTargetPlayer player)
        {
            var side = player.Target == ECombatantId.Player ? "player" : "opponent";
            return new JObject
            {
                ["key"] = side,
                ["name"] = side == "player" ? "玩家" : "对手",
            };
        }
        return new JObject { ["key"] = null, ["name"] = null };
    }

    private static JArray AdjustmentJson(CombatSimPlayerUpdate? update)
        => update is null ? new JArray() : new JArray(update.HealthAdjustments.Select(value =>
            new JObject
            {
                ["pool"] = value.AttributeChanged.ToString(),
                ["amount"] = value.Amount,
                ["critical"] = value.IsCrit,
                ["damageType"] = value.DamageType.ToString(),
            }));

    private static JArray SimulationCardActivityJson(
        Dictionary<string, SnapshotEndpoint> endpoints,
        Dictionary<string, string> labels,
        Dictionary<string, long> uses,
        Dictionary<string, Dictionary<string, long>> output,
        int sampleCount)
    {
        var result = new JArray();
        foreach (var endpoint in endpoints.Values.GroupBy(value => value.Key)
                                             .Select(group => group.First())
                                             .OrderBy(value => value.Side)
                                             .ThenBy(value => value.Slot))
        {
            output.TryGetValue(endpoint.Key, out var values);
            result.Add(new JObject
            {
                ["key"] = endpoint.Key,
                ["name"] = labels.GetValueOrDefault(endpoint.Key, endpoint.Name),
                ["averageUses"] = Round(uses.GetValueOrDefault(endpoint.Key)
                                         / (double)sampleCount),
                ["averageDamage"] = Round((values?.GetValueOrDefault("damage") ?? 0)
                                           / (double)sampleCount),
                ["averageShield"] = Round((values?.GetValueOrDefault("shield") ?? 0)
                                           / (double)sampleCount),
                ["averageHeal"] = Round((values?.GetValueOrDefault("heal") ?? 0)
                                         / (double)sampleCount),
                ["averageRequestedHeal"] = Round(
                    (values?.GetValueOrDefault("heal-requested") ?? 0)
                    / (double)sampleCount),
            });
        }
        return result;
    }

    private static JObject ServerPoolsJson(ObservedPools pools)
        => new()
        {
            ["player"] = PoolJson(pools.Player),
            ["opponent"] = PoolJson(pools.Opponent),
        };

    private static JObject SimulationPoolsJson(long[,] pools, int sampleCount)
        => new()
        {
            ["player"] = PoolJson(pools, 0, sampleCount),
            ["opponent"] = PoolJson(pools, 1, sampleCount),
        };

    private static JObject PoolJson(ObservedPoolTotals pools)
        => new()
        {
            ["damageTaken"] = pools.DamageTaken,
            ["healingRequested"] = pools.HealingRequested,
            ["healingRealized"] = pools.HealingRealized,
            ["shieldAdded"] = pools.ShieldAdded,
        };

    private static JObject PoolJson(long[,] pools, int side, int sampleCount)
        => new()
        {
            ["damageTaken"] = Round(pools[side, 0] / (double)sampleCount),
            ["healingRequested"] = Round(pools[side, 3] / (double)sampleCount),
            ["healingRealized"] = Round(pools[side, 1] / (double)sampleCount),
            ["shieldAdded"] = Round(pools[side, 2] / (double)sampleCount),
        };

    private static JArray PairCountComparisonJson(
        Dictionary<TriggerPair, int> server,
        Dictionary<TriggerPair, long> simulation,
        int sampleCount,
        Dictionary<string, string> labels)
    {
        var pairs = server.Keys.Concat(simulation.Keys).Distinct();
        return new JArray(pairs.Select(pair => new JObject
        {
            ["from"] = labels.GetValueOrDefault(pair.From, pair.From),
            ["to"] = labels.GetValueOrDefault(pair.To, pair.To),
            ["fromKey"] = pair.From,
            ["toKey"] = pair.To,
            ["serverCount"] = server.GetValueOrDefault(pair),
            ["simulationAverageCount"] = Round(simulation.GetValueOrDefault(pair)
                                                  / (double)sampleCount),
        }).OrderByDescending(row => Math.Abs(
            ((double?)row["simulationAverageCount"] ?? 0)
            - ((double?)row["serverCount"] ?? 0))));
    }

    private static void AddEndpoint(Dictionary<string, SnapshotEndpoint> endpoints,
                                    JObject entry, ECombatantId side, int slot,
                                    string kind, string name)
    {
        var instanceId = (string?)entry["instance_id"];
        if (!string.IsNullOrEmpty(instanceId))
            endpoints[instanceId] = new SnapshotEndpoint((int)side, slot, kind, name);
    }

    private static Dictionary<string, SnapshotEndpoint> SnapshotEndpoints(CardRepository repo,
                                                                           ReplayRow row)
    {
        var endpoints = new Dictionary<string, SnapshotEndpoint>(StringComparer.Ordinal);
        AddSnapshotEndpoints(repo, endpoints, row.PlayerHand, ECombatantId.Player, "item");
        AddSnapshotEndpoints(repo, endpoints, row.PlayerSkills, ECombatantId.Player, "skill");
        AddSnapshotEndpoints(repo, endpoints, row.OpponentHand, ECombatantId.Opponent, "item");
        AddSnapshotEndpoints(repo, endpoints, row.OpponentSkills, ECombatantId.Opponent, "skill");
        return endpoints;
    }

    private static void AddSnapshotEndpoints(CardRepository repo,
                                             Dictionary<string, SnapshotEndpoint> endpoints,
                                             string json, ECombatantId side, string kind)
    {
        var index = 0;
        foreach (var entry in Items(json))
        {
            var slot = kind == "item"
                       && Enum.TryParse((string?)entry["socket"], true,
                                        out EContainerSocketId parsed)
                ? (int)parsed : 100 + index;
            var name = (string?)entry["name"];
            if (string.IsNullOrEmpty(name)
                && Guid.TryParse((string?)entry["template_id"], out var id))
                name = kind == "skill" ? repo.Skills.GetValueOrDefault(id)?.InternalName
                                       : repo.Items.GetValueOrDefault(id)?.InternalName;
            AddEndpoint(endpoints, entry, side, slot, kind, name ?? "?");
            index++;
        }
    }

    private static Dictionary<TriggerPair, int> ServerTriggerPairCounts(
        CombatSim combat, Dictionary<string, SnapshotEndpoint> endpoints)
    {
        var pairs = new Dictionary<TriggerPair, int>();
        foreach (var executed in combat.Frames.SelectMany(frame => frame.Events)
                     .OfType<CombatSimEventEffectExecuted>())
        {
            if (!executed.TriggerSource.HasValue || !executed.Source.HasValue) continue;
            if (!endpoints.TryGetValue(executed.TriggerSource.Value.ToString(), out var from)
                || !endpoints.TryGetValue(executed.Source.Value.ToString(), out var to))
                continue;
            if (from.Key == to.Key) continue;
            var pair = new TriggerPair(from.Key, to.Key);
            pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
        }
        return pairs;
    }

    private static string EndpointKey(InteractionEndpoint endpoint)
        => $"{endpoint.Side}/{endpoint.Kind}/{endpoint.Slot}";

    private static string TranslatePool(string value) => value switch
    {
        "shield" => "护盾",
        "heal" => "治疗",
        "Health" => "生命",
        "HealthMax" => "生命上限",
        "HealthRegen" => "再生",
        "Burn" => "燃烧",
        "Poison" => "中毒",
        "Slow" => "减速",
        "Freeze" => "冻结",
        "Tempo" => "节奏",
        "Rage" => "怒气",
        _ => value,
    };

    private static JArray PairArray(IEnumerable<TriggerPair> pairs)
        => new(pairs.OrderBy(pair => pair.From, StringComparer.Ordinal)
                    .ThenBy(pair => pair.To, StringComparer.Ordinal)
                    .Select(pair => pair.From + " -> " + pair.To));

    private static Dictionary<ECardStats, long> AggregateStats(CombatSim combat)
    {
        var result = new Dictionary<ECardStats, long>();
        foreach (var card in combat.CardStats.Values)
            foreach (var (type, value) in card)
                result[type] = result.GetValueOrDefault(type) + value;
        return result;
    }

    private static JObject StatsJson(Dictionary<ECardStats, long> stats)
    {
        var result = new JObject();
        foreach (var type in Enum.GetValues<ECardStats>())
            result[type.ToString()] = stats.GetValueOrDefault(type);
        return result;
    }

    private static JObject PlayerAttributesJson(
        Dictionary<EPlayerAttributeType, int> attributes)
    {
        var result = new JObject();
        foreach (var (type, value) in attributes.Where(pair => pair.Value != 0)
                                                .OrderBy(pair => pair.Key.ToString()))
            result[type.ToString()] = value;
        return result;
    }

    private sealed class PoolState
    {
        public int Health;
        public int HealthMax;
        public int Shield;
        public long Damage;
        public long HealingRequested;
        public long HealingRealized;
        public long ShieldAdded;
    }

    private static ObservedPools ObservePoolMovement(GameSim opening, CombatSim combat)
    {
        var player = InitialPool(opening.Player.Attributes);
        var opponent = InitialPool(opening.Opponent.Attributes);
        foreach (var frame in combat.Frames)
        {
            ObserveUpdate(frame.PlayerUpdates, player);
            ObserveUpdate(frame.OpponentUpdates, opponent);
        }
        return new ObservedPools(
            new ObservedPoolTotals(player.Damage, player.HealingRequested,
                player.HealingRealized, player.ShieldAdded),
            new ObservedPoolTotals(opponent.Damage, opponent.HealingRequested,
                opponent.HealingRealized, opponent.ShieldAdded));
    }

    private static PoolState InitialPool(Dictionary<EPlayerAttributeType, int> attributes)
    {
        var health = attributes.GetValueOrDefault(EPlayerAttributeType.Health);
        return new PoolState
        {
            Health = health,
            HealthMax = attributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, health),
            Shield = attributes.GetValueOrDefault(EPlayerAttributeType.Shield),
        };
    }

    private static void ObserveUpdate(CombatSimPlayerUpdate? update, PoolState state)
    {
        if (update is null) return;
        if (update.Attributes.TryGetValue(EPlayerAttributeType.HealthMax, out var healthMax))
            state.HealthMax = healthMax.CurrentValue;
        foreach (var adjustment in update.HealthAdjustments)
        {
            if (adjustment.AttributeChanged == EPlayerHealthChangeType.Health)
            {
                if (adjustment.Amount < 0)
                {
                    state.Damage -= adjustment.Amount;
                    state.Health += adjustment.Amount;
                }
                else
                {
                    state.HealingRequested += adjustment.Amount;
                    var realized = Math.Min(adjustment.Amount,
                        Math.Max(0, state.HealthMax - state.Health));
                    state.HealingRealized += realized;
                    state.Health += realized;
                }
            }
            else if (adjustment.AttributeChanged == EPlayerHealthChangeType.Shield)
            {
                if (adjustment.Amount < 0)
                {
                    state.Damage -= adjustment.Amount;
                    state.Shield = Math.Max(0, state.Shield + adjustment.Amount);
                }
                else
                {
                    state.ShieldAdded += adjustment.Amount;
                    state.Shield += adjustment.Amount;
                }
            }
        }
    }

    private static (int PlayerHp, int PlayerShield, int OpponentHp, int OpponentShield)
        FinalPools(GameSim opening, CombatSim combat)
    {
        var player = InitialPool(opening.Player.Attributes);
        var opponent = InitialPool(opening.Opponent.Attributes);
        foreach (var frame in combat.Frames)
        {
            ObserveUpdate(frame.PlayerUpdates, player);
            ObserveUpdate(frame.OpponentUpdates, opponent);
        }
        return (player.Health, player.Shield, opponent.Health, opponent.Shield);
    }

    private static string Majority(int player, int opponent, int draw)
        => player > opponent && player > draw ? "Player"
           : opponent > player && opponent > draw ? "Opponent"
           : draw > player && draw > opponent ? "draw" : "tie";

    private static string WinnerLabel(string winner) => winner switch
    {
        "Player" => "玩家",
        "Opponent" => "对手",
        "draw" or "Draw" => "平局",
        "tie" => "并列",
        _ => winner,
    };

    private static string Percent(double? value)
        => value.HasValue ? $"{value.Value:F2}%" : "-";

    private static string ExceptionChain(Exception exception)
    {
        var parts = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            parts.Add(current.GetType().Name + " " + current.Message);
        return string.Join(" -> ", parts);
    }

    private static double Round(double value) => Math.Round(value, 2);

    private static JToken NullableNumber(double? value)
        => value.HasValue ? new JValue(Round(value.Value)) : JValue.CreateNull();

    private static double? RelativeErrorPercent(double simulated, long authoritative)
        => 100.0 * Math.Abs(simulated - authoritative) / Math.Max(1, Math.Abs(authoritative));

    private static JObject OutputDistributionJson(IEnumerable<SampleOutput> outputs,
                                                   ObservedPoolTotals server)
    {
        var samples = outputs.ToList();
        return new JObject
        {
            ["sampleCount"] = samples.Count,
            ["damage"] = MetricDistributionJson(
                samples.Select(output => output.DamageTaken), server.DamageTaken),
            ["shield"] = MetricDistributionJson(
                samples.Select(output => output.ShieldAdded), server.ShieldAdded),
            ["heal"] = MetricDistributionJson(
                samples.Select(output => output.HealingRealized), server.HealingRealized),
            ["healingRequested"] = MetricDistributionJson(
                samples.Select(output => output.HealingRequested), server.HealingRequested),
        };
    }

    private static TriggerPathScore ScoreTriggerPath(TriggerPathSample sample,
                                                      HashSet<TriggerPair> server)
    {
        var intersection = server.Intersect(sample.Pairs).Count();
        var recall = server.Count == 0 ? 100.0 : 100.0 * intersection / server.Count;
        var precision = sample.Pairs.Count == 0
            ? (server.Count == 0 ? 100.0 : 0.0)
            : 100.0 * intersection / sample.Pairs.Count;
        var f1 = recall + precision <= 0 ? 0
            : 2 * recall * precision / (recall + precision);
        return new TriggerPathScore(sample.Seed, recall, precision, f1, sample.Pairs);
    }

    private static JObject FirstUseTimesJson(IEnumerable<CombatEvent> events,
                                             Dictionary<string, string> labels,
                                             string kind)
    {
        var result = new JObject();
        foreach (var use in events.Where(e => e.Kind == kind && e.Slot >= 0)
                     .GroupBy(e => $"{e.Side}/item/{e.Slot}"))
        {
            var key = use.Key;
            result[labels.GetValueOrDefault(key, key)] = use.Min(e => e.Ms);
        }
        return result;
    }

    private static JArray OpeningStatusTargetsJson(IEnumerable<InteractionEvent> interactions,
        string attribute, Dictionary<string, string> labels)
        => new(interactions.Where(interaction => interaction.Ms <= 2500
                                  && interaction.Kind == "card-attribute"
                                  && interaction.Detail == attribute)
            .Select(interaction =>
            {
                var key = EndpointKey(interaction.Target);
                return (JToken)new JObject
                {
                    ["ms"] = interaction.Ms,
                    ["source"] = labels.GetValueOrDefault(
                        EndpointKey(interaction.Source), interaction.Source.Name),
                    ["target"] = labels.GetValueOrDefault(key, interaction.Target.Name),
                    ["targetKey"] = key,
                    ["amount"] = interaction.Amount,
                };
            }));

    private static JObject MetricDistributionJson(IEnumerable<double> values, long server)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0)
            return new JObject
            {
                ["server"] = server,
                ["minimum"] = null,
                ["percentile10"] = null,
                ["median"] = null,
                ["percentile90"] = null,
                ["maximum"] = null,
            };
        return new JObject
        {
            ["server"] = server,
            ["minimum"] = Round(sorted[0]),
            ["percentile10"] = Round(Percentile(sorted, 0.10)),
            ["median"] = Round(Percentile(sorted, 0.50)),
            ["percentile90"] = Round(Percentile(sorted, 0.90)),
            ["maximum"] = Round(sorted[^1]),
        };
    }

    private static double DistributionFitErrorPercent(IEnumerable<double> values,
                                                       long server)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return double.PositiveInfinity;
        var low = Percentile(sorted, 0.10);
        var high = Percentile(sorted, 0.90);
        var distance = server < low ? low - server : server > high ? server - high : 0;
        return 100.0 * distance / Math.Max(1, Math.Abs(server));
    }

    private static double Percentile(double[] sorted, double fraction)
    {
        if (sorted.Length == 1) return sorted[0];
        var position = Math.Clamp(fraction, 0, 1) * (sorted.Length - 1);
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        var weight = position - lower;
        return sorted[lower] * (1 - weight) + sorted[upper] * weight;
    }

    private static void AddFailure(JArray failures, bool failed, string message)
    {
        if (failed) failures.Add(message);
    }

    private static int ParseInt(string[] args, string key, int fallback, int min, int max)
        => int.TryParse(ArgValue(args, key), out var value)
            ? Math.Clamp(value, min, max) : fallback;

    private static string? ArgValue(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
