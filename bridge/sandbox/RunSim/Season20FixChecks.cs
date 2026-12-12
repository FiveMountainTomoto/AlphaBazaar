using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// s20-check, the fixes of 2026-11-30 (docs/S20_PORT.md section 15): player auras on Max Health, regeneration and
/// Crit Chance in a fight and not twice on a ghost, "Tooltip Handling" player auras display-only, hero auras adds before
/// multipliers, inherited prices, Tempo cost reductions, CanCrit as shipped, run-phase gold counted, every non-PvP fight
/// of a day recorded, Begin's hero attributes, a shop listed again after the board is laid out anew.
/// </summary>
public sealed partial class RunSimulator
{
    private static void FixChecks(CardRepository repo, RunData data, Action<string, bool, string> check3,
                                  Func<int, int, (RunSimulator Sim, Scripted Policy)> make, Func<Func<RunSimulator, Decision, int>, (RunSimulator Sim, Scripted Policy)> scripted)
    {
        void check(string what, bool ok, string detail = "") => check3(what, ok, detail);
        var rules = new CombatRules { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        Combatant Hero(ECombatantId id, int max, EHero hero = EHero.Vanessa)
            => new() { CombatantId = id, Label = id == ECombatantId.Player ? "player" : "enemy", Hero = hero, HealthMax = max, Health = max };
        CardInstance Item(Combatant side, string name, ETier tier, int socket)
        {
            var card = new CardInstance(repo.Items.Values.First(c => c.InternalName == name), tier, null, (EContainerSocketId)socket) { Owner = side };
            side.HandInventory.AddItem(card, (EContainerSocketId)socket, true);
            return card;
        }
        CardInstance Skill(Combatant side, string name, ETier tier)
        {
            var card = new CardInstance(repo.Skills.Values.First(c => c.InternalName == name), tier, null, (EContainerSocketId)side.Skills.Count) { Owner = side };
            side.Skills.Add(card);
            return card;
        }
        CombatResult Quiet(Combatant player, Combatant? opponent = null, int ms = 2000)
            => new CombatEngine(new RunContext { Day = 10, Player = player, Opponent = opponent ?? Hero(ECombatantId.Opponent, 1000) },
                                rules with { MaxCombatMs = ms }, 7).Run();
        CombatEngine Folded(Combatant player)
        {
            var engine = new CombatEngine(new RunContext { Day = 10, Player = player, Opponent = Hero(ECombatantId.Opponent, 1000) }, rules, 7);
            engine.FoldAurasForInspection();
            return engine;
        }
        Guid ItemId(string name) => repo.Items.Values.First(c => c.InternalName == name).Id;
        Guid SkillId(string name) => repo.Skills.Values.First(c => c.InternalName == name).Id;
        GhostPool.Board Ghost(int max, IReadOnlyDictionary<string, int>? own, params GhostPool.Card[] cards)
            => new("Vanessa", 10, "opponent", new Dictionary<string, int> { ["HealthMax"] = max, ["Level"] = 11 }, cards.ToList(), "fix") { HeroAttributes = own };

        // ---- S1: Max Health auras, the player's own ----
        {
            var p = Hero(ECombatantId.Player, 1000);
            Item(p, "Belt", ETier.Gold, 0);  // +40% Max Health (AdditiveMultiply Custom_0 40)
            Quiet(p);
            check("Belt (Gold, +40%): the player fights at 1400 Max Health, from full", p.EffectiveHealthMax == 1400 && p.Health == 1400
                  && p.GetAttributeValue(EPlayerAttributeType.HealthMax) == 1400 && p.HealthMax == 1000, $"max {p.EffectiveHealthMax}, health {p.Health}, own {p.HealthMax}");
            var la = Hero(ECombatantId.Player, 1000);
            Skill(la, "Large Appetites", ETier.Silver);  // +500 with at most 5 items in hand
            Quiet(la);
            check("Large Appetites (Silver): +500 Max Health and Health", la.EffectiveHealthMax == 1500 && la.Health == 1500, $"{la.EffectiveHealthMax}, {la.Health}");
            var crowded = Hero(ECombatantId.Player, 1000);
            Skill(crowded, "Large Appetites", ETier.Silver);
            for (var n = 0; n < 6; n++) Item(crowded, SmallName, SmallTier, n);
            Quiet(crowded);
            check("Large Appetites: nothing with six items in hand (its condition; live the bare base where it fails)",
                  crowded.EffectiveHealthMax == 1000 && crowded.Health == 1000, $"{crowded.EffectiveHealthMax}");
        }

        // ---- S1: no double count on a ghost ----
        {
            var belt = new GhostPool.Card(ItemId("Belt"), "Gold", "", 0, 0, "Item");
            var bare = GhostPool.Build(repo, Ghost(1400, null, belt), ECombatantId.Opponent, "ghost");
            check("a bare ghost with Belt (live 1400): own Max Health solved to 1000", bare.HealthMax == 1000 && bare.Health == 1000, $"{bare.HealthMax}");
            Quiet(Hero(ECombatantId.Player, 1000), bare);
            check("and it fights at 1400, not 1960", bare.EffectiveHealthMax == 1400 && bare.Health == 1400, $"{bare.EffectiveHealthMax}, {bare.Health}");
            var gains = GhostPool.Build(repo, Ghost(1400, new Dictionary<string, int> { ["HealthMax"] = 1000 }, belt), ECombatantId.Opponent, "ghost");
            Quiet(Hero(ECombatantId.Player, 1000), gains);
            check("a pool-gains ghost (heroAttrs HealthMax 1000) with Belt fights at 1400", gains.HealthMax == 1000 && gains.EffectiveHealthMax == 1400 && gains.Health == 1400,
                  $"{gains.HealthMax}, {gains.EffectiveHealthMax}");
            var appetite = GhostPool.Build(repo, Ghost(1500, null, new GhostPool.Card(SkillId("Large Appetites"), "Silver", "", 100, 1, "Skill")), ECombatantId.Opponent, "ghost");
            Quiet(Hero(ECombatantId.Player, 1000), appetite);
            check("a bare ghost with Large Appetites (live 1500) fights at 1500", appetite.HealthMax == 1000 && appetite.EffectiveHealthMax == 1500 && appetite.Health == 1500,
                  $"{appetite.HealthMax}, {appetite.EffectiveHealthMax}");
            var plain = GhostPool.Build(repo, Ghost(1234, null, new GhostPool.Card(ItemId("Cutlass"), "Gold", "", 0, 0, "Item")), ECombatantId.Opponent, "ghost");
            check("a ghost without a Max Health aura keeps its live Max Health", plain.HealthMax == 1234 && plain.Health == 1234, $"{plain.HealthMax}");
        }

        // ---- S1: regeneration auras ----
        {
            var p = Hero(ECombatantId.Player, 1000);
            var regenerative = Skill(p, "Regenerative", ETier.Silver);
            var amount = regenerative.GetAttributeValue(ECardAttributeType.RegenApplyAmount) ?? 0;
            var result = Quiet(p, null, 3000);
            check("Regenerative (Silver): the player regenerates its amount each second", amount > 0 && p.EffectiveRegen == amount
                  && result.PlayerOutput.GetValueOrDefault("regen") >= 3 * amount, $"amount {amount}, regen {p.EffectiveRegen}, ledger {result.PlayerOutput.GetValueOrDefault("regen")}");
            var q = Hero(ECombatantId.Player, 1000);
            var ring = Item(q, "Soul Ring", ETier.Gold, 0);
            Folded(q);
            check("Soul Ring (Gold): +its RegenApplyAmount regeneration", q.EffectiveRegen == (ring.GetAttributeValue(ECardAttributeType.RegenApplyAmount) ?? -1) && q.EffectiveRegen > 0, $"{q.EffectiveRegen}");
            var skill = new GhostPool.Card(SkillId("Regenerative"), "Silver", "", 100, 1, "Skill");
            var bareGhost = GhostPool.Build(repo, Ghost(1000, null, skill), ECombatantId.Player, "ghost");
            var oldGains = GhostPool.Build(repo, Ghost(1000, new Dictionary<string, int> { ["HealthRegen"] = amount }, skill), ECombatantId.Player, "ghost");
            var newGains = GhostPool.Build(repo, Ghost(1000, new Dictionary<string, int> { ["HealthMax"] = 1000 }, skill), ECombatantId.Player, "ghost");
            foreach (var g in new[] { bareGhost, oldGains, newGains }) Folded(g);
            check("ghosts with Regenerative regenerate its amount once (bare, old heroAttrs with the live regen, new heroAttrs)",
                  new[] { bareGhost, oldGains, newGains }.All(g => g.Regen == 0 && g.EffectiveRegen == amount),
                  string.Join(", ", new[] { bareGhost, oldGains, newGains }.Select(g => $"{g.Regen}+{g.EffectiveRegen - g.Regen}")));
        }

        // ---- S1: "Tooltip Handling" player auras, hero aura order, player Crit Chance ----
        {
            var tempo = Hero(ECombatantId.Player, 1000, EHero.Hero8);
            Skill(tempo, "C Minor", ETier.Gold);
            Folded(tempo);
            check("C Minor's +2 Tempo is its tooltip's: no standing Tempo (live: 0 at the start on 97 of 97 boards)",
                  tempo.GetAttributeValue(EPlayerAttributeType.Tempo) == 0 && !tempo.AuraExtra.ContainsKey(EPlayerAttributeType.Tempo));
            int Enraged(params (string Name, bool Item)[] cards)
            {
                var side = Hero(ECombatantId.Player, 1000);
                side.Extra[EPlayerAttributeType.EnragedDurationMax] = 5000;
                var at = 0;
                foreach (var (name, item) in cards)
                    if (item) Item(side, name, repo.Items.Values.First(c => c.InternalName == name).Tiers.Keys.Max(), at++);
                    else Skill(side, name, repo.Skills.Values.First(c => c.InternalName == name).Tiers.Keys.Max());
                Folded(side);
                return side.GetAttributeValue(EPlayerAttributeType.EnragedDurationMax) ?? 0;
            }
            var (shortened, extended, karst, both) = (Enraged(("Shortened Rage", false)), Enraged(("Extended Rage", false)), Enraged(("Karst", true)),
                                                      Enraged(("Karst", true), ("Shortened Rage", false)));
            check("Enraged for 4000 / 6000 / 2500 / 2000 ms (Shortened Rage, Extended Rage, Karst, Karst with Shortened Rage: live 393, 224, 4, 20 boards)",
                  (shortened, extended, karst, both) == (4000, 6000, 2500, 2000), $"{shortened}, {extended}, {karst}, {both}");
            var wild = Hero(ECombatantId.Player, 1000);
            var plainItem = Item(wild, "Cutlass", ETier.Gold, 0);
            Skill(wild, "Wild Strength", ETier.Gold);
            var engine = Folded(wild);
            var crits = Enumerable.Range(0, 4000).Count(_ => engine.RollCrit(plainItem));
            var none = Hero(ECombatantId.Player, 1000);
            var noneItem = Item(none, "Cutlass", ETier.Gold, 0);
            var noneEngine = Folded(none);
            var noneCrits = Enumerable.Range(0, 4000).Count(_ => noneEngine.RollCrit(noneItem));
            check("Wild Strength's +5% Crit Chance crits an item that has none (about 200 of 4000 rolls; none without it)",
                  (plainItem.GetAttributeValue(ECardAttributeType.CritChance) ?? 0) == 0 && crits is > 140 and < 260 && noneCrits == 0, $"{crits}, {noneCrits}");
        }

        // ---- S4: prices a lower tier lists ----
        {
            int Price(string name, ETier tier, ECardAttributeType type)
                => TierResolver.Resolve(repo.Items.Values.Cast<BazaarGameShared.Domain.Cards.TCardBase>().Concat(repo.Skills.Values).First(c => c.InternalName == name), tier, null)
                    .GetValueOrDefault(type, -1);
            RunData.CardMeta Meta(string name) => data.Cards.Values.First(c => c.Name == name);
            check("Catalyst and Chunk of Lead sell for 0 at Gold (engine and run; live 97 of 114 and 10 of 10)",
                  Price("Catalyst", ETier.Gold, ECardAttributeType.SellPrice) == 0 && Price("Chunk of Lead", ETier.Gold, ECardAttributeType.SellPrice) == 0
                  && data.SellPrice(Meta("Catalyst"), "Gold") == 0 && data.SellPrice(Meta("Chunk of Lead"), "Gold") == 0,
                  $"{Price("Catalyst", ETier.Gold, ECardAttributeType.SellPrice)}, {data.SellPrice(Meta("Chunk of Lead"), "Gold")}");
            check("Mystery Flavor sells for 0 at Legendary (live 39 of 45); Fiery Rebirth costs 50 at Legendary",
                  Price("Mystery Flavor", ETier.Legendary, ECardAttributeType.SellPrice) == 0 && data.SellPrice(Meta("Mystery Flavor"), "Legendary") == 0
                  && Price("Fiery Rebirth", ETier.Legendary, ECardAttributeType.BuyPrice) == 50 && data.BuyPrice(Meta("Fiery Rebirth"), "Legendary") == 50);
            var cutlass = Meta("Cutlass");
            check("a card that lists no price still has the table's", data.SellPrice(cutlass, "Gold") > 0
                  && Price("Cutlass", ETier.Gold, ECardAttributeType.SellPrice) == data.SellPrice(cutlass, "Gold"), $"{data.SellPrice(cutlass, "Gold")}");
        }

        // ---- S5: Tempo cost reductions ----
        {
            var side = Hero(ECombatantId.Player, 1000, EHero.Hero8);
            var drone = Item(side, "Disco Drone", ETier.Bronze, 0);
            drone.Nudge(ECardAttributeType.PercentTempoCostReduction, 50);
            var mints = Item(side, "Dragon's Breath Mints", ETier.Bronze, 2);
            mints.Nudge(ECardAttributeType.FlatTempoCostReduction, 3);
            check("Tempo cost reductions: Disco Drone 8 at 50% costs 4, Dragon's Breath Mints 5 less 3 costs 2 (as live)",
                  drone.GetAttributeValue(ECardAttributeType.TempoCost) == 4 && drone.PrintedTempoCost == 8 && mints.GetAttributeValue(ECardAttributeType.TempoCost) == 2,
                  $"{drone.GetAttributeValue(ECardAttributeType.TempoCost)}, {mints.GetAttributeValue(ECardAttributeType.TempoCost)}");
        }

        // ---- S6: CanCrit as shipped ----
        {
            var differ = new List<string>();
            var heals = 0;
            foreach (var template in repo.Items.Values)
                foreach (var tier in template.Tiers.Keys)
                {
                    if (!data.Cards.TryGetValue(template.Id, out var meta)) continue;
                    var card = new CardInstance(template, tier, null, EContainerSocketId.Socket_0);
                    var shipped = card.HiddenTags.Contains(EHiddenTag.CanCrit) || card.GetActiveAbilities().Any(a => a.Trigger is TTriggerOnCardFired
                        && a.Action is TActionPlayerDamage or TActionPlayerShieldApply or TActionPlayerHeal or TActionPlayerReviveHeal
                            or TActionPlayerBurnApply or TActionPlayerPoisonApply or TActionPlayerRegenApply);
                    if (shipped != meta.CanCrit(tier.ToString(), null)) differ.Add($"{template.InternalName}@{tier}");
                    if (shipped && CardRules.Attribute(meta, tier.ToString(), "DamageAmount") <= 0 && CardRules.Attribute(meta, tier.ToString(), "CritChance") <= 0) heals++;
                }
            check("CanCrit is the shipped rule on every item and tier (hidden tag, or a fired Damage/Shield/Heal/Burn/Poison/Regen ability)",
                  differ.Count == 0 && heals > 0, $"{differ.Count} differ {string.Join(", ", differ.Take(5))}; {heals} item tiers without Damage or Crit Chance can crit");
        }

        // ---- S6: gold a card hands out between fights is gold gained ----
        {
            var (s, _) = make(5, 100);
            var envelopeCard = data.Cards.Values.First(c => c.Name == "Red Envelope");
            var envelope = new Held { Card = envelopeCard, Tier = envelopeCard.StartingTier };
            s._skills.Add(envelope);  // a skill: "when you buy this, gain gold" (the path Hydraulic Press's and Side Quests' gold takes too)
            var (gold, counted) = (s._gold, s._counters[3]);
            s.Dispatch(RunTrigger.CardPurchased, envelope);
            check("Red Envelope's gold (bought) counts as gold gained (Custom_3)", s._gold > gold && s._counters[3] - counted == s._gold - gold,
                  $"gold +{s._gold - gold}, counted +{s._counters[3] - counted}");
        }

        // ---- S2: every non-PvP fight of a day ----
        {
            var (s, _) = make(3, 100);
            var monster = data.CombatsById.Values.Where(c => c.Tier == "Bronze" && repo.Monsters.Any(m => m.Id == c.MonsterId)).OrderBy(c => c.Level).First();
            for (var n = 0; n < 4; n++) s._board.Add(new Held { Card = data.Cards.Values.First(c => c.Name == "Katana"), Tier = "Diamond" });
            s.PveFight(new List<RunData.CombatEncounter> { monster }, hour: true);
            s._board.Clear();
            s.PveFight(new List<RunData.CombatEncounter> { monster }, hour: true);
            var fights = (JArray)s._today["fights"]!;
            check("two monster fights in a day are both recorded, won then lost", fights.Count == 2 && (bool)fights[0]["won"]! && !(bool)fights[1]["won"]!
                  && (string?)fights[0]["kind"] == "pve" && (bool?)s._today["pveWon"] == false, fights.ToString(Newtonsoft.Json.Formatting.None));
        }

        // ---- S6: Begin reads the hero's own attributes ----
        {
            var (b, _) = make(5, 100);
            b.Begin(new GhostPool.Board("Vanessa", 6, "opponent", new Dictionary<string, int> { ["HealthMax"] = 1400, ["Level"] = 7, ["HealthRegen"] = 9 },
                new List<GhostPool.Card> { new(ItemId("Belt"), "Gold", "", 0, 0, "Item") }, "")
                { HeroAttributes = new Dictionary<string, int> { ["HealthMax"] = 1000, ["HealthRegen"] = 4, ["Custom_5"] = 3, ["Custom_8"] = 2 } });
            check("a run started from a pool-gains board takes its own Max Health, regeneration and counters", b._healthMax == 1000 && b._regen == 4
                  && b._counters[5] == 3 && b._counters[8] == 2, $"{b._healthMax}, {b._regen}, {b._counters[5]}, {b._counters[8]}");
            var (c, _) = make(5, 100);
            c.Begin(new GhostPool.Board("Vanessa", 6, "opponent", new Dictionary<string, int> { ["HealthMax"] = 1400, ["Level"] = 7, ["HealthRegen"] = 9 },
                new List<GhostPool.Card> { new(ItemId("Belt"), "Gold", "", 0, 0, "Item") }, ""));
            check("and from a bare one, its Max Health less Belt's 40%", c._healthMax == 1000 && c._regen == 9, $"{c._healthMax}, {c._regen}");
        }

        // ---- S6: a shop is listed again for a new layout ----
        {
            var asked = new List<Decision>();
            RunData.CardMeta large = data.Cards.Values.First(c => c.Type == "Item" && c.Size == "Large" && c.HasTier("Bronze") && c.Eligibility != "Never");
            RunData.CardMeta small = data.Cards.Values.First(c => c.Name == SmallName);
            var (s, _) = scripted((sim, d) =>
            {
                asked.Add(d);
                if (asked.Count > 1) return d.Options.Count - 1;
                var starts = sim.PlayStarts();
                starts[0] = -1;  // the first board item to the stash
                return sim.PlayArrange(starts) ? Reask : d.Options.Count - 1;
            });
            var (low, high) = SocketBoard.UnlockedRange(s._level);
            for (var n = 0; n < high - low - 1; n++) s._board.Add(new Held { Card = small, Tier = small.StartingTier });  // 2 board cells free
            for (var n = 0; n < StashCells - 2; n++) s._stash.Add(new Held { Card = small, Tier = small.StartingTier });  // 2 stash cells free
            s.ShopByPolicy(data.MerchantsById.Values.First(), new List<Offer> { new(large, "Bronze", 1) }, new HashSet<Guid>());
            bool Offers(Decision d) => d.Options.Any(o => o.Kind == "buy" && o.Card == large.Id);
            check("a Large offer with no room is offered once a board item went to the stash", asked.Count == 2 && !Offers(asked[0]) && Offers(asked[1]),
                  $"{asked.Count} asked, {string.Join(" / ", asked.Select(a => a.Options.Count(o => o.Kind == "buy")))} buy options");
        }
    }

    /// <summary>A Small item with no aura or ability on the hero (six of them only fill a hand).</summary>
    private const string SmallName = "Disco Drone";
    private const ETier SmallTier = ETier.Bronze;
}
