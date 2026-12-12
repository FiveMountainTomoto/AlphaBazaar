using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// s20-check: what Season 20 added, each on the shipped data: the partner system, the exclusion set, Tiny
/// cards, the Tiny World expedition, the Thieves Guild, Tune-Up, the new combat triggers, and the event
/// rules taken from the audit of the old simulator (event fights, day-scoped repeats, transforms, Core
/// Initialization, Inspired by Karnok).
/// </summary>
public sealed partial class RunSimulator
{
    private sealed class Scripted(Func<RunSimulator, Decision, int> choose) : IRunPolicy
    {
        public readonly List<Decision> Asked = new();
        public int Choose(RunSimulator run, Decision decision)
        {
            Asked.Add(decision);
            return choose(run, decision);
        }
    }

    internal static int Season20SelfTest(CardRepository repo, string dbPath)
    {
        var data = RunData.Load(dbPath);
        var pool = Path.Combine(Path.GetTempPath(), $"s20check_{Environment.ProcessId}.jsonl");
        File.WriteAllText(pool, "{\"hero\":\"Vanessa\",\"day\":1,\"side\":\"player\",\"attrs\":{\"HealthMax\":300},\"cards\":[],\"key\":\"t\"}\n");
        var ghosts = GhostPool.Load(pool);
        File.Delete(pool);
        var failures = 0;
        void Check(string what, bool ok, string detail = "")
        {
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}{(detail.Length > 0 ? $" ({detail})" : "")}");
        }
        RunData.CardMeta Card(string name, string? type = null)
            => data.Cards.Values.First(c => c.Name == name && (type is null || c.Type == type));
        JObject Row(string name) => data.EncounterRows.Values.First(r => (string?)r["InternalName"] == name);
        Guid Id(JObject row) => Guid.Parse((string)row["Id"]!);
        Guid NamedId(string name) => Id(Row(name));
        (RunSimulator Sim, Scripted Policy) New(string hero = "Vanessa", int day = 5, int level = 6, int gold = 200, int seed = 11,
                                                Func<RunSimulator, Decision, int>? choose = null)
        {
            var policy = new Scripted(choose ?? ((_, _) => 0));
            var sim = new RunSimulator(data, repo, ghosts, new Prior(ghosts, hero), new RunConfig { Hero = hero }, seed) { Policy = policy };
            (sim._day, sim._hour, sim._level, sim._gold, sim._healthMax, sim._prestige) = (day, 1, level, gold, 3000, 20);
            sim._today = new JObject { ["day"] = day, ["bought"] = new JArray(), ["gained"] = new JArray(), ["choices"] = new JArray(), ["offersSeen"] = 0,
                ["rerolls"] = 0, ["levelUps"] = 0, ["sold"] = new JArray(), ["lost"] = new JArray(), ["eventFights"] = new JArray() };
            sim._excluded.UnionWith(data.ExclusionSet);
            return (sim, policy);
        }
        Held Hold(RunSimulator sim, string name, string tier, bool stash = false, bool tiny = false, string? type = null)
        {
            var held = new Held { Card = Card(name, type), Tier = tier };
            if (tiny) held.Add(ECardAttributeType.Tiny, 1);
            (held.Card.Type == "Skill" ? sim._skills : stash ? sim._stash : sim._board).Add(held);
            return held;
        }

