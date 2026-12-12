using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>A card of a live snapshot (tools/bazaar_plugin StateDump: state.json "cards").</summary>
public sealed record LiveCard(string Id, Guid Template, string Name, string Type, string Size, string Tier, string? Owner,
                              string? Section, int? Socket, string? Enchant, string[] Tags, JObject Attributes)
{
    public int Cells => Size switch { "Small" => 1, "Medium" => 2, "Large" => 3, _ => 1 };
    public int? Attribute(string name) => (int?)Attributes[name];

    public static LiveCard Parse(JObject c)
    {
        var socket = (string?)c["socket"];
        int? at = socket is not null && socket.StartsWith("Socket_") && int.TryParse(socket[7..], out var n) ? n : null;
        return new LiveCard((string?)c["id"] ?? "", Guid.TryParse((string?)c["template"], out var t) ? t : Guid.Empty,
            (string?)c["name"] ?? "?", (string?)c["type"] ?? "", (string?)c["size"] ?? "", (string?)c["tier"] ?? "Bronze",
            (string?)c["owner"], (string?)c["section"], at, (string?)c["enchant"],
            (c["tags"] as JArray)?.Select(x => (string?)x ?? "").ToArray() ?? Array.Empty<string>(),
            c["attributes"] as JObject ?? new JObject());
    }
}

/// <summary>
/// One live snapshot, read the way the bridge needs it. The player's held cards are the ones they own that are
/// not on offer (a card being bought is moved locally before the server answers, so it can be both).
/// </summary>
public sealed class LiveSnapshot
{
    public readonly JObject Raw;
    public readonly string Page, AppState, PlayMode, Hero;
    public readonly Guid? EncounterId;
    public readonly int? RerollCost, RerollsRemaining;
    public readonly int Day, Hour, Victories, Losses;
    public readonly Dictionary<string, int> Player = new();
    public readonly List<LiveCard> Cards, Selection, Board, Stash, Skills, SocketEffects;

