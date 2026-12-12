using System.Reflection;
using System.Reflection.Emit;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarSandbox.RunSim;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Engine;

/// <summary>
/// rules-coverage [--ghosts pool.jsonl] [--all]
///
/// A trigger nothing publishes never fires and no report says so (Coverage counts only actions and auras
/// that were reached). This lists, for every ability, aura, quest and enchantment of every card that can
/// appear in a run, the trigger, action, aura, condition, target, value, prerequisite, spawn filter,
/// constraint and behaviour types the simulator does not publish or read, with the cards (and, with
/// --ghosts, how many of the pool's boards hold one), and the JSON members the shipped types silently drop.
///
/// What the simulator does is read off its own code, not a list kept by hand: the triggers it publishes
/// are the type arguments of its Notify / NotifyCardPerformed / Announce calls, the actions it runs are
/// the types ActionExecutor.Execute and CombatEngine.ApplyAura test for, and what the run layer's readers
/// of raw JSON know are the type names in those methods. Conditions, targets, values and prerequisites of
/// items and skills are the shipped code's own, so those are listed only when they ask the simulator for
/// run state it does not keep (Unkept).
/// </summary>
public static class RulesCoverage
{
    private static readonly OpCode[] OneByte = new OpCode[256], TwoByte = new OpCode[256];

