using System.Security.Cryptography;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Analysis;

/// <summary>
/// Builds a reproducible balance report for one BazaarPlusPlus representative
/// lineup. The report deliberately uses common random seeds for the full board,
/// every single-card ablation and every two-card ablation, so marginal values and
/// pair synergies are comparisons of the board rather than comparisons of luck.
/// </summary>
public static class LineupAnalyzer
{
    private sealed record CardSpec(Guid Id, string Name, int Slot, int Size,
                                   ETier Tier, EEnchantmentType? Enchantment);

    private sealed record CurvePoint(int Second, double Damage, double Defense,
                                     double Shield, double Heal, double Regen);

    private sealed record Variant(double Score, double Offense, double Defense,
                                  List<CurvePoint> Curve, CombatResult Representative,
                                  int MissingCards);

    private sealed record Edge(InteractionEndpoint Source, InteractionEndpoint Target,
                               int Count, long Amount, int FirstMs,
                               string Kinds, string Details);

    public static int Run(CardRepository repo, string[] args)
    {
        var clustersPath = ArgValue(args, "--clusters");
        var htmlPath = ArgValue(args, "--html");
        if (clustersPath is null || htmlPath is null)
        {
            Console.Error.WriteLine("lineup-analysis requires --clusters PATH and --html PATH");
            return 1;
        }
        if (!File.Exists(clustersPath))
        {
            Console.Error.WriteLine($"no cluster file at {clustersPath}");
            return 1;
        }

        var heroWanted = ArgValue(args, "--hero") ?? "Dooley";
        var rankWanted = ParseInt(args, "--rank", 1, 1, 100);
        var seconds = ParseInt(args, "--seconds", 20, 1, 120);
        var day = ParseInt(args, "--day", 13, 1, 99);
        var hp = ParseInt(args, "--hp", 1_000_000, 1, int.MaxValue);
        var sampleCount = ParseInt(args, "--samples", 9, 1, 1000);
        var defenseWeight = ParseDouble(args, "--defense-weight", 0.5, 0, 100);
        var seeds = Enumerable.Range(0, sampleCount).Select(i => 12345 + i * 7919).ToArray();

        var root = JObject.Parse(File.ReadAllText(clustersPath));
        var hero = (root["heroes"] ?? new JArray()).FirstOrDefault(candidate =>
            string.Equals((string?)candidate["hero"], heroWanted,
                          StringComparison.OrdinalIgnoreCase));
        if (hero is null)
        {
            Console.Error.WriteLine($"no hero named {heroWanted} in {clustersPath}");
            return 1;
        }

        var cluster = (hero["clusters"] ?? new JArray()).Skip(rankWanted - 1).FirstOrDefault();
        if (cluster is null)
        {
            Console.Error.WriteLine($"{heroWanted} has no cluster rank {rankWanted}");
            return 1;
        }

        var specs = ParseSpecs(cluster).OrderBy(card => card.Slot).ToList();
        if (specs.Count == 0)
        {
            Console.Error.WriteLine("selected cluster has no representative cards");
            return 1;
        }

        var display = DisplayCatalog.Load(repo, ArgValue(args, "--art"));
        var displayNameBySlot = specs.ToDictionary(card => card.Slot,
            card => display.Name(card.Id, card.Name));

        var rules = new CombatRules
        {
            BurnDecayIsPercent = ArgValue(args, "--burn-decay") != "flat",
            CritEnabled = !args.Contains("--no-crit"),
            TempoEnabled = !args.Contains("--no-tempo"),
            // Include the sample at exactly X seconds. The extra frame does not
            // alter any value displayed at X and keeps the normal frame loop intact.
            MaxCombatMs = checked(seconds * 1000 + CombatRules.DefaultFrameMs),
        };

        var cache = new Dictionary<string, Variant>();
        Variant Measure(HashSet<int> removed)
        {
            var key = string.Join(",", removed.OrderBy(slot => slot));
            if (cache.TryGetValue(key, out var found)) return found;
            var measured = MeasureVariant(repo, specs, removed, hp, day, seconds,
                                          defenseWeight, rules, seeds);
            cache[key] = measured;
            return measured;
        }

        var full = Measure(new HashSet<int>());
        var without = specs.ToDictionary(card => card.Slot,
            card => Measure(new HashSet<int> { card.Slot }));

        var marginal = specs.ToDictionary(card => card.Slot,
            card => full.Score - without[card.Slot].Score);
        var synergy = new double[specs.Count, specs.Count];
        for (var i = 0; i < specs.Count; i++)
        {
            synergy[i, i] = marginal[specs[i].Slot];
            for (var j = i + 1; j < specs.Count; j++)
            {
                var a = specs[i].Slot;
                var b = specs[j].Slot;
                var withoutBoth = Measure(new HashSet<int> { a, b });
                var value = full.Score - without[a].Score - without[b].Score
                            + withoutBoth.Score;
                synergy[i, j] = value;
                synergy[j, i] = value;
            }
        }

        var interactionEvents = full.Representative.Interactions
            .Where(e => e.Source.Side == 0)
            .ToList();
        var edges = interactionEvents
            .GroupBy(e => new { e.Source, e.Target })
            .Select(group => new Edge(
                group.Key.Source, group.Key.Target, group.Count(),
                group.Sum(e => (long)Math.Abs(e.Amount)), group.Min(e => e.Ms),
                string.Join(", ", group.Select(e => e.Kind).Distinct().Order()),
                string.Join(", ", group.Select(e => e.Detail).Distinct().Order())))
            .OrderByDescending(edge => edge.Count)
            .ThenByDescending(edge => edge.Amount)
            .ToList();

        var directed = new int[specs.Count, specs.Count];
        var indexBySlot = specs.Select((card, index) => (card.Slot, index))
                               .ToDictionary(pair => pair.Slot, pair => pair.index);
        foreach (var e in interactionEvents)
            if (e.Source.Kind is "item" or "skill" && e.Target.Kind is "item" or "skill"
                && indexBySlot.TryGetValue(e.Source.Slot, out var source)
                && indexBySlot.TryGetValue(e.Target.Slot, out var target))
                directed[source, target]++;

        var uses = full.Representative.Events
            .Where(e => e.Kind == "use" && e.Side == 0)
            .GroupBy(e => e.Slot)
            .ToDictionary(group => group.Key,
                          group => (Count: group.Count(), First: group.Min(e => e.Ms)));

        var cardRows = specs.Select(card =>
        {
            var sourced = interactionEvents.Where(e => e.Source.Slot == card.Slot
                                                       && e.Source.Kind == "item").ToList();
            var firstInteraction = sourced.Count == 0 ? (int?)null : sourced.Min(e => e.Ms);
            var firstUse = uses.TryGetValue(card.Slot, out var use) ? use.First : (int?)null;
            var first = new[] { firstInteraction, firstUse }.Where(value => value.HasValue)
                                                          .Select(value => value!.Value)
                                                          .DefaultIfEmpty(-1).Min();
            return new JObject
            {
                ["slot"] = card.Slot,
                ["name"] = displayNameBySlot[card.Slot],
                ["art"] = display.ArtDataUri(card.Name),
                ["tier"] = card.Tier.ToString(),
                ["enchantment"] = card.Enchantment?.ToString(),
                ["size"] = card.Size,
                ["marginal"] = Round(marginal[card.Slot]),
                ["marginalPercent"] = full.Score == 0 ? 0 : Round(100 * marginal[card.Slot] / full.Score),
                ["scoreWithout"] = Round(without[card.Slot].Score),
                ["firstMs"] = first,
                ["useCount"] = uses.TryGetValue(card.Slot, out use) ? use.Count : 0,
                ["interactionCount"] = sourced.Count,
                ["observedAmount"] = sourced.Sum(e => (long)Math.Abs(e.Amount)),
            };
        }).OrderByDescending(row => (double?)row["marginal"] ?? 0).ToList();

        var payload = new JObject
        {
            ["meta"] = new JObject
            {
                ["hero"] = HeroName((string?)hero["hero"] ?? heroWanted),
                ["rank"] = rankWanted,
                ["windowStart"] = root["window"]?["start"],
                ["windowEnd"] = root["window"]?["end"],
                ["sourceGeneratedAt"] = root["source_generated_at"],
                ["clusterFile"] = Path.GetFullPath(clustersPath),
                ["gameData"] = Path.GetFullPath(repo.SourcePath),
                ["gameDataSha256"] = Sha256(repo.SourcePath),
                ["samples"] = sampleCount,
                ["seconds"] = seconds,
                ["day"] = day,
                ["hp"] = hp,
                ["defenseWeight"] = defenseWeight,
                ["rules"] = rules.Describe(),
                ["coverage"] = full.Representative.Coverage.Report(),
                ["coverageClean"] = full.Representative.Coverage.IsClean,
                ["missingCards"] = full.MissingCards,
                ["prevalence"] = cluster["hero_completed_run_prevalence_percent"],
                ["tenWinRate"] = cluster["ten_win_rate_percent"],
            },
            ["summary"] = new JObject
            {
                ["score"] = Round(full.Score),
                ["offense"] = Round(full.Offense),
                ["defense"] = Round(full.Defense),
                ["cardCount"] = specs.Count,
                ["variantCount"] = cache.Count,
                ["interactionEventCount"] = interactionEvents.Count,
            },
            ["cards"] = new JArray(cardRows),
            ["curve"] = new JArray(full.Curve.Select(point => new JObject
            {
                ["second"] = point.Second,
                ["damage"] = Round(point.Damage),
                ["defense"] = Round(point.Defense),
                ["shield"] = Round(point.Shield),
                ["heal"] = Round(point.Heal),
                ["regen"] = Round(point.Regen),
            })),
            ["edges"] = new JArray(edges.Select(edge => new JObject
            {
                ["source"] = Label(edge.Source, displayNameBySlot),
                ["target"] = Label(edge.Target, displayNameBySlot),
                ["sourceSlot"] = edge.Source.Slot,
                ["targetSlot"] = edge.Target.Slot,
                ["count"] = edge.Count,
                ["amount"] = edge.Amount,
                ["firstMs"] = edge.FirstMs,
                ["kinds"] = TranslateTerms(edge.Kinds),
                ["details"] = TranslateTerms(edge.Details),
            })),
            ["matrix"] = new JObject
            {
                ["labels"] = new JArray(specs.Select(card =>
                    $"{card.Slot}: {displayNameBySlot[card.Slot]}")),
                ["interaction"] = Matrix(directed),
                ["synergy"] = Matrix(synergy),
            },
        };

        var output = Path.GetFullPath(htmlPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        WriteHtml(output, payload);
        if (ArgValue(args, "--json") is { } jsonPath)
        {
            var jsonOutput = Path.GetFullPath(jsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(jsonOutput)!);
            File.WriteAllText(jsonOutput, payload.ToString(Formatting.Indented));
        }

        Console.WriteLine($"lineup: {(string?)hero["hero"] ?? heroWanted} #{rankWanted}, "
                          + $"{specs.Count} cards, {sampleCount} common seeds, "
                          + $"{cache.Count} board variants");
        Console.WriteLine($"score={full.Score:F1} offense={full.Offense:F1} "
                          + $"defense={full.Defense:F1} coverage="
                          + (full.Representative.Coverage.IsClean ? "complete" : "partial"));
        Console.WriteLine($"analysis written to {output}");
        return full.MissingCards == 0 ? 0 : 2;
    }

    private static Variant MeasureVariant(CardRepository repo, List<CardSpec> specs,
                                          HashSet<int> removed, int hp, int day,
                                          int seconds, double defenseWeight,
                                          CombatRules rules, int[] seeds)
    {
        double score = 0, offense = 0, defense = 0;
        var curves = Enumerable.Range(0, seconds + 1)
            .Select(second => new double[5]).ToArray();
        CombatResult? representative = null;
        var missing = 0;

        foreach (var seed in seeds)
        {
            var (board, absent) = Build(repo, specs, removed, hp);
            missing = Math.Max(missing, absent);
            var dummy = new Combatant
            {
                CombatantId = ECombatantId.Opponent,
                Label = "analysis dummy",
                HealthMax = hp,
                Health = hp,
            };
            var result = new CombatEngine(new RunContext
            {
                Day = (uint)day,
                Player = board,
                Opponent = dummy,
            }, rules, seed).Run();
            representative ??= result;

            var runOffense = CombatEngine.Offense(result.PlayerOutput);
            var shield = result.PlayerOutput.GetValueOrDefault("shield");
            var heal = result.PlayerOutput.GetValueOrDefault("heal");
            var regen = result.PlayerOutput.GetValueOrDefault("regen");
            var runDefense = shield + heal + regen;
            offense += runOffense;
            defense += runDefense;
            score += runOffense + defenseWeight * runDefense;

            for (var second = 0; second <= seconds; second++)
            {
                var sample = result.Trace.LastOrDefault(point => point.Ms <= second * 1000)
                             ?? result.Trace[0];
                var outAt = CombatEngine.Offense(sample.Player.Ledger);
                var shieldAt = sample.Player.Ledger.GetValueOrDefault("shield");
                var healAt = sample.Player.Ledger.GetValueOrDefault("heal");
                var regenAt = sample.Player.Ledger.GetValueOrDefault("regen");
                curves[second][0] += outAt;
                curves[second][1] += shieldAt + healAt + regenAt;
                curves[second][2] += shieldAt;
                curves[second][3] += healAt;
                curves[second][4] += regenAt;
            }
        }

        var count = seeds.Length;
        return new Variant(
            score / count, offense / count, defense / count,
            curves.Select((values, second) => new CurvePoint(
                second, values[0] / count, values[1] / count,
                values[2] / count, values[3] / count, values[4] / count)).ToList(),
            representative!, missing);
    }

    private static (Combatant Board, int Missing) Build(CardRepository repo,
                                                         List<CardSpec> specs,
                                                         HashSet<int> removed,
                                                         int hp)
    {
        var board = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "lineup",
            HealthMax = hp,
            Health = hp,
        };
        var missing = 0;
        foreach (var spec in specs)
        {
            if (removed.Contains(spec.Slot)) continue;
            if (!repo.Items.TryGetValue(spec.Id, out var template))
            {
                missing++;
                continue;
            }
            var card = new CardInstance(template, spec.Tier, spec.Enchantment,
                                        (EContainerSocketId)spec.Slot)
            {
                Owner = board,
            };
            board.HandInventory.AddItem(card, (EContainerSocketId)spec.Slot, true);
        }
        return (board, missing);
    }