    public LiveSnapshot(JObject raw)
    {
        Raw = raw;
        var run = raw["run"] as JObject ?? new JObject();
        var state = raw["state"] as JObject ?? new JObject();
        Page = (string?)state["name"] ?? "";
        AppState = (string?)raw["app_state"] ?? "";
        PlayMode = (string?)run["play_mode"] ?? "";
        Day = (int?)run["day"] ?? 0;
        Hour = (int?)run["hour"] ?? 0;
        Victories = (int?)run["victories"] ?? 0;
        Losses = (int?)run["losses"] ?? 0;
        EncounterId = Guid.TryParse((string?)state["encounter_id"], out var e) ? e : null;
        RerollCost = (int?)state["reroll_cost"];
        RerollsRemaining = (int?)state["rerolls_remaining"];
        Hero = (string?)raw.SelectToken("player.hero") ?? "";
        foreach (var p in (raw.SelectToken("player.attributes") as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
            if (p.Value.Type == JTokenType.Integer) Player[p.Name] = (int)p.Value;
        Cards = ((raw["cards"] as JArray) ?? new JArray()).OfType<JObject>().Select(LiveCard.Parse).ToList();
        var byId = Cards.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var selected = ((state["selection"] as JArray) ?? new JArray()).Select(t => (string?)t ?? "").ToList();
        Selection = selected.Where(byId.ContainsKey).Select(i => byId[i]).ToList();
        var offered = selected.ToHashSet();
        var mine = Cards.Where(c => c.Owner == "player" && !offered.Contains(c.Id)).ToList();
        Board = mine.Where(c => c.Type == "Item" && c.Section == "Hand").OrderBy(c => c.Socket ?? 99).ToList();
        Stash = mine.Where(c => c.Type == "Item" && c.Section == "Stash").OrderBy(c => c.Socket ?? 99).ToList();
        Skills = mine.Where(c => c.Type == "Skill").ToList();
        SocketEffects = mine.Where(c => c.Type == "SocketEffect" && c.Socket is not null).ToList();
    }

    public int Attr(string name, int fallback = 0) => Player.TryGetValue(name, out var v) ? v : fallback;
}

/// <summary>
/// What one snapshot does not show and the run's decisions depend on, carried from decision to decision by the
/// driver (JSON, returned updated with every answer): the bridge's seed, the target board the rule steers by
/// (RunSimulator.Retarget, redrawn each day), the last PvP's Phi, whether Fates is used, the order the skills
/// came in, and the encounter being played (what was chosen in it, which decides whether its cards are free).
/// </summary>
public sealed class LiveMemory
{
    public int Seed = 1;
    /// <summary>The day the target was last drawn for (0: never).</summary>
    public int Day;
    public List<Guid>? Target, TargetOrder;
    public double Potential;
    public int PotentialWon, PotentialFights;
    /// <summary>Whether Potential is a PvP's (or the start of a taken-over run's); a run on day 1 starts at 0.</summary>
    public bool PotentialKnown;
    public bool FatesUsed;
    public List<string> Skills = new();
    /// <summary>Held-list order, distinct from sockets: duplicate card ids tie in Arrange.</summary>
    public List<string> BoardOrder = new(), StashOrder = new();
    /// <summary>Layout set by PlacementProvider/PolicyPlacement (_placed); reused by Arrange while the board is unchanged.</summary>
    public List<(string Id, int Socket)>? Placed;
    /// <summary>The encounter chosen this hour, the steps chosen in it since, and a level-up reward being played.</summary>
    public Guid? Encounter, LevelUp, Monster;
    public List<Guid> Steps = new();
    /// <summary>Offers that Acquire refused in this visit (a skill held at another tier): never offered again.</summary>
    public List<string> Refused = new();
    public List<string> BoughtThisVisit = new();
    /// <summary>Fidelity check only: the sparring boards (indices into the sparring pool) Phi must use.</summary>
    public List<int>? Sparring;

    public static LiveMemory Parse(JToken? token)
    {
        var m = new LiveMemory();
        if (token is not JObject o) return m;
        List<Guid>? Ids(string key) => (o[key] as JArray)?.Select(t => Guid.Parse((string)t!)).ToList();
        m.Seed = (int?)o["seed"] ?? 1;
        m.Day = (int?)o["day"] ?? 0;
        m.Target = Ids("target");
        m.TargetOrder = Ids("target_order");
        m.Potential = (double?)o["potential"] ?? 0;
        m.PotentialKnown = (bool?)o["potential_known"] ?? o["potential"] is JValue { Type: not JTokenType.Null };
        m.PotentialWon = (int?)o["potential_won"] ?? 0;
        m.PotentialFights = (int?)o["potential_fights"] ?? 0;
        m.FatesUsed = (bool?)o["fates_used"] ?? false;
        m.BoardOrder = (o["board_order"] as JArray)?.Select(t => (string)t!).ToList() ?? new();
        m.StashOrder = (o["stash_order"] as JArray)?.Select(t => (string)t!).ToList() ?? new();
        m.Placed = (o["placed"] as JArray)?.OfType<JArray>().Where(a => a.Count >= 2)
            .Select(a => ((string)a[0]!, (int)a[1]!)).ToList();
        m.Skills = (o["skills"] as JArray)?.Select(t => (string)t!).ToList() ?? new();
        m.Encounter = Guid.TryParse((string?)o["encounter"], out var e) ? e : null;
        m.LevelUp = Guid.TryParse((string?)o["levelup"], out var l) ? l : null;
        m.Monster = Guid.TryParse((string?)o["monster"], out var mo) ? mo : null;
        m.Steps = Ids("steps") ?? new();
        m.Refused = (o["refused"] as JArray)?.Select(t => (string)t!).ToList() ?? new();
        m.BoughtThisVisit = (o["bought_this_visit"] as JArray)?.Select(t => (string)t!).ToList() ?? new();
        m.Sparring = (o["sparring"] as JArray)?.Select(t => (int)t).ToList();
        return m;
    }

    public JObject ToJson() => new()
    {
        ["seed"] = Seed, ["day"] = Day,
        ["target"] = Target is null ? null : new JArray(Target.Select(g => g.ToString())),
        ["target_order"] = TargetOrder is null ? null : new JArray(TargetOrder.Select(g => g.ToString())),
        ["potential"] = Potential, ["potential_known"] = PotentialKnown, ["potential_won"] = PotentialWon, ["potential_fights"] = PotentialFights,
        ["fates_used"] = FatesUsed, ["skills"] = new JArray(Skills),
        ["board_order"] = new JArray(BoardOrder), ["stash_order"] = new JArray(StashOrder),
        ["placed"] = Placed is null ? null : new JArray(Placed.Select(p => new JArray(p.Id, p.Socket))),
        ["encounter"] = Encounter?.ToString(), ["levelup"] = LevelUp?.ToString(), ["monster"] = Monster?.ToString(),
        ["steps"] = new JArray(Steps.Select(g => g.ToString())), ["refused"] = new JArray(Refused),
        ["bought_this_visit"] = new JArray(BoughtThisVisit),
        ["sparring"] = Sparring is null ? null : new JArray(Sparring),
    };

    public LiveMemory Clone() => Parse(ToJson());

    /// <summary>A new encounter, monster or level-up reward starts: what was chosen inside the last one is over.</summary>
    public void StartEncounter(Guid? encounter, Guid? levelup = null, Guid? monster = null)
    {
        (Encounter, LevelUp, Monster) = (encounter, levelup, monster);
        Steps.Clear();
        Refused.Clear();
        if (encounter is not null || monster is not null) BoughtThisVisit.Clear();
    }
}
