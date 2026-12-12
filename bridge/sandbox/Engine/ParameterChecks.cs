using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Durations;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Targeting;
using BazaarGameShared.Domain.Values;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.Engine;

/// <summary>Bounded regression fixtures using the repository's real definitions.</summary>
internal static class ParameterChecks
{
    internal static int Execute(CardRepository repo)
    {
        var checks = 0;
        void Check(bool good, string detail)
        {
            if (!good) throw new InvalidOperationException("parameter regression: " + detail);
            Console.WriteLine("PASS " + detail);
            checks++;
        }
        Combatant Side(ECombatantId id) => new() { CombatantId = id,
            Label = id == ECombatantId.Player ? "player" : "opponent", Health = 1000000, HealthMax = 1000000 };
        CardInstance Card(Combatant side, string name, int slot)
        {
            var template = repo.Items.Values.FirstOrDefault(c => c.InternalName == name)
                ?? (BazaarGameShared.Domain.Cards.TCardBase)repo.Skills.Values.First(c => c.InternalName == name);
            var card = new CardInstance(template, ETier.Diamond, null, (EContainerSocketId)slot) { Owner = side };
            if (repo.Items.ContainsKey(template.Id)) side.HandInventory.AddItem(card, (EContainerSocketId)slot, true);
            else side.Skills.Add(card);
            return card;
        }
        (CombatEngine Engine, Combatant Player, Combatant Opponent) Fight(int ms, bool runPhase = false)
        {
            var player = Side(ECombatantId.Player); var opponent = Side(ECombatantId.Opponent);
            return (new CombatEngine(new RunContext { Player = player, Opponent = opponent },
                new CombatRules { RunPhase = runPhase, MaxCombatMs = ms, SandstormDamageStartMs = int.MaxValue, SandstormWarningMs = int.MaxValue }), player, opponent);
        }
        void Execute(CombatEngine engine, CardInstance host, ITAction action)
            => ActionExecutor.Execute(engine, new RunContext { Player = (Combatant)host.Owner!, Opponent = Side(ECombatantId.Opponent) },
                                      new Coverage(), new Random(0), action, host);
        CombatResult RunWithStart(CombatEngine engine, CardInstance host, ITAction action)
        {
            var original = host.Template.Abilities["0"];
            host.Template.Abilities["0"] = new TCardAbility
                { Id = "0", Trigger = new TTriggerOnFightStarted(), Action = action };
            try { return engine.Run(); }
            finally { host.Template.Abilities["0"] = original; }
        }
        TActionCardModifyAttribute Gain(ECardAttributeType type, int amount, int? ms = null)
            => new() { Target = new TTargetCardSelf(), AttributeType = type,
                Operation = EAttributeModifierOperation.Add, Value = new TFixedValue { Value = amount },
                Duration = ms is { } time ? new TCombatDuration { DurationInMs = time } : null };
        var food = repo.Items.Values.First(c => c.Size == ECardSize.Small && c.Tags.Contains(ECardTag.Food)).InternalName;
        foreach (var name in new[] { "Harpoon", "Singularity", "Disintegration Ray", "Eye of the Colossus",
            "Wrecking Ball", "Oblivion Cannon", "Oblivion Core", "Rex Spex", "Dilly", "LavaRoller",
            "Parts Picker", "Fruit Press", "Trollosaur", "Antimatter Chamber", "Void Disruptor" })
        {
            var f = Fight(300);
            var host = Card(f.Player, name, 4);
            for (var slot = 0; slot < 10; slot++)
            {
                Card(f.Opponent, food, slot);
                if (slot < 4 || slot >= 4 + (int)host.Size) Card(f.Player, food, slot);
            }
            var disable = host.GetActiveAbilities().Select(a => a.Action).OfType<TActionCardDisable>()
                .First(a => name != "Antimatter Chamber" || a.Target is TTargetCardRandom);
            var targets = f.Engine.ResolveCardTargets(disable.Target, host, 1000).OfType<CardInstance>().ToList();
            var expected = name == "Antimatter Chamber" ? 3 : name == "Void Disruptor" ? 2 : 1;
            Check(targets.Count >= expected, name + " fixture has enough eligible targets");
            Execute(f.Engine, host, disable);
            Check(targets.Count(c => c.State == ECardState.Disabled) == expected, name + " destroys " + expected);
            if (name == "Trollosaur")
            {
                var result = f.Engine.Run();
                Check(result.Events.Any(e => e.Kind == "use" && e.Detail == "Trollosaur"), "Trollosaur uses itself after destruction");
            }
        }
        // War Almanac (a 50% Damage buff for 7 seconds) is Vanessa's Fence in the Season 20 data; the timers below
        // cover the same duration.
        {
            var f = Fight(6000); var duck = Card(f.Player, "Sitting Duck", 0);
            var weapon = Card(f.Player, "Throwing Knives", 1);
            f.Engine.FoldAurasForInspection();
            Check(weapon.GetAttributeValue(ECardAttributeType.DestroyImmunity) > 0, "Sitting Duck protection initially active");
            var result = f.Engine.Run(); f.Engine.FoldAurasForInspection();
            Check(duck.State == ECardState.Disabled, "Sitting Duck destroys itself after its timer");
            Check((weapon.GetAttributeValue(ECardAttributeType.DestroyImmunity) ?? 0) == 0, "Sitting Duck protection ends on destruction");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            var result = RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.Ammo, -2), Gain(ECardAttributeType.Ammo, -100, 525)] });
            Check(result.Interactions.Any(i => i.Kind == "timed-apply" && i.Amount == -2), "timed Ammo clamps requested -100 to applied -2");
            Check(host.Ammo == 2, "timed Ammo restores only the clamped applied delta");
            Check(result.Interactions.Any(i => i.Kind == "timed-expire" && i.Ms == 550), "expiry rounds up to first frame (525 -> 550ms)");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            f.Player.Shield = 10;
            f.Engine.ApplyPlayerAttribute(f.Player, EPlayerAttributeType.Shield, -100, host, new TCombatDuration { DurationInMs = 500 });
            f.Engine.Run();
            Check(f.Player.Shield == 10, "timed player Shield reverses clamped delta");
            Check(f.Engine.FightKept.Count == 0 && f.Engine.RunTemporaries.Count == 0, "combat timers never enter run persistence");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            var result = RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.DamageAmount, 5, 500),
                 new TActionCardDisable { Target = new TTargetCardSelf() }] });
            Check(host.State == ECardState.Disabled && host.CombatGains.GetValueOrDefault(ECardAttributeType.DamageAmount) == 0,
                "disabled card retains then expires ordinary timed gains");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.Flying, 1, 500),
                 new TActionCardDisable { Target = new TTargetCardSelf() },
                 new TActionCardRepair { Target = new TTargetCardSelf() }] });
            Check(host.State == ECardState.Alive && host.GetAttributeValue(ECardAttributeType.Flying) == 0,
                "destruction cancels timers for cleared statuses across repair");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            var result = RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.Custom_0, 1, 500),
                 new TActionPlayerModifyAttribute { Target = ((TActionPlayerModifyAttribute)repo.Items.Values.First(c => c.InternalName == "Ghillie Suit").Abilities["0"].Action).Target,
                     AttributeType = EPlayerAttributeType.Shield, Operation = EAttributeModifierOperation.Add,
                     Value = new TFixedValue { Value = 10 }, Duration = new TCombatDuration { DurationInMs = 500 } },
                 Gain(ECardAttributeType.Custom_1, 1, 500)] });
            Check(result.Interactions.Where(i => i.Kind == "timed-expire").Select(i => i.Detail)
                .SequenceEqual(new[] { "Custom_0", "Shield", "Custom_1" }), "mixed card/player timers expire in application order");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            var result = RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.DamageAmount, 5, 500),
                 new TActionCardDestroy { Target = new TTargetCardSelf() }] });
            Check(host.State == ECardState.Transformed && !result.Interactions.Any(i => i.Kind == "timed-expire"),
                "permanently removed/transformed instance does not publish old expiry");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            var before = host.GetAttributeValue(ECardAttributeType.DamageAmount) ?? 0;
            RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.DamageAmount, 5, 500), Gain(ECardAttributeType.DamageAmount, 7, 250),
                 Gain(ECardAttributeType.DamageAmount, 9)] });
            Check(host.GetAttributeValue(ECardAttributeType.DamageAmount) == before + 9,
                "overlapping timers preserve independent permanent gains");
        }
        {
            var f = Fight(1200, runPhase: true); var host = Card(f.Player, "Throwing Knives", 0);
            var dayGain = new TActionCardModifyAttribute { Target = new TTargetCardSelf(),
                AttributeType = ECardAttributeType.Custom_1, Operation = EAttributeModifierOperation.Add,
                Value = new TFixedValue { Value = 2 },
                Duration = new TDeterminantDuration { DurationType = EDeterminantDurationType.UntilEndOfDay } };
            var result = RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.Custom_0, 1, 500), dayGain] });
            Check(host.GetAttributeValue(ECardAttributeType.Custom_0) == 1
                  && !result.Interactions.Any(i => i.Kind == "timed-expire"), "run-phase combat-duration behavior unchanged");
            Check(f.Engine.RunTemporaries.Count == 1 && f.Engine.RunTemporaries[0] is CombatEngine.TemporaryCardGain
                { Attribute: ECardAttributeType.Custom_1, Delta: 2, Until: EDeterminantDurationType.UntilEndOfDay },
                "run-phase day effect still uses Lapsing/RunTemporaries");
        }
        {
            var f = Fight(1200); var host = Card(f.Player, "Throwing Knives", 0);
            RunWithStart(f.Engine, host, new TActionAnd { Actions =
                [Gain(ECardAttributeType.Flying, -1, 500),
                 new TActionCardDisable { Target = new TTargetCardSelf() }] });
            Check(host.GetAttributeValue(ECardAttributeType.Flying) == 0,
                "destruction retains timers for status deltas it did not clear");
        }
        Console.WriteLine($"parameter checks: {checks} passed");
        return 0;
    }
}