    private static IEnumerable<CardSpec> ParseSpecs(JToken cluster)
    {
        foreach (var card in cluster["representative_cards"] ?? new JArray())
        {
            if (!Guid.TryParse((string?)card["id"], out var id)) continue;
            if (!Enum.TryParse((string?)card["tier_name"], out ETier tier))
                tier = ETier.Bronze;
            EEnchantmentType? enchantment = Enum.TryParse(
                (string?)card["enchantment"], out EEnchantmentType parsed) ? parsed : null;
            yield return new CardSpec(id, (string?)card["name"] ?? id.ToString(),
                                      (int?)card["slot"] ?? 0,
                                      Math.Max(1, (int?)card["size_slots"] ?? 1),
                                      tier, enchantment);
        }
    }

    private static JArray Matrix(int[,] matrix)
        => new(Enumerable.Range(0, matrix.GetLength(0)).Select(row =>
            new JArray(Enumerable.Range(0, matrix.GetLength(1))
                                 .Select(column => matrix[row, column]))));

    private static JArray Matrix(double[,] matrix)
        => new(Enumerable.Range(0, matrix.GetLength(0)).Select(row =>
            new JArray(Enumerable.Range(0, matrix.GetLength(1))
                                 .Select(column => Round(matrix[row, column])))));

