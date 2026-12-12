using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Out-of-combat triggers recorded live, re-run in the run simulator's run phase
/// (RunSimulator.Fire), the way real-fight re-runs fights.
///
///   run-trigger --cases cases.jsonl --out results.jsonl
///
/// Each case is one trigger (DayStarted, HourStarted, FightEnded, CardPurchased, CardSold,
/// EncounterSelected) on the player's side as the snapshot before it had it: board, stash,
/// skills and socket effects with their live attributes and tags, and the hero. The live values
/// are fitted as real-fight fits them (fold the auras, correct, repeat), the trigger fires, and
/// what it did comes back under the cards' live keys: the abilities that ran, the effects and
/// their targets, every attribute that moved (auras folded before and after), the hero's
/// changes, upgrades, spawns, and cards transformed or gone. tools/bazaar_plugin/trigger_check.py
/// builds the cases from recordings and sets this against the server's events.
/// </summary>
public static partial class RealFight
{
    public static int RunTrigger(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var hero = "Common";
        var day = 1;
        Transforms.Install(repo, RunData.Load(repo.SourcePath), () => hero, () => day);
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        using var output = new StreamWriter(Arg("--out") ?? "run_trigger_results.jsonl");
        var seed = 1;
        foreach (var line in File.ReadLines(Arg("--cases")!))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var c = JObject.Parse(line);
            var trigger = Enum.Parse<RunSimulator.RunTrigger>((string)c["trigger"]!);
            day = (int?)c["day"] ?? 1;
            var pve = (bool?)c["pve"] ?? false;
            var board = (JObject)c["player"]!;
            hero = (string?)board["hero"] ?? "Common";
            var built = BuildRun(repo, board);

            // Fit the live values with the run phase's own auras (stash cards included).
            var dummy = new Combatant
                { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = 1, Health = 1, IsMonsterBoard = pve };
            var inspection = new CombatEngine(new RunContext { Day = (uint)Math.Max(1, day), Player = built.Side, Opponent = dummy },
                                              rules with { RunPhase = true });
            for (var pass = 0; pass < 16; pass++)
            {
                inspection.FoldAurasForInspection();
                if (!(Compare(built) | CompareHero(built))) break;
            }
            Settle(built);

            var keyOf = built.ByKey.ToDictionary(kv => kv.Value, kv => kv.Key);
            Dictionary<string, Dictionary<string, int>> before = new();
            Dictionary<string, int> heroBefore = new();
            var subject = (string?)c["subject"] is { } s && built.ByKey.TryGetValue(s, out var found) ? found : null;
            var encounter = c["encounter_tags"] is JArray tags
                ? new CombatEngine.EncounterInfo(tags.Select(t => (string)t!).ToHashSet(),
                    Guid.TryParse((string?)c["encounter_id"], out var encounterId) ? encounterId : null,
                    (string?)c["encounter_type"], (string?)c["encounter_tier"])
                : null;
            // A merchant's shelf for EncounterCardsDealt: [{id, tier, price}].
            var shelf = (c["shelf"] as JArray)?.OfType<JObject>().Select((o, i) =>
            {
                var item = repo.Items[Guid.Parse((string)o["id"]!)];
                var card = new CardInstance(item, Enum.Parse<ETier>((string)o["tier"]!), null, (EContainerSocketId)Math.Min(i, 9));
                card.Override(ECardAttributeType.BuyPrice, (int?)o["price"] ?? 0);
                return card;
            }).ToList();
            var e = new RunSimulator.RunMoment(trigger)
            {
                Shelf = shelf, Hour = (int?)c["hour"] ?? 1,
                Subject = subject, Encounter = encounter, Pve = pve, Won = (bool?)c["won"] ?? false,
                Fusion = (bool?)c["fusion"] ?? false,
                Attribute = Enum.TryParse<EPlayerAttributeType>((string?)c["attribute"], out var attribute) ? attribute : default,
                Before = (int?)c["before"] ?? 0, After = (int?)c["after"] ?? 0,
            };
            var engine = RunSimulator.Fire(rules, seed++, day, built.Side, e, folded: _ =>
                {
                    before = Values(built.Side, keyOf);
                    heroBefore = HeroValues(built.Side);
                });
            engine.FoldAurasForInspection();
            var present = AllRunCards(built.Side).ToHashSet();
            var after = Values(built.Side, keyOf);
            var heroAfter = HeroValues(built.Side);

            string Key(string endpoint)
            {
                var parts = endpoint.Split('/');
                if (parts.Length != 3 || !int.TryParse(parts[2], out var slot)) return endpoint;
                if (parts[0] != "0") return "opponent:" + endpoint;
                return built.KeyBySocket.TryGetValue(slot, out var key) ? key : endpoint;
            }

            output.WriteLine(JsonConvert.SerializeObject(new
            {
                case_id = (string?)c["case_id"],
                abilities = engine.AbilitiesRun.Select(a => new[] { Key(a.SourceKey), a.Ability }),
                effects = engine.EffectsRun.Select(e => new[] { Key(e.SourceKey), e.Action, Key(e.TargetKey) }),
                // Every card attribute that moved: [before, after], auras folded on both sides.
                changed = before.Keys.Union(after.Keys).ToDictionary(k => k, k =>
                {
                    var b = before.GetValueOrDefault(k) ?? new();
                    var a = after.GetValueOrDefault(k) ?? new();
                    return b.Keys.Union(a.Keys).Where(t => b.GetValueOrDefault(t) != a.GetValueOrDefault(t))
                        .ToDictionary(t => t, t => new[] { b.GetValueOrDefault(t), a.GetValueOrDefault(t) });
                }).Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value),
                hero = heroBefore.Keys.Union(heroAfter.Keys)
                    .Where(t => heroBefore.GetValueOrDefault(t) != heroAfter.GetValueOrDefault(t))
                    .ToDictionary(t => t, t => new[] { heroBefore.GetValueOrDefault(t), heroAfter.GetValueOrDefault(t) }),
                // [host, target, tier, takes]: a card already at its top tier is picked and stays as it is.
                upgrades = engine.RunRequests.Where(r => r.Action is TActionCardUpgrade)
                    .SelectMany(r => r.Targets.Select(t => new object[]
                    {
                        keyOf.GetValueOrDefault(r.Host, "?"), keyOf.GetValueOrDefault(t, "?"),
                        ((TActionCardUpgrade)r.Action).UpgradeToTier?.ToString() ?? "next", t.CanUpgrade,
                    })),
                // [host, ability, cards asked for]
                spawns = engine.RunRequests.Where(r => r.Action is TActionGameSpawnCards)
                    .Select(r => new object[]
                    {
                        keyOf.GetValueOrDefault(r.Host, "?"), AbilityOf(r.Host, r.Action) ?? "?",
                        AbilityOf(r.Host, r.Action) is { } id && repo.SpawnContexts.TryGetValue((r.Host.TemplateId, id), out var spawn)
                            ? RunSimulator.SpawnCount(RunSimulator.Resolved(spawn, r.Host, r.Limit)) : 1,
                    }),
                // Cards gone from where they were; a transform leaves its replacement's name.
                gone = built.ByKey.Where(kv => !present.Contains(kv.Value) || kv.Value.State != ECardState.Alive)
                    .ToDictionary(kv => kv.Key, kv => present.FirstOrDefault(p => !keyOf.ContainsKey(p)
                        && p.LeftSocketId == kv.Value.LeftSocketId && p.Section == kv.Value.Section)?.Name),
                // [upgraded, price change] per shelf card
                shelf = shelf?.Select(card => new object[]
                {
                    engine.RunRequests.Any(r => r.Action is TActionCardUpgrade && r.Targets.Contains(card)),
                    card.CombatGains.GetValueOrDefault(ECardAttributeType.BuyPrice),
                }),
                rerolled = engine.RunRequests.Any(r => r.Action is TActionGameReroll),
                unsupported = engine.RunCoverage.Unsupported_,
                differences = built.Differences,
            }));
        }
        return 0;
    }

    /// <summary>A recorded side between fights: board items by socket, stash by stash socket,
    /// skills, socket effects, with endpoint slots item 0-9, skill 100+, socket 300+, stash 400+.</summary>
    private static Built BuildRun(CardRepository repo, JObject board)
    {
        var attrs = ((JObject?)board["attrs"])?.Properties().ToDictionary(p => p.Name, p => (int)p.Value) ?? new();
        var healthMax = attrs.GetValueOrDefault("HealthMax", 1000);
        var side = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "player",
            Hero = Enum.TryParse<EHero>((string?)board["hero"], out var hero) ? hero : EHero.Common,
            HealthMax = healthMax,
            Health = healthMax,
            Regen = attrs.GetValueOrDefault("HealthRegen"),
        };
        var heroLive = new Dictionary<EPlayerAttributeType, int>();
        foreach (var (name, value) in attrs)
            if (Enum.TryParse<EPlayerAttributeType>(name, out var type) && !CombatPools.Contains(type))
                side.Extra[type] = heroLive[type] = value;
        var keys = new Dictionary<int, string>();
        var pending = new List<(CardInstance, JObject, string?, string)>();
        var byKey = new Dictionary<string, CardInstance>();
        foreach (var card in (JArray)board["cards"]!)
        {
            var key = (string?)card["key"] ?? "";
            var template = Guid.Parse((string)card["id"]!);
            var tier = Enum.TryParse<ETier>((string?)card["tier"], out var t) ? t : ETier.Bronze;
            var enchant = Enum.TryParse<EEnchantmentType>((string?)card["ench"], out var e) ? (EEnchantmentType?)e : null;
            var socket = (EContainerSocketId)Math.Clamp((int?)card["pos"] ?? 0, 0, 9);
            CardInstance instance;
            switch ((string?)card["type"])
            {
                case "Skill":
                    if (!repo.Skills.TryGetValue(template, out var skill)) continue;
                    keys[100 + side.Skills.Count] = key;
                    instance = new CardInstance(skill, tier, null, (EContainerSocketId)Math.Min(side.Skills.Count, 9))
                        { Owner = side, Section = EInventorySection.Hand };
                    side.Skills.Add(instance);
                    break;
                case "SocketEffect":
                    if (!repo.SocketEffects.TryGetValue(template, out var effect)) continue;
                    instance = new CardInstance(effect, tier, null, socket);
                    side.AddSocketEffect(instance, socket);
                    keys[300 + (int)socket] = key;
                    break;
                default:
                    if (!repo.Items.TryGetValue(template, out var item)) continue;
                    var stash = (string?)card["section"] == "Stash";
                    instance = new CardInstance(item, tier, enchant, socket)
                        { Owner = side, Section = stash ? EInventorySection.Stash : EInventorySection.Hand };
                    (stash ? side.StashInventory : side.HandInventory).AddItem(instance, socket, true);
                    keys[(stash ? 400 : 0) + (int)socket] = key;
                    break;
            }
            // Tags the run gave the card (live tags include the template's; adding those is a no-op).
            foreach (var tag in (card["tags"] as JArray) ?? new JArray())
                if (Enum.TryParse<ECardTag>((string?)tag, out var parsed)) instance.BaseTags.Add(parsed);
            byKey[key] = instance;
            if (card["attributes"] is JObject live)
                pending.Add((instance, live, key, instance.Template.InternalName));
        }
        return new Built(side, keys, new List<object>()) { Pending = pending, ByKey = byKey, HeroLive = heroLive };
    }

    private static IEnumerable<CardInstance> AllRunCards(Combatant side)
        => side.HandInventory.Cards.Concat(side.StashInventory.Cards).Concat(side.Skills).Concat(side.SocketEffects);

    /// <summary>Each card's attributes as the live board would show them, fight state left out.</summary>
    private static Dictionary<string, Dictionary<string, int>> Values(Combatant side, Dictionary<CardInstance, string> keyOf)
        => AllRunCards(side).Where(keyOf.ContainsKey).ToDictionary(c => keyOf[c], c => c.KnownAttributes
            .Where(a => !Runtime.Contains(a.ToString()))
            .ToDictionary(a => a.ToString(), a => c.GetAttributeValue(a) ?? 0));

    private static Dictionary<string, int> HeroValues(Combatant side)
    {
        var values = side.Extra.Keys.Union(side.AuraExtra.Keys).ToDictionary(t => t.ToString(),
            t => side.Extra.GetValueOrDefault(t) + side.AuraExtra.GetValueOrDefault(t));
        values["HealthMax"] = side.HealthMax;
        return values;
    }

    private static string? AbilityOf(CardInstance host, ITAction action)
    {
        foreach (var (id, ability) in RunSimulator.AbilitiesOf(host))
            if (Contains(ability.Action, action)) return id;
        return null;

        static bool Contains(ITAction? outer, ITAction wanted)
            => ReferenceEquals(outer, wanted)
               || (outer is TActionAnd and && and.Actions.Any(inner => Contains(inner, wanted)));
    }
}
