using BazaarSandbox.Engine;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Analysis;

/// <summary>
/// Strictly compares local sandbox observations with a
/// replay-bridge/v1 corpus. The bridge is an outcome oracle:
/// it never supplies an RNG seed and this adapter never mutates combat state.
/// </summary>
public static class ReplayBridgeAdapter
{
    public const string Schema = "replay-bridge/v1";

    internal sealed record ExecutionGuide(int Frame, string SourceKey, string Action,
                                          int Occurrence, string TargetKey);
    internal sealed record AdjustmentGuide(int Frame, string Side, string Pool,
                                           int Amount, bool Critical, string DamageType);
    internal sealed record CheckpointGuide(int Frame, string Key, string Attribute,
                                           int Previous, int Current, int Delta);

    internal sealed record BattleGuide(string BattleId,
                                       List<ExecutionGuide> Executions,
                                       List<AdjustmentGuide> Adjustments,
                                       List<CheckpointGuide> Checkpoints,
                                       int UnboundServerExecutions);

    /// <summary>
    /// Records whether the opening message actually supplied state needed to
    /// evaluate a bridge constraint. Missing is not zero: the live GameSim
    /// player snapshot can omit persistent HealthRegen even while the first
    /// combat frame proves that a non-zero pool exists.
    /// </summary>
    public sealed record InputCoverage(bool PlayerOpeningRegenKnown = true,
                                       bool OpponentOpeningRegenKnown = true)
    {
        public bool RegenKnown(string side) => side switch
        {
            "player" => PlayerOpeningRegenKnown,
            "opponent" => OpponentOpeningRegenKnown,
            _ => true,
        };
    }

    public sealed class Corpus
    {
        private readonly Dictionary<string, BattleGuide> _battles;

        internal Corpus(string sourcePath, Dictionary<string, BattleGuide> battles)
        {
            SourcePath = sourcePath;
            _battles = battles;
        }

        public string SourcePath { get; }
        public int BattleCount => _battles.Count;
        public IReadOnlyCollection<string> BattleIds => _battles.Keys;
        public bool ContainsBattle(string battleId) => _battles.ContainsKey(battleId);

        public Comparison Compare(string battleId, int seed,
                                  IReadOnlyList<EffectExecutionSample> executions,
                                  IReadOnlyList<PoolAdjustmentSample> adjustments,
                                  IReadOnlyList<CardStateCheckpointSample> checkpoints,
                                  InputCoverage? inputCoverage = null)
        {
            if (!_battles.TryGetValue(battleId, out var guide))
                throw new InvalidDataException(
                    $"bridge has no battleId '{battleId}'");
            return CompareGuide(guide, seed, executions, adjustments, checkpoints,
                                inputCoverage ?? new InputCoverage());
        }

        public Comparison Compare(string battleId, int seed, CombatResult result,
                                  InputCoverage? inputCoverage = null)
            => Compare(battleId, seed, result.EffectExecutions,
                       result.PoolAdjustments, result.CardStateCheckpoints,
                       inputCoverage);
    }

    public sealed record Divergence(int Frame, string Kind, string Reason,
                                    JObject Expected, JObject Actual)
    {
        public JObject ToJson() => new()
        {
            ["frame"] = Frame,
            ["kind"] = Kind,
            ["reason"] = Reason,
            ["expected"] = Expected,
            ["actual"] = Actual,
        };
    }

