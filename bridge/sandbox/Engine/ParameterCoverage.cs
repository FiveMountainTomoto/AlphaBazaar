using BazaarGameShared.Domain.Core.Types;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Engine;

/// <summary>Audit raw input as well as typed actions, so a tolerant-deserializer
/// drop or a newly introduced composite cannot hide a parameter from coverage.</summary>
public static class ParameterCoverage
{
    public static int SelfTest(CardRepository repo)
    {
        try { return ParameterChecks.Execute(repo); }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    public static int Execute(CardRepository repo)
    {
        var durations = new SortedDictionary<(string Action, string Duration), HashSet<string>>();
        var attributes = new SortedDictionary<string, HashSet<string>>();
        var targetNames = Enum.GetNames<ECardAttributeType>()
            .Where(n => n.EndsWith("Targets", StringComparison.Ordinal)).ToHashSet();
        void Add<TKey>(IDictionary<TKey, HashSet<string>> map, TKey key, string card) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var cards)) map[key] = cards = new();
            cards.Add(card);
        }
        void Walk(JToken token, string card)
        {
            if (token is JObject obj)
            {
                if ((string?)obj["$type"] is { } action && action.StartsWith("TAction", StringComparison.Ordinal)
                    && obj.TryGetValue("Duration", out var duration))
                {
                    var type = duration is JObject durationObject ? (string?)durationObject["$type"] : null;
                    Add(durations, (action, type is null ? "null" : type == "TDeterminantDuration"
                        ? type + "/" + (string?)duration["DurationType"] : type), card);
                }
                foreach (var property in obj.Properties())
                {
                    if (targetNames.Contains(property.Name)) Add(attributes, property.Name, card);
                    Walk(property.Value, card);
                }
            }
            else if (token is JArray array)
                foreach (var value in array) Walk(value, card);
            else if (token.Type == JTokenType.String && targetNames.Contains((string)token!))
                Add(attributes, (string)token!, card);
        }

        // Load() has already extracted zip inputs to this same cache path.
        var path = repo.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetTempPath(), "bazaar_sandbox_gamedata.db") : repo.SourcePath;
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Data FROM cards";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var card = JObject.Parse(reader.GetString(0));
            Walk(card, (string?)card["InternalName"] ?? (string)card["Id"]!);
        }
        var missing = 0;
        Console.WriteLine("Action | Duration | Cards | Consumed in fights / reason");
        foreach (var ((action, duration), cards) in durations)
        {
            var reason = ActionExecutor.DurationConsumption(action, duration);
            if (reason is null) missing++;
            Console.WriteLine($"{action} | {duration} | {cards.Count} | {reason ?? "UNHANDLED"}");
        }
        Console.WriteLine("Attribute | Cards | Runtime consumers");
        foreach (var (attribute, cards) in attributes)
        {
            var consumers = ActionExecutor.TargetParameters.Where(p => p.Value.ToString() == attribute)
                .Select(p => p.Key.Name).Order().ToArray();
            if (consumers.Length == 0) missing++;
            Console.WriteLine($"{attribute} | {cards.Count} | {(consumers.Length == 0 ? "UNHANDLED" : string.Join(", ", consumers))}");
        }
        Console.WriteLine($"param-coverage: {durations.Count} duration pairs, {attributes.Count} target attributes; {missing} unhandled");
        return missing == 0 ? 0 : 1;
    }
}