        // ---- partner system ----
        {
            var offered = new HashSet<string>();
            for (var seed = 0; seed < 40; seed++)
            {
                var (s, p) = New(seed: seed);
                var portal = Row("Partner Portal");
                s.OnPage(Id(portal), EncounterOf(Id(portal), portal, false, "Event", "Diamond"), () => s.SelectEvent(portal, 0));
                offered.UnionWith(p.Asked.First().Options.Where(o => o.Card is not null).Select(o => data.Cards[o.Card!.Value].Name));
                if (seed > 0) continue;
                Check("Partner Portal offers 3 skills", p.Asked.First().Options.Count(o => o.Card is not null) == 3);
                Check("a partner skill taken is kept", s._skills.Count == 1 && s._skills[0].Tier == "Legendary");
                Check("the Portal marks Custom_13", s._counters[13] == 1);
                Check("the Portal cannot come again", s._excluded.Contains(Id(portal)));
                Check("the partner's Forja is out of the exclusion set", data.ExclusionSet.Except(s._excluded).Count() == 1
                    && ((string?)data.EncounterRows[data.ExclusionSet.Except(s._excluded).First()]["InternalName"] ?? "").StartsWith("Partner Portal - Forja"));
            }
            Check("every partner but the own hero's is offered", offered.Count == 7 && !offered.Contains("Vanessa's Fence"), string.Join(", ", offered));

            var jay = data.MerchantsById[NamedId("Jay Jay")];
            double Share(bool skill, int visits)
            {
                var (s, _) = New();
                if (skill) Hold(s, "Dooley's Pal", "Legendary");
                var (dooley, all) = (0, 0);
                for (var k = 0; k < visits; k++)
                    foreach (var offer in s.Stock(jay.SpawnContext, new HashSet<Guid>(), merchant: true))
                    {
                        all++;
                        if (offer.Card.Heroes.Contains("Dooley") && !offer.Card.Heroes.Contains("Vanessa")) dooley++;
                    }
                return dooley / (double)all;
            }
            var (without, with) = (Share(false, 400), Share(true, 400));
            Check("without a partner no partner item", without == 0);
            Check("with Dooley's Pal a third of Jay Jay's items are Dooley's (weights 2 to 1)", Math.Abs(with - 1 / 3.0) < 0.05, with.ToString("F3"));
            var (d, _) = New();
            Hold(d, "Dooley's Pal", "Legendary");
            var own = new Offer(Card("Cutlass"), "Gold", 16);
            var theirs = new Offer(data.Cards.Values.First(c => c.Type == "Item" && c.Heroes.SequenceEqual(new[] { "Dooley" }) && c.HasTier("Gold")), "Gold", 16);
            var priced = d.Priced(new List<Offer> { own, theirs });
            Check("only the partner's items are 25% off", priced[0].Price == 16 && priced[1].Price == 12);
            var forja = Row("Partner Portal - Forja (Dooley)");
            Hold(d, "Cutlass", "Bronze");
            var dooleyItem = new Held { Card = theirs.Card, Tier = theirs.Card.StartingTier };
            d._board.Add(dooleyItem);
            Check("Forja (Dooley) takes only Dooley's items", d.PedestalEligible(forja).SequenceEqual(new[] { dooleyItem }));
            var (b, bp) = New(gold: 100);
            Hold(b, "Dooley's Pal", "Legendary");
            b.Begin(new GhostPool.Board("Vanessa", 6, "own", new Dictionary<string, int> { ["HealthMax"] = 900, ["Level"] = 5 },
                new List<GhostPool.Card> { new(Card("Dooley's Pal").Id, "Legendary", "", 100, 1, "Skill") }, ""));
            Check("a run taken over mid-way knows its partner's exclusions", b._excluded.Contains(NamedId("Partner Portal")) && !b._excluded.Contains(NamedId("Partner Portal - Forja (Dooley)")));
            var pools = new EncounterPools(data, "Vanessa", (_, _) => new float[16]);
            var top = pools.Top(NamedId("Jay Jay"), New().Sim.Observe(), 500);
            Check("a merchant's pool shows no partner items without the skill", top.All(t => t.Card.Heroes.Contains("Vanessa")));
            Check("and shows them with it", pools.Top(NamedId("Jay Jay"), d.Observe(), 500).Any(t => t.Card.Heroes.SequenceEqual(new[] { "Dooley" })));
        }

        // ---- exclusion set at the hour ----
        {
            var (s, _) = New(day: 3);
            Check("the Portal is a candidate on days 1-5 only", s._config.OnEventList("Partner Portal", 3) && !s._config.OnEventList("Partner Portal", 6));
            Check("excluded encounters are not eligible", !s.Eligible(NamedId("Thieves Guild"), new[] { "Common" }) && !s.Eligible(NamedId("Partner Portal - Forja (Mak)"), new[] { "Common" })
                                                         && s.Eligible(NamedId("Partner Portal"), new[] { "Common" }));
            var (l, _) = New();
            var burners = data.Cards.Values.Where(c => c.Type == "Item" && c.HiddenTags.Contains("Burn") && c.Heroes.Contains("Vanessa") && c.HasTier("Silver")).Take(3).ToList();
            l.RunAbilities(Row("Burn it Down"));
            Check("Burn it Down without Burn items burns nothing", !l._excluded.Contains(NamedId("Library")) && l._xp == 0 && l._skills.All(h => h.Card.Name != "Library Arsonist"));
            foreach (var c in burners) l._board.Add(new Held { Card = c, Tier = c.StartingTier });
            l.RunAbilities(Row("Burn it Down"));
            Check("Burn it Down swaps Library for Burning Library", l._excluded.Contains(data.EncounterRows.Values.Where(r => (string?)r["InternalName"] == "Library").Select(Id).First())
                                                                    && !l._excluded.Contains(NamedId("Burning Library")), $"skills {string.Join(",", l._skills.Select(h => h.Card.Name))}");
            Check("and gives its Legendary skill whatever the day rolled", l._skills.Any(h => h.Card.Name == "Library Arsonist" && h.Tier == "Legendary"));
        }