    public sealed record Comparison(int Seed, int ExpectedTargetRows,
                                    int LocalTargetRows,
                                    int ExpectedAdjustmentRows,
                                    int LocalAdjustmentRows,
                                    int ExpectedCheckpointRows,
                                    int LocalCheckpointRows,
                                    int UnboundServerExecutions,
                                    int UnobservableServerAdjustmentRows,
                                    IReadOnlyList<string> InputGaps,
                                    int MatchedConstraintsBeforeDivergence,
                                    Divergence? FirstDivergence)
    {
        public bool Matched => FirstDivergence is null;
        public int FirstDivergenceFrame => FirstDivergence?.Frame ?? int.MaxValue;

        public JObject ToJson() => new()
        {
            ["seed"] = Seed,
            ["status"] = Matched ? "matched" : "diverged",
            ["matchedConstraintsBeforeDivergence"] =
                MatchedConstraintsBeforeDivergence,
            ["expectedTargetRows"] = ExpectedTargetRows,
            ["localTargetRows"] = LocalTargetRows,
            ["expectedAdjustmentRows"] = ExpectedAdjustmentRows,
            ["localAdjustmentRows"] = LocalAdjustmentRows,
            ["expectedCheckpointRows"] = ExpectedCheckpointRows,
            ["localCheckpointRows"] = LocalCheckpointRows,
            ["unboundServerExecutionRows"] = UnboundServerExecutions,
            ["unobservableServerAdjustmentRows"] =
                UnobservableServerAdjustmentRows,
            ["inputGaps"] = new JArray(InputGaps),
            ["firstDivergence"] = FirstDivergence?.ToJson(),
        };
    }