    private static string Label(InteractionEndpoint endpoint,
                                Dictionary<int, string> displayNameBySlot)
    {
        var name = endpoint.Kind == "pool"
            ? TranslateTerms(endpoint.Name)
            : displayNameBySlot.GetValueOrDefault(endpoint.Slot, endpoint.Name);
        return endpoint.Kind == "pool" ? name
            : endpoint.Slot >= 0 ? $"{endpoint.Slot}: {name}" : name;
    }

    private static string HeroName(string name) => name switch
    {
        "Dooley" => "多利",
        "Pygmalien" => "皮格马利恩",
        "Vanessa" => "凡妮莎",
        "Mak" => "麦克",
        "Jules" => "朱尔斯",
        "Stelle" => "斯黛尔",
        "Karnok" => "卡诺克",
        "TheDragons" => "巨龙",
        _ => name,
    };

    private static string TranslateTerms(string text)
    {
        var translated = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["trigger"] = "触发",
            ["charge"] = "充能",
            ["aura"] = "光环",
            ["damage"] = "伤害",
            ["shield"] = "护盾",
            ["heal"] = "治疗",
            ["heal-requested"] = "治疗请求量",
            ["card-attribute"] = "物品属性",
            ["player-attribute"] = "玩家属性",
            ["Health"] = "生命",
            ["HealthMax"] = "生命上限",
            ["HealthRegen"] = "再生",
            ["Regen"] = "再生",
            ["Burn"] = "燃烧",
            ["Poison"] = "中毒",
            ["Slow"] = "减速",
            ["Freeze"] = "冻结",
            ["PercentDamageReduction"] = "百分比减伤",
            ["FlatDamageReduction"] = "固定减伤",
            ["Tempo"] = "节奏",
            ["Rage"] = "怒气",
            ["CooldownMax"] = "冷却时间",
            ["cooldown-progress"] = "冷却进度",
            ["DamageAmount"] = "伤害值",
            ["BurnApplyAmount"] = "燃烧施加值",
            ["ShieldApplyAmount"] = "护盾值",
            ["HealAmount"] = "治疗值",
            ["ChargeAmount"] = "充能值",
            ["CritChance"] = "暴击率",
            ["Multicast"] = "多重施放",
            ["TTriggerOnItemUsed"] = "物品使用时",
            ["TTriggerOnCardPerformedHaste"] = "物品施加加速时",
            ["TTriggerOnCardCritted"] = "物品暴击时",
            ["TTriggerOnBeforeCardDestroyed"] = "物品即将被摧毁时",
            ["TTriggerOnFightStart"] = "战斗开始时",
        };
        foreach (var (source, target) in translated.OrderByDescending(pair => pair.Key.Length))
            text = text.Replace(source, target, StringComparison.Ordinal);
        return text;
    }

    private static void WriteHtml(string path, JObject payload)
    {
        var html = ReadAsset("analysis.html")
            .Replace("/*__ANALYSIS_CSS__*/", ReadAsset("analysis.css"))
            .Replace("/*__ANALYSIS_JS__*/", ReadAsset("analysis.js"))
            .Replace("/*__ANALYSIS_DATA__*/null",
                     payload.ToString(Formatting.None).Replace("</", "<\\/"));
        File.WriteAllText(path, html);
    }

    private static string ReadAsset(string name)
    {
        using var stream = typeof(LineupAnalyzer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is missing from the build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static double Round(double value) => Math.Round(value, 2);

    private static int ParseInt(string[] args, string key, int fallback, int min, int max)
        => int.TryParse(ArgValue(args, key), out var value)
            ? Math.Clamp(value, min, max) : fallback;

    private static double ParseDouble(string[] args, string key, double fallback,
                                      double min, double max)
        => double.TryParse(ArgValue(args, key), out var value)
            ? Math.Clamp(value, min, max) : fallback;

    private static string? ArgValue(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