        // ---- Tiny ----
        {
            var (s, _) = New(level: 4);
            var cutlass = Hold(s, "Cutlass", "Gold");
            var device = Hold(s, "Sizeinator", "Legendary", stash: true);
            var value = s.SellValue(cutlass);
            var free = s.BoardFree;
            s.Sell(device);
            Check("a Sizeinator sold makes the leftmost Medium item Tiny", cutlass.IsTiny && cutlass.Cells == 1 && s.BoardFree == free + 1);
            Check("a Tiny item keeps its value", s.SellValue(cutlass) == value, $"{value}");
            var side = s.PlayerCombatant();
            Check("and takes one socket in a fight", (int)side.HandInventory.Cards[0].Size == 1);
            Check("a Tiny Medium counts as Small in size conditions", cutlass.Size == "Small");
            var (p, pp) = New(choose: (_, d) => d.Options.Count - 1);
            var package = data.Cards.Values.First(c => c.Name == "Pinfeather's Package");
            var held = new Held { Card = package, Tier = "Gold" };
            held.Add(ECardAttributeType.Tiny, 1);
            p._board.Add(held);
            var xp = p._xp;
            p.OnPage(NamedId("Pinfeather"), EncounterOf(NamedId("Pinfeather"), null, true, null, "Silver"), () => p.Sell(held));
            var got = p._board.Concat(p._stash).FirstOrDefault();
            Check("a package sold at its merchant gives its item and 2 experience", got is not null && p._xp == xp + 2 - 0, $"{got?.Card.Name}@{got?.Tier}, xp {p._xp}");
            Check("a Tiny package gives a Tiny item at its own tier", got is { IsTiny: true, Tier: "Gold" });
        }

        // ---- Tiny World ----
        {
            var (s, p) = New(day: 10, level: 10, gold: 50, choose: (_, d) => d.Kind == "encounter" ? d.Options.FindIndex(o => o.Encounter == Guid.Parse("42db3205-58d5-4cfe-b537-14091b518ff6")) : 0);
            var ticket = Hold(s, "[Tiny World Expedition] Tiny World Ticket", "Legendary", stash: true);
            s.Encounter();
            Check("the ticket opens the Tiny World on day 10", p.Asked.First().Options.Any(o => o.Encounter == Guid.Parse("42db3205-58d5-4cfe-b537-14091b518ff6")));
            Check("the ticket is used up", !s._stash.Contains(ticket));
            Check("being shrunk gives the Depleted Device", s._board.Concat(s._stash).Any(h => h.Card.Name == "Depleted Device" && h.Tier == "Legendary"), $"custom13 {s._counters[13]}");
            s._hour = 2;
            s.Replaced(s.ReplacedHour()!);
            Check("hour 2 is Where am I?, its monster fought", p.Asked.Any(d => d.Kind == "monster"));
            var lost = s._replacementSet is null;
            Check("losing there ends it and takes the device", lost && s._board.Concat(s._stash).All(h => h.Card.Name != "Depleted Device"), $"lost {lost}");
            var (t, _) = New(day: 10);
            Hold(t, "Depleted Device", "Legendary", stash: true);
            t.RunAbilities(Row("[Tiny World Expedition] Charge the Depleted Device"));
            Check("charging turns the device into the Sizeinator", t._stash.Count == 1 && t._stash[0].Card.Name == "Sizeinator" && t._stash[0].Tier == "Legendary");
            var (a, ap) = New(day: 4, gold: 50);
            a.SelectEvent(Row("The Travel Agent"), 0);
            Check("the Travel Agent's Surprise Me gives a ticket for 6", a._board.Concat(a._stash).Count(h => h.Card.Name.Contains("Ticket")) == 1 && a._gold == 44);
        }