    static RulesCoverage()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode op)
            {
                var value = (ushort)op.Value;
                if (value < 0x100) OneByte[value] = op;
                else if ((value & 0xff00) == 0xfe00) TwoByte[value & 0xff] = op;
            }
    }

    private static IEnumerable<(OpCode Op, int Token)> Tokens(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null) yield break;
        for (var i = 0; i < il.Length;)
        {
            var op = il[i] == 0xfe && i + 1 < il.Length ? TwoByte[il[i + 1]] : OneByte[il[i]];
            i += op.Size;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                default:
                    var token = BitConverter.ToInt32(il, i);
                    i += 4;
                    if (op.OperandType is OperandType.InlineType or OperandType.InlineString or OperandType.InlineMethod or OperandType.InlineTok)
                        yield return (op, token);
                    break;
            }
        }
    }

    private static readonly BindingFlags Everything = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>A type's methods and those of its compiler-made nested types (lambdas, local functions).</summary>
    private static IEnumerable<MethodBase> Methods(Type type)
        => type.GetMethods(Everything).Cast<MethodBase>().Concat(type.GetConstructors(Everything)).Concat(type.GetNestedTypes(Everything).SelectMany(Methods));

    private static IEnumerable<MethodBase> Named(Type type, params string[] names)
        => Methods(type).Where(m => names.Any(n => m.Name == n || m.Name.StartsWith($"<{n}>", StringComparison.Ordinal)
                                                   || m.DeclaringType!.Name.Contains($"<{n}>", StringComparison.Ordinal)));

    private static HashSet<string> Literals(IEnumerable<MethodBase> methods)
        => methods.SelectMany(m => Tokens(m).Where(t => t.Op == OpCodes.Ldstr).Select(t => m.Module.ResolveString(t.Token))).ToHashSet();

    private static HashSet<string> TestedTypes(IEnumerable<MethodBase> methods)
        => methods.SelectMany(m => Tokens(m).Where(t => t.Op == OpCodes.Isinst)
            .Select(t => Resolve(() => m.Module.ResolveType(t.Token, Arguments(m.DeclaringType), MethodArguments(m)))?.Name ?? "")).ToHashSet();

    private static Type[]? Arguments(Type? type) => type is { IsGenericType: true } ? type.GetGenericArguments() : null;
    private static Type[]? MethodArguments(MethodBase method) => method is MethodInfo { IsGenericMethod: true } m ? m.GetGenericArguments() : null;
    private static T? Resolve<T>(Func<T> resolve) where T : class { try { return resolve(); } catch (ArgumentException) { return null; } catch (BadImageFormatException) { return null; } }

    /// <summary>The triggers the engine and the run phase publish, plus the three reached another way: a card's
    /// use and the fight's start (CombatEngine.BeginUse, Run) and the run's start (StartingSocketEffects).</summary>
    internal static HashSet<string> PublishedTriggers()
    {
        var published = new HashSet<string> { "TTriggerOnCardFired", nameof(TTriggerOnFightStarted), "TTriggerOnRunStarted", nameof(TTriggerOr) };
        foreach (var type in typeof(RulesCoverage).Assembly.GetTypes())
            foreach (var method in Methods(type).Distinct())
                foreach (var (op, token) in Tokens(method))
                {
                    if (op != OpCodes.Call && op != OpCodes.Callvirt) continue;
                    if (Resolve(() => method.Module.ResolveMethod(token, Arguments(method.DeclaringType), MethodArguments(method))) is not MethodInfo { IsGenericMethod: true } called) continue;
                    if (called.Name is not ("Notify" or "Dispatch" or "NotifyCardPerformed" or "Announce" or "AnnounceFlight")) continue;
                    foreach (var argument in called.GetGenericArguments())
                        if (!argument.IsGenericParameter && typeof(TTriggerBase).IsAssignableFrom(argument)) published.Add(argument.Name);
                }
        return published;
    }

    /// <summary>Shipped conditions that ask for run state the simulator does not keep.</summary>
    private static readonly Dictionary<string, string> Unkept = new()
    {
        ["TRunConditionalHasVisitedEncounter"] = "RunContext.HasVisitedEncounter is always false",
        ["TRunConditionalPlayMode"] = "RunContext.PlayMode is always Unranked",
        ["TRunConditionalGameMode"] = "RunContext.GameModeId is empty",
        ["TCardConditionalTriggerEffectOwner"] = "no trigger event of the engine names an effect owner",
    };

    /// <summary>Members the shipped types do not have but the simulator reads from the raw rows.</summary>
    private static readonly HashSet<(string Type, string Member)> ReadRaw = new() { ("TActionGameSpawnCards", "Attributes") };

    /// <summary>Text, art and bookkeeping members no rule reads.</summary>
    private static readonly HashSet<string> Plain = new()
    {
        "$type", "Localization", "TranslationKey", "InternalName", "InternalDescription", "InternalTags", "VFXConfig", "MigrationData", "ArtKey", "AudioKey",
        "CardPackId", "Version", "Key", "Tooltips", "TooltipIds", "Id",
    };

    public static int Execute(CardRepository repo, string[] args)
    {
        var all = args.Contains("--all");
        var index = Array.IndexOf(args, "--ghosts");
        var boards = new Dictionary<string, int>();
        if (index >= 0)
            foreach (var line in File.ReadLines(args[index + 1]))
                foreach (var id in ((JArray)JObject.Parse(line)["cards"]!).Select(c => (string)c["id"]!).Distinct())
                    boards[id] = boards.GetValueOrDefault(id) + 1;

        var published = PublishedTriggers();
        var actions = TestedTypes(Named(typeof(ActionExecutor), "Execute"));
        var auras = TestedTypes(Named(typeof(CombatEngine), "ApplyAura"));
        var stepActions = Literals(Named(typeof(RunSimulator), "RunAction", "RunAbilities", "Exclusion"));
        var stepTargets = Literals(Named(typeof(RunSimulator), "Targets", "Amount"));
        var stepValues = Literals(Named(typeof(CardRules), "Value")).Concat(Literals(Named(typeof(RunSimulator), "Amount"))).ToHashSet();
        var conditions = Literals(Named(typeof(CardRules), "Matches"));
        var prerequisites = Literals(Named(typeof(CardRules), "Prerequisites", "RunCondition", "PlayerCondition"));
        var spawns = Literals(Methods(typeof(SpawnQuery))).Concat(Literals(Methods(typeof(Transforms)))).ToHashSet();
        var pedestals = Literals(Named(typeof(RunSimulator), "PedestalEligible", "Pedestal"));
        var pages = Literals(Methods(typeof(RunSimulator)).Where(m => m.Name is "Abilities" or "AbilitiesOn" or "OnPage" or "SoldAtEncounter" or "TinyDealt" || m.Name.Contains("<Abilities"))
            .Concat(Named(typeof(RunSimulator), "get_SellsHere")).Concat(Named(typeof(RunData), "Sale")));

        var gaps = new Dictionary<(string Kind, string Type), Dictionary<string, (string Name, int Boards)>>();
        var known = 0;
        void Gap(string kind, string type, JObject card)
        {
            if (!gaps.TryGetValue((kind, type), out var cards)) gaps[(kind, type)] = cards = new();
            cards[(string)card["Id"]!] = ((string?)card["InternalName"] ?? "?", boards.GetValueOrDefault((string)card["Id"]!));
        }
        void Check(string kind, string? type, HashSet<string> handled, JObject card)
        {
            if (type is null) return;
            if (handled.Contains(type)) known++;
            else Gap(kind, type, card);
        }

        // A typed card's effects: what the engine must publish or run itself.
        void Typed(JToken token, JObject card, string? member)
        {
            if (token is JArray array) { foreach (var item in array) Typed(item, card, member); return; }
            if (token is not JObject obj) return;
            var type = (string?)obj["$type"];
            if (type is not null)
            {
                if (type.StartsWith("TTrigger", StringComparison.Ordinal)) Check("trigger", type, published, card);
                else if (type.StartsWith("TAuraAction", StringComparison.Ordinal)) Check("aura action", type, auras, card);
                else if (type.StartsWith("TAction", StringComparison.Ordinal) && member is not "Cost") Check("action", type, actions, card);
                else if (Unkept.ContainsKey(type)) Gap("state the simulator does not keep", type + " (" + Unkept[type] + ")", card);
                else if (type.StartsWith("TSpawn", StringComparison.Ordinal) || type.StartsWith("Constraint", StringComparison.Ordinal))
                {
                    if (type is not ("TSpawnContextQuery" or "TSpawnGroup")) Check("spawn", type, spawns, card);
                }
                if (Shipped.TryGetValue(type, out var shipped))
                {
                    foreach (var property in obj.Properties())
                        if (!Plain.Contains(property.Name) && property.Value.Type != JTokenType.Null && !(property.Value is JContainer { Count: 0 })
                            && !shipped.Contains(property.Name) && !ReadRaw.Contains((type, property.Name)))
                            Gap("member the shipped type drops", $"{type}.{property.Name}", card);
                }
                else Gap("type not in the shipped DLL", type, card);
            }
            foreach (var property in obj.Properties()) Typed(property.Value, card, property.Name);
        }

        // An encounter's abilities: what the run layer's readers of raw JSON know.
        void Step(JToken token, JObject card, string member)
        {
            if (token is JArray array) { foreach (var item in array) Step(item, card, member); return; }
            if (token is not JObject obj) return;
            var type = (string?)obj["$type"];
            if (type is not null)
            {
                if (type.StartsWith("TTrigger", StringComparison.Ordinal)) Check("encounter trigger", type, pages, card);
                else if (type.StartsWith("TAction", StringComparison.Ordinal)) Check("encounter action", type, stepActions, card);
                else if (type.StartsWith("TCardConditional", StringComparison.Ordinal)) Check("encounter condition", type, conditions, card);
                else if (type.StartsWith("TPrerequisite", StringComparison.Ordinal) || type.StartsWith("TRunConditional", StringComparison.Ordinal)
                         || type.StartsWith("TPlayerConditional", StringComparison.Ordinal)) Check("encounter prerequisite", type, prerequisites, card);
                else if (type.StartsWith("TReferenceValue", StringComparison.Ordinal) && member is not "Limit") Check("encounter value", type, stepValues, card);
                else if (type.StartsWith("TPedestalBehavior", StringComparison.Ordinal)) Check("pedestal", type, pedestals, card);
                else if (type.StartsWith("TSpawnContext", StringComparison.Ordinal)) { if (type != "TSpawnContextQuery") Gap("encounter spawn", type, card); }
                else if (type.StartsWith("TSpawn", StringComparison.Ordinal) && type != "TSpawnGroup" || type.StartsWith("Constraint", StringComparison.Ordinal))
                    Check("encounter spawn", type, spawns, card);
                if (type.StartsWith("TAction", StringComparison.Ordinal) && obj["Target"] is JObject target
                    && (string?)target["TargetSection"] is "SelectionSet" && type is not "TActionCardModifyAttribute")
                    Gap("encounter target", type + " on SelectionSet", card);
            }
            foreach (var property in obj.Properties()) Step(property.Value, card, property.Name);
        }

        using var connection = new SqliteConnection($"Data Source={repo.SourcePath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Data FROM cards";
        using var reader = command.ExecuteReader();
        var cardsRead = 0;
        while (reader.Read())
        {
            var card = JObject.Parse(reader.GetString(0));
            var name = (string?)card["InternalName"] ?? "";
            if (!all && ((string?)card["SpawningEligibility"] == "Never" || name.Contains("Tutorial") || name.StartsWith("[DEBUG", StringComparison.OrdinalIgnoreCase))) continue;
            cardsRead++;
            var type = (string?)card["$type"] ?? "";
            var parts = new[] { "Abilities", "Auras", "Quests", "Enchantments", "SelectionContext", "SelectionCriteria", "Behavior", "RewardVictory", "RewardDefeat" };
            foreach (var part in parts)
                if (card[part] is JContainer token)
                {
                    if (type.StartsWith("TCardEncounter", StringComparison.Ordinal)) Step(token, card, part);
                    else Typed(token, card, part);
                }
        }

        Console.WriteLine($"rules-coverage: {cardsRead} cards{(all ? "" : " (not Never, not tutorial)")}, {published.Count} published trigger types, "
                          + $"{known} effect parts handled, {gaps.Count} gaps{(boards.Count > 0 ? ", boards from the pool" : "")}");
        foreach (var (key, cards) in gaps.OrderByDescending(g => g.Value.Values.Sum(c => c.Boards)).ThenBy(g => g.Key))
            Console.WriteLine($"{key.Kind} | {key.Type} | {cards.Count} cards{(boards.Count > 0 ? $" on {cards.Values.Sum(c => c.Boards)} boards" : "")} | "
                              + string.Join(", ", cards.Values.OrderByDescending(c => c.Boards).Take(8).Select(c => c.Name + (c.Boards > 0 ? $" x{c.Boards}" : ""))));
        return gaps.Count == 0 ? 0 : 1;
    }

    /// <summary>Each shipped type's members, by type name.</summary>
    private static readonly Dictionary<string, HashSet<string>> Shipped = typeof(TTriggerBase).Assembly.GetTypes()
        .Where(t => !t.IsAbstract && !t.IsInterface && t.Name.Length > 1 && (t.Name[0] == 'T' || t.Name.StartsWith("Constraint", StringComparison.Ordinal)))
        .GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(p => p.Name).Concat(t.GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => f.Name))).ToHashSet());
}