    public static Corpus Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("replay bridge does not exist", fullPath);
        return Parse(JObject.Parse(File.ReadAllText(fullPath)), fullPath);
    }

    private static Corpus Parse(JObject root, string sourcePath)
    {
        if ((string?)root["schema"] != Schema)
            throw new InvalidDataException(
                $"bridge schema must be {Schema}, got {(string?)root["schema"] ?? "<null>"}");
        if (root["battles"] is not JArray battles)
            throw new InvalidDataException("bridge battles must be an array");

        var parsed = new Dictionary<string, BattleGuide>(StringComparer.Ordinal);
        foreach (var (token, battleIndex) in battles.Select((value, index) => (value, index)))
        {
            var battle = RequireObject(token, $"battles[{battleIndex}]");
            var battleId = RequireString(battle, "battleId",
                                         $"battles[{battleIndex}]");
            if (parsed.ContainsKey(battleId))
                throw new InvalidDataException($"duplicate bridge battleId {battleId}");

            var executions = new List<ExecutionGuide>();
            var unbound = 0;
            foreach (var (rowToken, rowIndex) in
                     RequireArray(battle, "executionGuide", battleId)
                         .Select((value, index) => (value, index)))
            {
                var row = RequireObject(rowToken,
                    $"battle {battleId} executionGuide[{rowIndex}]");
                if ((string?)row["targetBinding"] != "executed-target-outcome")
                {
                    unbound++;
                    continue;
                }
                var match = RequireObject(row["match"],
                    $"battle {battleId} executionGuide[{rowIndex}].match");
                executions.Add(new ExecutionGuide(
                    RequireInt(match, "frame", battleId),
                    RequireString(match, "sourceKey", battleId),
                    RequireString(match, "action", battleId),
                    RequireInt(match, "occurrenceInFrameSourceAction", battleId),
                    RequireString(row, "targetKey", battleId)));
            }

            var adjustments = new List<AdjustmentGuide>();
            foreach (var (rowToken, rowIndex) in
                     RequireArray(battle, "adjustmentConstraints", battleId)
                         .Select((value, index) => (value, index)))
            {
                var row = RequireObject(rowToken,
                    $"battle {battleId} adjustmentConstraints[{rowIndex}]");
                if ((string?)row["criticalBinding"] != "frame-side-only")
                    throw new InvalidDataException(
                        $"battle {battleId} adjustment row is not frame-side-only");
                adjustments.Add(new AdjustmentGuide(
                    RequireInt(row, "frame", battleId),
                    RequireString(row, "side", battleId),
                    RequireString(row, "pool", battleId),
                    RequireInt(row, "amount", battleId),
                    RequireBool(row, "critical", battleId),
                    RequireString(row, "damageType", battleId)));
            }

            var checkpoints = new List<CheckpointGuide>();
            foreach (var (rowToken, rowIndex) in
                     RequireArray(battle, "cardStateCheckpoints", battleId)
                         .Select((value, index) => (value, index)))
            {
                var row = RequireObject(rowToken,
                    $"battle {battleId} cardStateCheckpoints[{rowIndex}]");
                if ((string?)row["binding"] != "state-checkpoint-only")
                    throw new InvalidDataException(
                        $"battle {battleId} card checkpoint has an unsupported binding");
                checkpoints.Add(new CheckpointGuide(
                    RequireInt(row, "frame", battleId),
                    RequireString(row, "key", battleId),
                    RequireString(row, "attribute", battleId),
                    RequireInt(row, "previous", battleId),
                    RequireInt(row, "current", battleId),
                    RequireInt(row, "delta", battleId)));
            }

            ValidateOccurrences(battleId, executions);
            parsed[battleId] = new BattleGuide(
                battleId, executions, adjustments, checkpoints, unbound);
        }
        if (parsed.Count == 0)
            throw new InvalidDataException("bridge contains no battles");
        return new Corpus(sourcePath, parsed);
    }

    private static Comparison CompareGuide(
        BattleGuide guide, int seed,
        IReadOnlyList<EffectExecutionSample> rawExecutions,
        IReadOnlyList<PoolAdjustmentSample> rawAdjustments,
        IReadOnlyList<CardStateCheckpointSample> rawCheckpoints,
        InputCoverage inputCoverage)
    {
        // Current replay can bind only item/skill sources. Hidden player effects
        // correspond to the bridge's explicitly unbound rows and stay out of the
        // exact target comparison rather than being guessed into it.
        var localExecutions = rawExecutions.Where(row => IsBoundSource(row.SourceKey))
            .ToList();
        var expectedExecutionGroups = guide.Executions.GroupBy(row =>
                (row.Frame, row.SourceKey, row.Action))
            .ToDictionary(group => group.Key,
                          group => group.OrderBy(row => row.Occurrence).ToList());
        var localExecutionGroups = localExecutions.GroupBy(row =>
                (row.Frame, row.SourceKey, row.Action))
            .ToDictionary(group => group.Key, group => group.ToList());
        var expectedAdjustments = guide.Adjustments.Where(row =>
                row.DamageType != "Regen" || inputCoverage.RegenKnown(row.Side))
            .ToList();
        var localAdjustments = rawAdjustments.Where(row =>
                row.DamageType != "Regen" || inputCoverage.RegenKnown(row.Side))
            .ToList();
        var inputGaps = new List<string>();
        if (!inputCoverage.PlayerOpeningRegenKnown)
            inputGaps.Add("player.HealthRegen absent from opening snapshot; "
                          + "player Regen adjustments are not comparable");
        if (!inputCoverage.OpponentOpeningRegenKnown)
            inputGaps.Add("opponent.HealthRegen absent from opening snapshot; "
                          + "opponent Regen adjustments are not comparable");
        var expectedAdjustmentGroups = expectedAdjustments.GroupBy(row =>
                (row.Frame, row.Side))
            .ToDictionary(group => group.Key,
                          group => group.OrderBy(AdjustmentSortKey,
                              StringComparer.Ordinal).ToList());
        var localAdjustmentGroups = localAdjustments.GroupBy(row =>
                (row.Frame, row.Side))
            .ToDictionary(group => group.Key,
                          group => group.OrderBy(AdjustmentSortKey,
                              StringComparer.Ordinal).ToList());
        var expectedCheckpointGroups = guide.Checkpoints.GroupBy(row =>
                (row.Frame, row.Key))
            .ToDictionary(group => group.Key,
                          group => group.OrderBy(CheckpointSortKey,
                              StringComparer.Ordinal).ToList());
        var localCheckpointGroups = rawCheckpoints.GroupBy(row =>
                (row.Frame, row.Key))
            .ToDictionary(group => group.Key,
                          group => group.OrderBy(CheckpointSortKey,
                              StringComparer.Ordinal).ToList());

        var frames = expectedExecutionGroups.Keys.Select(key => key.Frame)
            .Concat(localExecutionGroups.Keys.Select(key => key.Frame))
            .Concat(expectedAdjustmentGroups.Keys.Select(key => key.Frame))
            .Concat(localAdjustmentGroups.Keys.Select(key => key.Frame))
            .Concat(expectedCheckpointGroups.Keys.Select(key => key.Frame))
            .Concat(localCheckpointGroups.Keys.Select(key => key.Frame))
            .Distinct().OrderBy(frame => frame);
        var matched = 0;
        Divergence? first = null;

        foreach (var frame in frames)
        {
            var executionKeys = expectedExecutionGroups.Keys
                .Where(key => key.Frame == frame)
                .Concat(localExecutionGroups.Keys.Where(key => key.Frame == frame))
                .Distinct()
                .OrderBy(key => key.SourceKey, StringComparer.Ordinal)
                .ThenBy(key => key.Action, StringComparer.Ordinal);
            foreach (var key in executionKeys)
            {
                var expected = expectedExecutionGroups.GetValueOrDefault(key) ?? [];
                var actual = localExecutionGroups.GetValueOrDefault(key) ?? [];
                var common = Math.Min(expected.Count, actual.Count);
                for (var occurrence = 0; occurrence < common; occurrence++)
                {
                    if (!string.Equals(expected[occurrence].TargetKey,
                                       actual[occurrence].TargetKey,
                                       StringComparison.Ordinal))
                    {
                        first = new Divergence(frame, "target", "executed target differs",
                            ExecutionJson(expected[occurrence]),
                            ExecutionJson(actual[occurrence], occurrence));
                        break;
                    }
                    matched++;
                }
                if (first is not null) break;
                if (expected.Count != actual.Count)
                {
                    var occurrence = common;
                    first = new Divergence(frame, "timeline",
                        expected.Count > actual.Count
                            ? "missing local frame/source/action occurrence"
                            : "unexpected local frame/source/action occurrence",
                        occurrence < expected.Count
                            ? ExecutionJson(expected[occurrence])
                            : MissingJson(frame, key.SourceKey, key.Action, occurrence),
                        occurrence < actual.Count
                            ? ExecutionJson(actual[occurrence], occurrence)
                            : MissingJson(frame, key.SourceKey, key.Action, occurrence));
                    break;
                }
            }
            if (first is not null) break;

            var adjustmentKeys = expectedAdjustmentGroups.Keys
                .Where(key => key.Frame == frame)
                .Concat(localAdjustmentGroups.Keys.Where(key => key.Frame == frame))
                .Distinct().OrderBy(key => key.Side, StringComparer.Ordinal);
            foreach (var key in adjustmentKeys)
            {
                var expected = expectedAdjustmentGroups.GetValueOrDefault(key) ?? [];
                var actual = localAdjustmentGroups.GetValueOrDefault(key) ?? [];
                if (!expected.Select(AdjustmentSortKey)
                    .SequenceEqual(actual.Select(AdjustmentSortKey), StringComparer.Ordinal))
                {
                    first = new Divergence(frame, "adjustment",
                        "frame-side adjustment multiset differs",
                        AdjustmentGroupJson(frame, key.Side, expected),
                        AdjustmentGroupJson(frame, key.Side, actual));
                    break;
                }
                matched += expected.Count;
            }
            if (first is not null) break;

            var checkpointKeys = expectedCheckpointGroups.Keys
                .Where(key => key.Frame == frame)
                .Concat(localCheckpointGroups.Keys.Where(key => key.Frame == frame))
                .Distinct().OrderBy(key => key.Key, StringComparer.Ordinal);
            foreach (var key in checkpointKeys)
            {
                var expected = expectedCheckpointGroups.GetValueOrDefault(key) ?? [];
                var actual = localCheckpointGroups.GetValueOrDefault(key) ?? [];
                if (!expected.Select(CheckpointSortKey)
                    .SequenceEqual(actual.Select(CheckpointSortKey), StringComparer.Ordinal))
                {
                    first = new Divergence(frame, "card-state",
                        "frame-card checkpoint multiset differs",
                        CheckpointGroupJson(frame, key.Key, expected),
                        CheckpointGroupJson(frame, key.Key, actual));
                    break;
                }
                matched += expected.Count;
            }
            if (first is not null) break;
        }

        return new Comparison(seed, guide.Executions.Count, localExecutions.Count,
            guide.Adjustments.Count, rawAdjustments.Count,
            guide.Checkpoints.Count, rawCheckpoints.Count,
            guide.UnboundServerExecutions,
            guide.Adjustments.Count - expectedAdjustments.Count,
            inputGaps, matched, first);
    }

    private static bool IsBoundSource(string key)
    {
        var parts = key.Split('/');
        return parts.Length == 3 && (parts[0] is "0" or "1")
               && (parts[1] is "item" or "skill");
    }

    private static void ValidateOccurrences(string battleId,
                                            IEnumerable<ExecutionGuide> executions)
    {
        foreach (var group in executions.GroupBy(row =>
                     (row.Frame, row.SourceKey, row.Action)))
        {
            var actual = group.OrderBy(row => row.Occurrence)
                .Select(row => row.Occurrence).ToArray();
            var expected = Enumerable.Range(0, actual.Length).ToArray();
            if (!actual.SequenceEqual(expected))
                throw new InvalidDataException(
                    $"battle {battleId} has non-contiguous execution occurrences at "
                    + $"frame {group.Key.Frame} {group.Key.SourceKey} {group.Key.Action}");
        }
    }

    private static string AdjustmentSortKey(AdjustmentGuide row)
        => $"{row.Pool}\u001f{row.Amount:D12}\u001f{row.Critical}\u001f{row.DamageType}";

    private static string AdjustmentSortKey(PoolAdjustmentSample row)
        => $"{row.Pool}\u001f{row.Amount:D12}\u001f{row.Critical}\u001f{row.DamageType}";

    private static string CheckpointSortKey(CheckpointGuide row)
        => $"{row.Attribute}\u001f{row.Previous:D12}\u001f{row.Current:D12}\u001f{row.Delta:D12}";

    private static string CheckpointSortKey(CardStateCheckpointSample row)
        => $"{row.Attribute}\u001f{row.Previous:D12}\u001f{row.Current:D12}\u001f{row.Delta:D12}";

    private static JObject ExecutionJson(ExecutionGuide row) => new()
    {
        ["frame"] = row.Frame,
        ["sourceKey"] = row.SourceKey,
        ["action"] = row.Action,
        ["occurrenceInFrameSourceAction"] = row.Occurrence,
        ["targetKey"] = row.TargetKey,
    };

    private static JObject ExecutionJson(EffectExecutionSample row, int occurrence) => new()
    {
        ["frame"] = row.Frame,
        ["sourceKey"] = row.SourceKey,
        ["action"] = row.Action,
        ["occurrenceInFrameSourceAction"] = occurrence,
        ["targetKey"] = row.TargetKey,
    };

    private static JObject MissingJson(int frame, string sourceKey,
                                       string action, int occurrence) => new()
    {
        ["frame"] = frame,
        ["sourceKey"] = sourceKey,
        ["action"] = action,
        ["occurrenceInFrameSourceAction"] = occurrence,
        ["missing"] = true,
    };

    private static JObject AdjustmentGroupJson(int frame, string side,
                                                IEnumerable<AdjustmentGuide> rows) => new()
    {
        ["frame"] = frame,
        ["side"] = side,
        ["rows"] = new JArray(rows.Select(row => new JObject
        {
            ["pool"] = row.Pool,
            ["amount"] = row.Amount,
            ["critical"] = row.Critical,
            ["damageType"] = row.DamageType,
        })),
    };

    private static JObject AdjustmentGroupJson(int frame, string side,
                                                IEnumerable<PoolAdjustmentSample> rows) => new()
    {
        ["frame"] = frame,
        ["side"] = side,
        ["rows"] = new JArray(rows.Select(row => new JObject
        {
            ["pool"] = row.Pool,
            ["amount"] = row.Amount,
            ["critical"] = row.Critical,
            ["damageType"] = row.DamageType,
        })),
    };

    private static JObject CheckpointGroupJson(int frame, string key,
                                                IEnumerable<CheckpointGuide> rows) => new()
    {
        ["frame"] = frame,
        ["key"] = key,
        ["rows"] = new JArray(rows.Select(row => new JObject
        {
            ["attribute"] = row.Attribute,
            ["previous"] = row.Previous,
            ["current"] = row.Current,
            ["delta"] = row.Delta,
        })),
    };

    private static JObject CheckpointGroupJson(
        int frame, string key, IEnumerable<CardStateCheckpointSample> rows) => new()
    {
        ["frame"] = frame,
        ["key"] = key,
        ["rows"] = new JArray(rows.Select(row => new JObject
        {
            ["attribute"] = row.Attribute,
            ["previous"] = row.Previous,
            ["current"] = row.Current,
            ["delta"] = row.Delta,
        })),
    };

    private static JObject RequireObject(JToken? token, string path)
        => token as JObject
           ?? throw new InvalidDataException($"{path} must be an object");

    private static JArray RequireArray(JObject value, string property, string path)
        => value[property] as JArray
           ?? throw new InvalidDataException($"{path}.{property} must be an array");

    private static string RequireString(JObject value, string property, string path)
        => value[property]?.Type == JTokenType.String
           && !string.IsNullOrEmpty((string?)value[property])
            ? (string)value[property]!
            : throw new InvalidDataException($"{path}.{property} must be a non-empty string");

    private static int RequireInt(JObject value, string property, string path)
        => value[property]?.Type == JTokenType.Integer
            ? value[property]!.Value<int>()
            : throw new InvalidDataException($"{path}.{property} must be an integer");

    private static bool RequireBool(JObject value, string property, string path)
        => value[property]?.Type == JTokenType.Boolean
            ? value[property]!.Value<bool>()
            : throw new InvalidDataException($"{path}.{property} must be a boolean");

    public static int RunSelfTest()
    {
        var document = JObject.Parse("""
        {
          "schema": "replay-bridge/v1",
          "battles": [{
            "battleId": "synthetic",
            "executionGuide": [
              {"targetBinding":"executed-target-outcome","targetKey":"opponent",
               "match":{"frame":7,"sourceKey":"0/item/2","action":"PlayerDamage","occurrenceInFrameSourceAction":0}},
              {"targetBinding":"unbound-source","targetKey":"player",
               "match":{"frame":7,"sourceKey":null,"action":"CardModifyAttribute","occurrenceInFrameSourceAction":0}}
            ],
            "adjustmentConstraints": [
              {"frame":7,"side":"opponent","pool":"Health","amount":-10,
               "critical":false,"damageType":"Damage","criticalBinding":"frame-side-only"}
            ],
            "cardStateCheckpoints": [
              {"frame":7,"key":"0/item/2","attribute":"Cooldown","previous":50,
               "current":0,"delta":-50,"binding":"state-checkpoint-only"}
            ]
          }, {
            "battleId": "synthetic-missing-regen",
            "executionGuide": [],
            "adjustmentConstraints": [
              {"frame":0,"side":"player","pool":"Health","amount":2,
               "critical":false,"damageType":"Regen","criticalBinding":"frame-side-only"}
            ],
            "cardStateCheckpoints": []
          }]
        }
        """);
        var corpus = Parse(document, "synthetic");
        var exactExecutions = new List<EffectExecutionSample>
        {
            new(7, "0/item/2", "PlayerDamage", "opponent"),
            // Hidden effects are outside the exact source-bound contract.
            new(7, "0/effect/200", "CardModifyAttribute", "0/effect/200"),
        };
        var exactAdjustments = new List<PoolAdjustmentSample>
        {
            new(7, "opponent", "Health", -10, false, "Damage"),
        };
        var exactCheckpoints = new List<CardStateCheckpointSample>
        {
            new(7, "0/item/2", "Cooldown", 50, 0, -50),
        };
        var exact = corpus.Compare("synthetic", 1, exactExecutions,
                                   exactAdjustments, exactCheckpoints);
        if (!exact.Matched || exact.MatchedConstraintsBeforeDivergence != 3
            || exact.UnboundServerExecutions != 1)
            throw new InvalidOperationException("exact bridge fixture did not match");

        var wrongTarget = corpus.Compare("synthetic", 2,
            [new EffectExecutionSample(7, "0/item/2", "PlayerDamage", "player")],
            exactAdjustments, exactCheckpoints);
        if (wrongTarget.FirstDivergence?.Kind != "target")
            throw new InvalidOperationException("target divergence was not detected");

        var missingTimeline = corpus.Compare("synthetic", 3, [],
            exactAdjustments, exactCheckpoints);
        if (missingTimeline.FirstDivergence?.Kind != "timeline")
            throw new InvalidOperationException("timeline divergence was not detected");

        var wrongAdjustment = corpus.Compare("synthetic", 4, exactExecutions,
            [new PoolAdjustmentSample(7, "opponent", "Health", -9, false, "Damage")],
            exactCheckpoints);
        if (wrongAdjustment.FirstDivergence?.Kind != "adjustment")
            throw new InvalidOperationException("adjustment divergence was not detected");

        var wrongCheckpoint = corpus.Compare("synthetic", 5, exactExecutions,
            exactAdjustments,
            [new CardStateCheckpointSample(7, "0/item/2", "Cooldown", 50, 1, -49)]);
        if (wrongCheckpoint.FirstDivergence?.Kind != "card-state")
            throw new InvalidOperationException("card-state divergence was not detected");

        var missingRegenInput = corpus.Compare("synthetic-missing-regen", 6,
            [], [], [], new InputCoverage(PlayerOpeningRegenKnown: false));
        if (!missingRegenInput.Matched
            || missingRegenInput.UnobservableServerAdjustmentRows != 1
            || missingRegenInput.InputGaps.Count != 1)
            throw new InvalidOperationException(
                "missing opening regeneration was not bounded as unobservable");

        try
        {
            Parse(new JObject { ["schema"] = "wrong", ["battles"] = new JArray() },
                  "wrong");
            throw new InvalidOperationException("wrong schema was accepted");
        }
        catch (InvalidDataException)
        {
            // Expected fail-closed result.
        }

        Console.WriteLine(new JObject
        {
            ["status"] = "OK",
            ["schema"] = Schema,
            ["vectors"] = new JObject
            {
                ["exactMatchedConstraints"] = exact.MatchedConstraintsBeforeDivergence,
                ["unboundServerExecutions"] = exact.UnboundServerExecutions,
                ["targetKind"] = wrongTarget.FirstDivergence.Kind,
                ["timelineKind"] = missingTimeline.FirstDivergence.Kind,
                ["adjustmentKind"] = wrongAdjustment.FirstDivergence.Kind,
                ["cardStateKind"] = wrongCheckpoint.FirstDivergence.Kind,
                ["unobservableRegenRows"] =
                    missingRegenInput.UnobservableServerAdjustmentRows,
            },
        }.ToString(Formatting.Indented));
        return 0;
    }
}