        // ---- Tune-Up, Coolers ----
        {
            var (s, _) = New("Hero8", level: 4);
            s._sockets.Sockets[4] = new SocketBoard.Effect(data.SocketEffects[data.MusicNotes.First(n => n.Value == 0).Key], "Gold", 0);
            Hold(s, "C Minor", "Silver");
            s.RunAbilities(Row("Get a Tune-Up (Level Up)"));
            Check("Tune-Up adds the Note whose skill is known", s._sockets.All.Count() == 2 && s._sockets.All.Any(e => e.Effect.Note == 2), string.Join(",", s._sockets.Describe()));
            var (j, _) = New("Jules", level: 8);
            j.RunAbilities(Row("[EncounterStep] Add 2 Coolers"));
            Check("Add 2 Coolers adds two", j._sockets.All.Count(e => e.Effect.Card.Name.Contains("Cooler")) == 2);
            Check("level 7 offers Jules Chef Brolin (Level Up 2)", j.LevelUpOffers(7).Any(r => (string?)r["InternalName"] == "Chef Brolin (Level Up 2)"));
        }

        // ---- Thieves Guild ----
        {
            var (s, p) = New(day: 6, gold: 100);
            var medallion = Hold(s, "Thieves Guild Medallion", "Legendary", stash: true);
            s.Sell(medallion);
            Check("a Medallion sold opens the Thieves Guild", s._counters[12] == 1 && !s._excluded.Contains(ThievesGuildId));
            s._day = 7;
            var options = s.OfferEncounters();
            Check("the Guild is offered at the day's first hour", options.Any(o => o.Id == ThievesGuildId));
            s.OnPage(ThievesGuildId, EncounterOf(ThievesGuildId, Row("Thieves Guild"), false, "Event", "Legendary"), () => s.SelectEvent(Row("Thieves Guild"), 0));
            Check("visiting it closes it", s._excluded.Contains(ThievesGuildId) && s._counters[12] == 0);
            var (t, tp) = New(day: 6, gold: 100, choose: (_, d) => d.Kind == "encounter" ? Math.Max(0, d.Options.FindIndex(o => o.Encounter == ThievesGuildId)) : d.Options.Count - 1);
            t.Sell(Hold(t, "Thieves Guild Medallion", "Legendary", stash: true));
            t._day = 7;
            t.Encounter();
            var hours = tp.Asked.Where(d => d.Kind == "encounter").Select(d => d.Options.Where(o => o.Kind != "sell").Select(o => o.Encounter).ToList()).ToList();
            Check("after the Guild the hour's other choices stay", hours.Count == 2 && hours[0].Contains(ThievesGuildId)
                  && hours[1].SequenceEqual(hours[0].Where(e => e != ThievesGuildId)), $"{hours[0].Count} then {hours[^1].Count}");
            var (g, gp) = New(gold: 100, choose: (_, d) => d.Kind == "shop" && d.Options[0].Kind == "buy" ? 0 : d.Options.Count - 1);
            Hold(g, "Thieves Guild Discount", "Diamond");
            g.VisitMerchant(data.MerchantsById[NamedId("Jay Jay")]);
            var shops = gp.Asked.Where(a => a.Kind == "shop").ToList();
            Check("Thieves Guild Discount: the first item is free, the rest are not", shops[0].Options.Where(o => o.Kind == "buy").All(o => o.Price == 0)
                  && shops[1].Options.Where(o => o.Kind == "buy").All(o => o.Price > 0), $"{shops[0].Options[0].Price} then {shops[1].Options[0].Price}");
            var (r, _) = New(day: 8, choose: (_, d) => 0);
            r.RunAbilities(Row("Raid the Vault"));
            var vault = r._board.Concat(r._stash).ToList();
            Check("Raid the Vault's loot is enchanted", vault.Count > 0 && vault.All(h => h.Enchantment is not null), $"{vault.Count} cards");
        }

        // ---- combat triggers ----
        {
            CombatResult Fight(string[] mine, string[] skills, string[]? theirs = null, Action<Combatant>? set = null, int enemyHealth = 100_000)
            {
                Combatant Side(string[] items, string[] withSkills, ECombatantId id, string label, int health)
                {
                    var side = new Combatant { CombatantId = id, Label = label, Hero = EHero.Vanessa, HealthMax = health, Health = health };
                    var at = 0;
                    foreach (var name in items)
                    {
                        var template = repo.Items.Values.First(c => c.InternalName == name);
                        var tier = template.Tiers.Keys.Max();
                        var card = new CardInstance(template, tier, null, (EContainerSocketId)at) { Owner = side };
                        side.HandInventory.AddItem(card, (EContainerSocketId)at, true);
                        at += (int)card.Size;
                    }
                    foreach (var name in withSkills)
                    {
                        var template = repo.Skills.Values.First(c => c.InternalName == name);
                        side.Skills.Add(new CardInstance(template, template.Tiers.Keys.Max(), null, (EContainerSocketId)side.Skills.Count) { Owner = side });
                    }
                    return side;
                }
                var player = Side(mine, skills, ECombatantId.Player, "player", 3000);
                set?.Invoke(player);
                var opponent = Side(theirs ?? Array.Empty<string>(), Array.Empty<string>(), ECombatantId.Opponent, "enemy", enemyHealth);
                return new CombatEngine(new RunContext { Day = 10, Player = player, Opponent = opponent },
                    new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MaxCombatMs = 25_000 }, 7).Run();
            }
            Transforms.Install(repo, data, () => "Vanessa", () => 10);
            Check("Flamberge gains Crit Chance as damage is taken", Fight(new[] { "Flamberge" }, Array.Empty<string>(), new[] { "Cutlass" }).Interactions
                .Any(i => i.Kind == "card-attribute" && i.Source.Name == "Flamberge" && i.Detail == "CritChance"));
            var bitey = repo.Items.Values.Where(c => c.Tags.Contains(ECardTag.Friend) && c.Abilities.Values.Any(a => a.Action is BazaarGameShared.Domain.Effect.Actions.TActionCardCharge
                { Target: BazaarGameShared.Domain.Targeting.TTargetCardSelf }) && c.InternalName != "King Bitey").Select(c => c.InternalName).ToList();
            Check("King Bitey charges when another Friend is charged", bitey.Any(f => Fight(new[] { "King Bitey", f, f }, Array.Empty<string>()).Interactions
                .Any(i => i.Kind == "trigger" && i.Target.Name == "King Bitey" && i.Detail == "TTriggerOnCardCharged")), $"{bitey.Count} Friends tried");
            var enchanters = repo.Items.Values.Where(c => c.Abilities.Values.Any(a => a.Action is BazaarGameShared.Domain.Effect.Actions.TActionCardEnchantRandom or BazaarGameShared.Domain.Effect.Actions.TActionCardEnchant)
                && c.Abilities.Values.Any(a => a.Trigger is BazaarGameShared.Domain.Effect.Trigger.TTriggerOnCardFired)).Select(c => c.InternalName).ToList();
            Check("Disco gains Tempo when an item is enchanted in combat", enchanters.Any(e => Fight(new[] { e, "Cutlass", "Cutlass" }, new[] { "Disco" }).Interactions
                .Any(i => i.Kind == "trigger" && i.Target.Name == "Disco")), $"{enchanters.Count} enchanters tried");
            var repairers = repo.Items.Values.Where(c => c.Abilities.Values.Any(a => a.Action is BazaarGameShared.Domain.Effect.Actions.TActionCardTransform { Target: not BazaarGameShared.Domain.Targeting.TTargetCardSelf })
                && c.Abilities.Values.Any(a => a.Trigger is BazaarGameShared.Domain.Effect.Trigger.TTriggerOnCardFired)).Select(c => c.InternalName).ToList();
            Check("Get Back In There! Hastes a transformed item", repairers.Any(x => Fight(new[] { x, "Grenade", "Grenade", "Grenade" }, new[] { "Get Back In There!" }).Interactions
                .Any(i => i.Kind == "trigger" && i.Target.Name == "Get Back In There!" && i.Detail == "TTriggerOnCardAfterTransform")), string.Join(",", repairers));
            var mirror = Fight(new[] { "Cutlass", "Grenade", "Katana", "Mirror" }, Array.Empty<string>());
            Check("Mirror becomes the item to its left", mirror.Spawns.Any(s => s.Name == "Katana") && mirror.Spawns.All(s => s.Name == "Katana"), string.Join(",", mirror.Spawns.Select(s => s.Name)));
            var box = Fight(new[] { "Box of Fireworks" }, Array.Empty<string>());
            Check("Box of Fireworks burns and becomes Firecrackers when destroyed", box.Spawns.Count(s => s.Name == "Firecrackers") == 2
                && box.Interactions.Any(i => i.Source.Name == "Box of Fireworks" && i.Detail.Contains("Burn", StringComparison.OrdinalIgnoreCase)), $"{box.Spawns.Count} spawned");
        }

        // ---- event audit ----
        {
            var (s, p) = New(day: 5);
            for (var n = 0; n < 4; n++) Hold(s, "Katana", "Diamond");
            s.SelectEvent(Row("Deadly Duel (Day 5)"), 0);
            Check("Deadly Duel is a fight with its experience", p.Asked.Any(d => d.Kind == "monster") && ((JArray)s._today["eventFights"]!).Count == 1 && s._xp > 0, $"xp {s._xp}");
            var fights = 0;
            for (var seed = 0; seed < 300; seed++)
            {
                var (m, _) = New(day: 5, seed: seed);
                m.SelectEvent(Row("Mountain Pass"), 0);
                fights += ((JArray)m._today["eventFights"]!).Count;
            }
            Check("Mountain Pass is a fight half the time on day 5 (weights 25 + 25 of 100)", Math.Abs(fights / 300.0 - 0.5) < 0.09, (fights / 300.0).ToString("F3"));
            var (r, _) = New(day: 5, choose: (_, d) => 0);
            var first = r.OfferEncounters().Select(o => o.Id).ToList();
            r._offeredToday.UnionWith(first);
            Check("nothing offered today is offered again", Enumerable.Range(0, 200).All(_ => r.OfferEncounters().All(o => !first.Contains(o.Id))));
            var (w, _) = New(day: 8);
            foreach (var name in new[] { "Cutlass", "Grenade", "Cutlass", "Grenade" }) Hold(w, name, "Silver");
            Hold(w, "Cutlass", "Silver", stash: true);
            var before = w._board.Concat(w._stash).Select(h => (h, h.Card.Id, h.Card.Size)).ToList();
            w._prestige = 5;
            w.RunAbilities(Row("Pay Wink's Toll"));
            Check("Wink turns every item into another hero item of its size, upgrades it, +10 Prestige", before.All(b => b.h.Card.Id != b.Id && b.h.Card.Size == b.Size && !b.h.Card.Heroes.Contains("Common"))
                && w._board.Count + w._stash.Count == before.Count && w._prestige == 15, string.Join(", ", w._board.Select(h => $"{h.Card.Name}@{h.Tier}")));
            var (c, cp) = New("Dooley", day: 2);
            c.SelectEvent(Row("Core Initialization"), 0);
            var cores = cp.Asked.First().Options.Where(o => o.Card is not null).ToList();
            Check("Core Initialization offers five Silver cores on day 2", cores.Count == 5 && cores.All(o => o.Tier == "Silver"), string.Join(", ", cores.Select(o => data.Cards[o.Card!.Value].Name + "@" + o.Tier)));
            var (k, _) = New(level: 4);
            var rage = data.Cards.Values.First(x => x.Type == "Item" && x.HiddenTags.Contains("Rage"));
            bool Inspired(RunSimulator sim) => Enumerable.Range(0, 30).Any(_ => sim.LevelUpOffers(3).Any(x => (string?)x["InternalName"] == "[EncounterStep] Inspired by Karnok"));
            var none = Inspired(k);
            k._stash.Add(new Held { Card = rage, Tier = rage.StartingTier });
            Check("Inspired by Karnok counts a Rage card in the stash", !none && Inspired(k));
            var (y, yp) = New(day: 6, gold: 10, choose: (sim, d) => d.Options.FindIndex(o => o.Kind == "sell") is var at and >= 0 ? at : 0);
            Hold(y, "Cutlass", "Silver");
            var yard = Row("Salvage Yard (Encounter)");
            y.OnPage(Id(yard), EncounterOf(Id(yard), yard, false, "Event", "Diamond"), () => { y._gold = 10; y.SelectEvent(yard, 0); });
            Check("Salvage Yard buys a card for Loot", yp.Asked.Count > 1 && y._today["gained"]!.Any(), string.Join(", ", y._today["gained"]!));
        }
        FixChecks(repo, data, (what, ok, detail) => Check(what, ok, detail), (day, gold) => New(day: day, gold: gold), choose => New(choose: choose));
        Console.WriteLine($"s20-check: {(failures == 0 ? "all passed" : failures + " failed")}");
        return failures == 0 ? 0 : 1;
    }

    private static Guid ThievesGuildId => RunConfig.ThievesGuild;
}
