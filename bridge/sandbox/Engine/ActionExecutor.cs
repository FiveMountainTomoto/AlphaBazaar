using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.Actions.Costs;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Spawning.SpawningContexts;
using BazaarGameShared.Domain.Targeting;
using BazaarGameShared.Domain.Values.ReferenceValues;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.Engine;

/// <summary>
/// The half of the engine the shipped assembly does not contain.
///
/// Targeting and value resolution are delegated to BazaarGameShared; only the
/// state mutation lives here. Anything not handled is recorded in Coverage
/// rather than ignored, so a result never silently understates a board.
/// </summary>
public static partial class ActionExecutor
{
    public static void Execute(CombatEngine engine, RunContext run, Coverage coverage,
                               Random random, ITAction action, CardInstance host,
                               bool isCrit = false, long useId = 0)
    {
        // Cost is declared on TActionCardBase and TActionPlayerBase, so it is read
        // once here rather than in each of the forty-five actions that carry it.
        // TActionAnd has no cost of its own; its children are each charged.
        var cost = action switch
        {
            TActionCardBase card => card.Cost,
            TActionPlayerBase player => player.Cost,
            _ => null,
        };
        if (!engine.TryPayCost(cost, host)) return;

        switch (action)
        {
            case TActionAnd composite:
                foreach (var inner in composite.Actions)
                    Execute(engine, run, coverage, random, inner, host, isCrit, useId);
                return;

            // ---- player payloads ----
            case TActionPlayerDamage damage:
            {
                // The crit is rolled once for the use and then applied to every
                // target, so a multi-target weapon does not roll per victim.
                var payload = engine.ScaleForCrit(host,
                    Amount(engine, host, damage.ReferenceValue, ECardAttributeType.DamageAmount),
                    isCrit, ECardAttributeType.DamageCrit);
                var hurt = ForEachPlayer(engine, run, coverage, damage.Target, host,
                    (victim, amount) =>
                        engine.DealDamage(victim, amount, "damage", engine.OwnerOf(host), host,
                                          isCritical: isCrit),
                    payload, "PlayerDamage");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerDamage");
                foreach (var victim in hurt)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedDamage>(host, null, victim);
                return;
            }

            case TActionPlayerHeal heal:
            {
                // Overheal is the part of the heal that had nowhere to go, so it
                // has to be measured before the heal lands, not after.
                var spilled = new List<Combatant>();
                var healed = ForEachPlayer(engine, run, coverage, heal.Target, host,
                    (target, amount) =>
                    {
                        if (target.Health + amount > target.EffectiveHealthMax) spilled.Add(target);
                        engine.Heal(target, amount, "heal", sourceCard: host,
                                    isCritical: isCrit);
                    },
                    engine.ScaleForCrit(host,
                        Amount(engine, host, heal.ReferenceValue, ECardAttributeType.HealAmount),
                        isCrit, ECardAttributeType.HealCrit),
                    "PlayerHeal");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerHeal");
                foreach (var target in healed)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedHeal>(host, null, target);
                foreach (var target in spilled)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedOverHeal>(host, null, target);
                return;
            }

            case TActionPlayerShieldApply shield:
            {
                var shielded = ForEachPlayer(engine, run, coverage, shield.Target, host,
                    (target, amount) => engine.AddShield(target, amount, host,
                                                         isCritical: isCrit),
                    engine.ScaleForCrit(host,
                        Amount(engine, host, shield.ReferenceValue,
                               ECardAttributeType.ShieldApplyAmount),
                        isCrit, ECardAttributeType.ShieldCrit),
                    "PlayerShieldApply");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerShieldApply");
                foreach (var target in shielded)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedShield>(host, null, target);
                return;
            }

            case TActionPlayerBurnApply burn:
            {
                var burned = ForEachPlayer(engine, run, coverage, burn.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Burn, amount, host),
                    engine.ScaleForCrit(host,
                        Amount(engine, host, burn.ReferenceValue,
                               ECardAttributeType.BurnApplyAmount),
                        isCrit, ECardAttributeType.BurnCrit),
                    "PlayerBurnApply");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerBurnApply");
                foreach (var target in burned)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedBurn>(host, null, target);
                return;
            }

            case TActionPlayerPoisonApply poison:
            {
                var poisoned = ForEachPlayer(engine, run, coverage, poison.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Poison, amount, host),
                    engine.ScaleForCrit(host,
                        Amount(engine, host, poison.ReferenceValue,
                               ECardAttributeType.PoisonApplyAmount),
                        isCrit, ECardAttributeType.PoisonCrit),
                    "PlayerPoisonApply");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerPoisonApply");
                foreach (var target in poisoned)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedPoison>(host, null, target);
                return;
            }

            case TActionPlayerTempoApply tempo:
                ForEachPlayer(engine, run, coverage, tempo.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Tempo, amount, host),
                    Amount(engine, host, tempo.ReferenceValue,
                           ECardAttributeType.TempoApplyAmount),
                    "PlayerTempoApply");
                engine.NotifyTempoPerformed(host);
                coverage.Executed("PlayerTempoApply");
                return;

            case TActionPlayerTempoRemove tempoRemove:
                ForEachPlayer(engine, run, coverage, tempoRemove.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Tempo, -amount, host),
                    Amount(engine, host, tempoRemove.ReferenceValue,
                           ECardAttributeType.TempoRemoveAmount),
                    "PlayerTempoRemove");
                coverage.Executed("PlayerTempoRemove");
                return;

            case TActionPlayerRegenApply regen:
            {
                var regenerated = ForEachPlayer(engine, run, coverage, regen.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.HealthRegen, amount, host),
                    engine.ScaleForCrit(host,
                        Amount(engine, host, regen.ReferenceValue,
                               ECardAttributeType.RegenApplyAmount),
                        isCrit, ECardAttributeType.RegenCrit),
                    "PlayerRegenApply");
                if (isCrit) engine.NotifyCrit(host, useId);
                coverage.Executed("PlayerRegenApply");
                foreach (var target in regenerated)
                    engine.NotifyCardPerformed<TTriggerOnCardPerformedRegen>(host, null, target);
                return;
            }

            case TActionPlayerBurnRemove burnRemove:
                ForEachPlayer(engine, run, coverage, burnRemove.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Burn,
                                                    -Math.Min(amount, target.Burn), host),
                    Amount(engine, host, burnRemove.ReferenceValue, ECardAttributeType.BurnRemoveAmount),
                    "PlayerBurnRemove");
                coverage.Executed("PlayerBurnRemove");
                return;

            case TActionPlayerPoisonRemove poisonRemove:
                ForEachPlayer(engine, run, coverage, poisonRemove.Target, host,
                    (target, amount) =>
                        engine.ApplyPlayerAttribute(target, EPlayerAttributeType.Poison,
                                                    -Math.Min(amount, target.Poison), host),
                    Amount(engine, host, poisonRemove.ReferenceValue, ECardAttributeType.PoisonRemoveAmount),
                    "PlayerPoisonRemove");
                coverage.Executed("PlayerPoisonRemove");
                return;

            // ---- card payloads ----
            case TActionCardCharge charge:
            {
                var amount = ResolveOr(engine, host, charge.Value, ECardAttributeType.ChargeAmount);
                var charged = new List<CardInstance>();
                foreach (var target in Cards(engine, charge.Target, host,
                                             charge.TargetCount, CountAttribute(action)))
                {
                    engine.RecordEffectExecution("CardCharge", host, target);
                    var before = target.CooldownProgressMs;
                    // Charge fills the current cooldown bar; it is not a bank that
                    // can store several future uses. Keeping overflow made dense
                    // Dooltron/Finesse Shield chains fire Hydraulic Press two or
                    // three times where the authoritative replay fired it once.
                    var cap = CombatEngine.EffectiveCooldown(target,
                                                             CombatRules.DefaultFrameMs);
                    target.CooldownProgressMs = before >= cap ? before
                        : Math.Min(cap, before + amount);
                    engine.RecordCardInteraction("charge", host, target,
                                                 target.CooldownProgressMs - before,
                                                 "cooldown-progress");
                    if (target.CooldownProgressMs > before) charged.Add(target);
                    if (cap > 0 && before < cap && target.CooldownProgressMs >= cap)
                        engine.ChargeFilled(target);
                }
                coverage.Executed("CardCharge");
                // King Bitey: "when another Friend or Food is Charged". The charged card is the
                // subject (its trigger names Self by default), what charged it the source.
                foreach (var target in charged)
                    engine.Notify<TTriggerOnCardCharged>(new CombatEngine.TriggerScope { SubjectCard = target, SourceCard = host });
                return;
            }

            case TActionCardHaste haste:
            {
                var amount = ResolveOr(engine, host, haste.Value, ECardAttributeType.HasteAmount);
                var hasted = new List<CardInstance>();
                foreach (var target in Cards(engine, haste.Target, host,
                                             haste.TargetCount, CountAttribute(action)))
                {
                    engine.RecordEffectExecution("CardHaste", host, target);
                    if (amount <= 0) continue;
                    Accumulate(engine, target, ECardAttributeType.Haste, amount, host);
                    hasted.Add(target);
                }
                coverage.Executed("CardHaste");
                Announce<TTriggerOnCardPerformedHaste>(engine, host, hasted);
                return;
            }

            case TActionCardSlow slow:
            {
                var amount = ResolveOr(engine, host, slow.Value, ECardAttributeType.SlowAmount);
                var slowed = new List<CardInstance>();
                foreach (var target in Cards(engine, slow.Target, host,
                                             slow.TargetCount, CountAttribute(action)))
                {
                    engine.RecordEffectExecution("CardSlow", host, target);
                    // Radiant can absorb the whole amount. Nothing was slowed in
                    // that case, so "when you Slow" must not hear it.
                    var landed = Reduced(target, amount, ECardAttributeType.PercentSlowReduction);
                    if (landed <= 0) continue;
                    Accumulate(engine, target, ECardAttributeType.Slow, landed, host);
                    slowed.Add(target);
                }
                coverage.Executed("CardSlow");
                Announce<TTriggerOnCardPerformedSlow>(engine, host, slowed);
                return;
            }

            case TActionCardFreeze freeze:
            {
                var amount = ResolveOr(engine, host, freeze.Value, ECardAttributeType.FreezeAmount);
                var frozen = new List<CardInstance>();
                var targets = Cards(engine, freeze.Target, host,
                                    freeze.TargetCount, CountAttribute(action)).ToList();
                if (freeze.Target is TTargetCardRandom { Conditions: null } drawn
                    && targets.Any(target => !CombatEngine.HasCooldown(target)))
                    targets = engine.FreezeTargets(drawn, host, targets.Count);
                foreach (var target in targets)
                {
                    engine.RecordEffectExecution("CardFreeze", host, target);
                    var landed = Reduced(target, amount, ECardAttributeType.PercentFreezeReduction);
                    if (landed <= 0) continue;
                    Accumulate(engine, target, ECardAttributeType.Freeze, landed, host);
                    frozen.Add(target);
                }
                coverage.Executed("CardFreeze");
                Announce<TTriggerOnCardPerformedFreeze>(engine, host, frozen);
                return;
            }

            case TActionCardReload reload:
            {
                var amount = ResolveOr(engine, host, reload.Value, ECardAttributeType.ReloadAmount);
                var reloaded = new List<CardInstance>();
                foreach (var target in Cards(engine, reload.Target, host,
                                             reload.TargetCount, CountAttribute(action)))
                {
                    engine.RecordEffectExecution("CardReload", host, target);
                    if (!target.HasAmmoAttribute) continue;
                    var max = target.GetAttributeValue(ECardAttributeType.AmmoMax) ?? 0;
                    var before = target.Ammo;
                    target.Ammo = Math.Min(max, target.Ammo + amount);
                    if (target.Ammo == before) continue;
                    engine.CardAttributeMoved(target, ECardAttributeType.Ammo,
                                              before, target.Ammo, host);
                    reloaded.Add(target);
                }
                coverage.Executed("CardReload");
                Announce<TTriggerOnCardPerformedReload>(engine, host, reloaded);
                return;
            }

            case TActionCardModifyAttribute modify:
            {
                var shared = engine.ResolveValue(modify.Value, host);
                var perTarget = CombatEngine.TargetCardRead(modify.Value);
                foreach (var target in Cards(engine, modify.Target, host,
                                             modify.TargetCount, null))
                {
                    var value = modify.Value is BazaarGameShared.Domain.Values.ReferenceValues.TReferenceValueCardAttributeUnscaled
                        { Target: null } unscaled
                        ? engine.ResolveUnscaledForTarget(unscaled, host, target)
                        : perTarget is null ? shared : engine.ResolveForTarget(perTarget, host, target);
                    engine.RecordEffectExecution("CardModifyAttribute", host, target);
                    // reference 0.139.3's applicability gate lets the effect
                    // execute against every selected target, but Amount-family
                    // attributes mutate only cards whose resolved definition
                    // already supports that attribute. Jabalian Drum is present
                    // in the authoritative target list at frame 81, yet does not
                    // acquire DamageAmount from zero; the seven weapons do.
                    if (!AttributeApplicable(target, modify.AttributeType)) continue;
                    var current = target.GetAttributeValue(modify.AttributeType) ?? 0;
                    var delta = CombatEngine.ModifierDelta(modify.Operation, current, value);
                    Accumulate(engine, target, modify.AttributeType, delta, host, modify.Duration);
                    if (engine.Lapsing(modify.Duration) is { } until && delta != 0
                        && modify.AttributeType != ECardAttributeType.Ammo)
                        engine.RunTemporaries.Add(new CombatEngine.TemporaryCardGain(target, modify.AttributeType, delta, until));
                    else if (delta != 0 && modify.AttributeType != ECardAttributeType.Ammo
                             && engine.KeptAfterFight(modify.Duration, host, modify))
                        engine.FightKept.Add(new CombatEngine.TemporaryCardGain(target, modify.AttributeType, delta, null));
                }
                coverage.Executed("CardModifyAttribute");
                return;
            }

            case TActionCardDisable disable:
            {
                var broken = new List<CardInstance>();
                foreach (var target in Cards(engine, disable.Target, host, disable.TargetCount, CountAttribute(disable)))
                {
                    if (target.State != ECardState.Alive) continue;
                    // A disable is what the game calls "destroy" (Boom Boom Bot: "if this is
                    // Flying, destroy this" is a CardDisable), and it sets off "when destroyed":
                    // live, Boom Boom Bot's destruction hit for 480; without this the engine dealt 0.
                    if ((target.GetAttributeValue(ECardAttributeType.DestroyImmunity) ?? 0) > 0) continue;
                    engine.Notify<TTriggerOnBeforeCardDestroyed>(new CombatEngine.TriggerScope
                    {
                        SubjectCard = target,
                        SourceCard = host,
                        TargetCard = target,
                    });
                    if (target.State != ECardState.Alive) continue;
                    target.State = ECardState.Disabled;
                    engine.AbilitiesChanged();
                    // A destroyed card loses what was on it, silently: live, every destroyed card
                    // with Haste or Slow running had it go to 0 on that frame (12 of 12), and Boom
                    // Boom Bot's Flying went 1 -> 0 without a FlyingStop, so once repaired it had
                    // to take off again before its next use could blow it up.
                    foreach (var status in DestroyClears)
                        if (target.CombatGains.GetValueOrDefault(status) > 0)
                        {
                            engine.ForgetClearedTimers(target, new[] { status });
                            target.CombatGains[status] = 0;
                        }
                    engine.RecordCardInteraction("disable", host, target, 1, "disabled");
                    broken.Add(target);
                }
                coverage.Executed("CardDisable");
                // OnCardDisabled names the card that WENT DOWN as its subject and
                // whatever did it as the source, which is the other way round from
                // the Performed* family.
                foreach (var target in broken)
                    engine.Notify<TTriggerOnCardDisabled>(new CombatEngine.TriggerScope
                    {
                        SubjectCard = target,
                        SourceCard = host,
                    });
                engine.RecordCardInteraction("disable-count", host, host, broken.Count, "CardDisable");
                Announce<TTriggerOnCardPerformedDestruction>(engine, host, broken);
                return;
            }

            case TActionCardRepair repair:
            {
                var mended = new List<CardInstance>();
                foreach (var target in engine.RepairTargets(repair.Target, host, repair.TargetCount))
                {
                    target.State = ECardState.Alive;
                    // A destroyed card's cooldown stands still, and a repair starts it again
                    // from the top (live: Fire Bomb held at 3950 left from frame 81 to 99 and
                    // went back to 4000 when Recycler Bot mended it on frame 100).
                    target.CooldownProgressMs = 0;
                    engine.RecordCardInteraction("repair", host, target, 1, "repaired");
                    mended.Add(target);
                }
                coverage.Executed("CardRepair");
                foreach (var target in mended)
                    engine.Notify<TTriggerOnCardRepaired>(new CombatEngine.TriggerScope
                    {
                        SubjectCard = target,
                        SourceCard = host,
                        // Get Back In There! Hastes the repaired card (TTargetCardTriggerTarget).
                        TargetCard = target,
                    });
                return;
            }

            case TActionCardTransform transform:
            {
                var abilityId = host.Template.Abilities?
                    .FirstOrDefault(a => ReferenceEquals(a.Value.Action, transform)).Key;
                foreach (var target in Cards(engine, transform.Target, host,
                                             transform.TargetCount, CountAttribute(action)).ToList())
                    if (engine.TransformCard(target, host, abilityId, engine.Copies(transform.SpawnContext, host)))
                        engine.RecordCardInteraction("transform", host, target, 1, "transformed");
                coverage.Executed("CardTransform");
                return;
            }

            case TActionCardTransformDestroyed transform:
            {
                var abilityId = host.Template.Abilities?
                    .FirstOrDefault(a => ReferenceEquals(a.Value.Action, transform)).Key;
                var count = transform.SpawnContext is TSpawnContextQuery { Limit: TReferenceValueCardAttribute named }
                    ? CombatEngine.Whole(engine.ResolveValue(named, host)) : (int?)null;
                // Its targets are wrecks, which the shipped targeting leaves out (all three cards name Self).
                foreach (var target in transform.Target is TTargetCardSelf ? new List<CardInstance> { host }
                             : Cards(engine, transform.Target, host, transform.TargetCount, null).ToList())
                    if (engine.TransformDestroyed(target, host, abilityId, count))
                        engine.RecordCardInteraction("transform", host, target, 1, "transformed-destroyed");
                coverage.Executed("CardTransformDestroyed");
                return;
            }

            case TActionCardDestroy destroy:
            {
                var wrecked = new List<CardInstance>();
                foreach (var target in Cards(engine, destroy.Target, host,
                                             destroy.TargetCount, CountAttribute(action)))
                    if (engine.DestroyCard(target, host))
                    {
                        engine.RecordCardInteraction("destroy", host, target, 1, "destroyed");
                        wrecked.Add(target);
                    }
                coverage.Executed("CardDestroy");
                Announce<TTriggerOnCardPerformedDestruction>(engine, host, wrecked);
                return;
            }

            // An enchantment is not a modifier laid on top: it contributes
            // attributes, tags, abilities and auras that the tier resolver folds
            // in, so applying one mid-fight means resolving the card again.
            // Data uses determinant durations here (no TCombatDuration). Between fights
            // a day's or an hour's enchantment is listed for the run to take off
            // (CombatEngine.RunTemporaries; Mystery Flavor), as attribute gains are.
            case TActionCardEnchant enchant:
            {
                var enchanted = new List<CardInstance>();
                foreach (var target in Cards(engine, enchant.Target, host,
                                             enchant.TargetCount, CountAttribute(action)))
                {
                    if (enchant.PreventOverride && target.Enchantment is not null) continue;
                    var before = target.Enchantment;
                    target.Reenchant(enchant.Enchantment);
                    enchanted.Add(target);
                    if (engine.Lapsing(enchant.Duration) is { } until)
                        engine.RunTemporaries.Add(new CombatEngine.TemporaryEnchantment(target, before, target.Enchantment, until));
                    else if (engine.KeptAfterFight(enchant.Duration, host, enchant))
                        engine.FightKept.Add(new CombatEngine.TemporaryEnchantment(target, before, target.Enchantment, null));
                }
                engine.AbilitiesChanged();
                coverage.Executed("CardEnchant");
                AnnounceEnchant(engine, host, enchanted);
                return;
            }

            case TActionCardEnchantRandom enchantRandom:
            {
                var enchanted = new List<CardInstance>();
                foreach (var target in Cards(engine, enchantRandom.Target, host,
                                             enchantRandom.TargetCount,
                                             CountAttribute(action)))
                {
                    if (enchantRandom.PreventOverride && target.Enchantment is not null) continue;
                    // Only an enchantment the card actually carries a block for can
                    // be rolled. Rolling one it has no block for would resolve to a
                    // card with the name of an enchantment and none of its effects.
                    var pool = enchantRandom.Enchantments
                        .Where(candidate => target.Template is TCardItem { Enchantments: { } map }
                                            && map.ContainsKey(candidate.Enchantment))
                        .ToList();
                    if (pool.Count == 0) continue;
                    var before = target.Enchantment;
                    target.Reenchant(WeightedPick(pool, random));
                    enchanted.Add(target);
                    if (engine.Lapsing(enchantRandom.Duration) is { } until)
                        engine.RunTemporaries.Add(new CombatEngine.TemporaryEnchantment(target, before, target.Enchantment, until));
                    else if (engine.KeptAfterFight(enchantRandom.Duration, host, enchantRandom))
                        engine.FightKept.Add(new CombatEngine.TemporaryEnchantment(target, before, target.Enchantment, null));
                }
                engine.AbilitiesChanged();
                coverage.Executed("CardEnchantRandom");
                AnnounceEnchant(engine, host, enchanted);
                return;
            }

            case TActionCardEnchantRemove enchantRemove:
                foreach (var target in Cards(engine, enchantRemove.Target, host,
                                             enchantRemove.TargetCount,
                                             CountAttribute(action)))
                    target.Reenchant(null);
                engine.AbilitiesChanged();
                coverage.Executed("CardEnchantRemove");
                return;

            // Sizeinator: its target asks for Tiny == 0 and Medium or Large, and the attribute is all
            // Tiny is (CardInstance.Size).
            case TActionCardTiny tiny:
                foreach (var target in Cards(engine, tiny.Target, host, null, null))
                    if (!target.IsTiny && target.Template.Size > ECardSize.Small)
                        Accumulate(engine, target, ECardAttributeType.Tiny, 1, host);
                coverage.Executed("CardTiny");
                return;

            case TActionCardAddTagsList addTags:
                foreach (var target in Cards(engine, addTags.Target, host, null, null))
                    foreach (var tag in addTags.Tags) Tag(target, tag);
                coverage.Executed("CardAddTagsList");
                return;

            case TActionCardAddTagsRandom addRandom:
            {
                var count = addRandom.Value is null
                    ? 1
                    : Math.Max(1, CombatEngine.Whole(engine.ResolveValue(addRandom.Value, host)));
                foreach (var target in Cards(engine, addRandom.Target, host, null, null))
                {
                    var pool = addRandom.Tags.ToList();
                    for (var picked = 0; picked < count && pool.Count > 0; picked++)
                    {
                        var index = random.Next(pool.Count);
                        Tag(target, pool[index]);
                        pool.RemoveAt(index);
                    }
                }
                coverage.Executed("CardAddTagsRandom");
                return;
            }

            case TActionCardAddTagsBySource bySource:
            {
                var donors = Cards(engine, bySource.Source, host, null, null).ToList();
                foreach (var target in Cards(engine, bySource.Target, host, null, null))
                    foreach (var donor in donors)
                    {
                        foreach (var tag in donor.BaseTags) Tag(target, tag);
                        foreach (var tag in donor.BaseHiddenTags)
                        {
                            target.CombatHiddenTags.Add(tag);
                            target.HiddenTags.Add(tag);
                        }
                    }
                coverage.Executed("CardAddTagsBySource");
                return;
            }

            case TActionCardBeginSandstorm:
                engine.BeginSandstormNow();
                coverage.Executed("CardBeginSandstorm");
                return;

            // Flying is attribute 63 rather than a tag, so the shipped
            // conditionals can already query it once it is set here.
            case TActionCardFlyingStart flyStart:
            {
                // Only a card that was not already airborne "started flying";
                // re-asserting the state is not an event.
                var about = Cards(engine, flyStart.Target, host, null,
                                  CountAttribute(action)).ToList();
                foreach (var target in about)
                    engine.RecordEffectExecution("FlyingStart", host, target);
                // StartsFlying is the present tense of StartedFlying: one card in
                // the database listens for the moment before, the rest for after.
                foreach (var target in about)
                    engine.NotifyCardPerformed<TTriggerOnCardStartsFlying>(host, target, null);

                var tookOff = new List<CardInstance>();
                foreach (var target in about)
                    if (SetFlying(engine, target, true, host)) tookOff.Add(target);
                coverage.Executed("CardFlyingStart");
                AnnounceFlight<TTriggerOnCardStartedFlying>(engine, host, tookOff);
                return;
            }

            case TActionCardFlyingStop flyStop:
            {
                var about = Cards(engine, flyStop.Target, host, null,
                                  CountAttribute(action)).ToList();
                foreach (var target in about)
                    engine.NotifyCardPerformed<TTriggerOnCardStopsFlying>(host, target, null);

                var grounded = new List<CardInstance>();
                foreach (var target in about)
                    if (SetFlying(engine, target, false, host)) grounded.Add(target);
                coverage.Executed("CardFlyingStop");
                AnnounceFlight<TTriggerOnCardStoppedFlying>(engine, host, grounded);
                return;
            }

            case TActionCardFlyingToggle flyToggle:
            {
                var tookOff = new List<CardInstance>();
                var grounded = new List<CardInstance>();
                foreach (var target in Cards(engine, flyToggle.Target, host, null,
                                             CountAttribute(action)))
                {
                    var up = (target.GetAttributeValue(ECardAttributeType.Flying) ?? 0) <= 0;
                    if (up) engine.NotifyCardPerformed<TTriggerOnCardStartsFlying>(host, target, null);
                    else engine.NotifyCardPerformed<TTriggerOnCardStopsFlying>(host, target, null);
                    if (!SetFlying(engine, target, up, host)) continue;
                    (up ? tookOff : grounded).Add(target);
                }
                coverage.Executed("CardFlyingToggle");
                AnnounceFlight<TTriggerOnCardStartedFlying>(engine, host, tookOff);
                AnnounceFlight<TTriggerOnCardStoppedFlying>(engine, host, grounded);
                return;
            }

            case TActionPlayerRageApply rage:
                ForEachPlayer(engine, run, coverage, rage.Target, host,
                    (target, amount) => engine.AddRage(target, amount, host),
                    Amount(engine, host, rage.ReferenceValue, ECardAttributeType.RageApplyAmount),
                    "PlayerRageApply");
                coverage.Executed("PlayerRageApply");
                return;

            case TActionPlayerReviveHeal revive:
                ForEachPlayer(engine, run, coverage, revive.Target, host,
                    (target, amount) => engine.ReviveHeal(target, amount),
                    Amount(engine, host, revive.ReferenceValue, ECardAttributeType.HealAmount),
                    "PlayerReviveHeal");
                coverage.Executed("PlayerReviveHeal");
                return;

            case TActionPlayerModifyAttribute playerModify:
            {
                var value = engine.ResolveValue(playerModify.Value, host);
                HashSet<IPlayer> targets;
                try
                {
                    targets = playerModify.Target.GetTargets(engine.Targeting(host));
                }
                catch (Exception)
                {
                    coverage.Unsupported("playerTarget:" + playerModify.Target.GetType().Name, host.Name);
                    return;
                }

                foreach (var combatant in targets.OfType<Combatant>())
                {
                    engine.RecordEffectExecution("PlayerModifyAttribute", host, combatant);
                    var current = combatant.GetAttributeValue(playerModify.AttributeType) ?? 0;
                    var delta = CombatEngine.ModifierDelta(playerModify.Operation, current, value);
                    engine.ApplyPlayerAttribute(combatant, playerModify.AttributeType, delta, host, playerModify.Duration);
                    if (engine.Lapsing(playerModify.Duration) is { } until && delta != 0)
                        engine.RunTemporaries.Add(new CombatEngine.TemporaryPlayerGain(combatant, playerModify.AttributeType, delta, until));
                    else if (delta != 0 && engine.KeptAfterFight(playerModify.Duration, host, playerModify))
                        engine.FightKept.Add(new CombatEngine.TemporaryPlayerGain(combatant, playerModify.AttributeType, delta, null));
                }
                coverage.Executed("PlayerModifyAttribute");
                return;
            }

            case TActionCardForceUse forceUse:
                foreach (var target in Cards(engine, forceUse.Target, host, forceUse.TargetCount,
                                             CountAttribute(action)))
                {
                    engine.RecordCardInteraction("force-use", host, target, 1, "forced-use");
                    engine.ForceUse(target);
                }
                coverage.Executed("CardForceUse");
                return;

            // Upgrades and card spawns change the run, not the fight: in the run phase they
            // are handed to the run simulator with their targets resolved here.
            case TActionCardUpgrade upgrade when engine.RulesRunPhase:
                // The pick does not skip cards already at their top tier: Piggles upgrades a random
                // Piggles each morning, drew the Diamond Red Piggles and upgraded nothing (live: the
                // effect sent, no new tier). The run applies what can be applied.
                engine.RunRequests.Add(new CombatEngine.RunRequest(host, upgrade,
                    Cards(engine, upgrade.Target, host, upgrade.TargetCount, CountAttribute(upgrade)).ToList()));
                coverage.Executed("CardUpgrade");
                return;
            case TActionGameSpawnCards spawn when engine.RulesRunPhase:
                engine.RunRequests.Add(new CombatEngine.RunRequest(host, spawn, new List<CardInstance>(),
                    spawn.SpawnContext is TSpawnContextQuery { Limit: TReferenceValueCardAttribute limit }
                        ? CombatEngine.Whole(engine.ResolveValue(limit, host)) : null));
                coverage.Executed("GameSpawnCards");
                return;
            case TActionGameDealCards deal when engine.RulesRunPhase:
                // Globe, sold: visit an encounter of its tier.
                engine.RunRequests.Add(new CombatEngine.RunRequest(host, deal, new List<CardInstance>()));
                coverage.Executed("GameDealCards");
                return;
            // What the client draws.
            case TActionPlayerPortraitNext or TActionPlayerPortraitReset:
                return;
            // "At the end of each fight, get ...": the run's own FightEnded deals it (RunPhase); the fight's copy
            // of the trigger has nothing to hand it to.
            case TActionGameSpawnCards when engine.FightOver:
                return;
            case TActionGameReroll reroll when engine.RulesRunPhase:
                // Compass, Reroll Token, Backstage Pass: selling one deals the hour's encounters again.
                engine.RunRequests.Add(new CombatEngine.RunRequest(host, reroll, new List<CardInstance>()));
                coverage.Executed("GameReroll");
                return;

            case TActionGameAddToExclusionSet or TActionGameRemoveFromExclusionSet when engine.RulesRunPhase:
                engine.RunRequests.Add(new CombatEngine.RunRequest(host, action, new List<CardInstance>()));
                coverage.Executed(action.GetType().Name[7..]);
                return;

            // Anything else the engine does not model is recorded rather than
            // approximated, so the coverage report stays truthful.
            default:
                coverage.Unsupported(action.GetType().Name, host.Name);
                return;
        }
    }

    // ---- helpers ----

    /// <summary>
    /// Resolves the payload size. Most actions leave Value null and read the
    /// host attribute the tier table carries; a ReferenceValue override wins
    /// when present, which is how "damage equal to X" cards work.
    /// </summary>
    private static int Amount(CombatEngine engine, CardInstance host,
                              ITReferenceValue? reference, ECardAttributeType fallback)
    {
        if (reference is not null)
            return CombatEngine.Whole(engine.ResolveReference(reference, host));
        return host.GetAttributeValue(fallback) ?? 0;
    }

    private static int ResolveOr(CombatEngine engine, CardInstance host,
                                 BazaarGameShared.Domain.Values.ITValue? value,
                                 ECardAttributeType fallback)
    {
        if (value is not null)
            return CombatEngine.Whole(engine.ResolveValue(value, host));
        return host.GetAttributeValue(fallback) ?? 0;
    }

    /// <summary>
    /// Radiant is nothing but three attributes on the card -- PercentSlowReduction,
    /// PercentFreezeReduction and DestroyImmunity -- so honouring it is a matter of
    /// reading them where the effect lands rather than special-casing the
    /// enchantment. Most cards carry 50 (adjacent items, half as long); the
    /// self-immunity version carries 100.
    /// </summary>
    private static int Reduced(CardInstance target, int amount, ECardAttributeType reduction)
    {
        var percent = target.GetAttributeValue(reduction) ?? 0;
        if (percent <= 0) return amount;
        return Math.Max(0, amount - amount * Math.Min(100, percent) / 100);
    }

    private static bool AttributeApplicable(CardInstance target,
                                            ECardAttributeType attribute)
    {
        if (!AmountAttributesRequiringDefinition.Contains(attribute)) return true;
        return target.KnownAttributes.Contains(attribute);
    }

    // Generic applicability counters
    // and state fields may be introduced from an implicit zero; value-bearing
    // Amount attributes require definition support.
    private static readonly HashSet<ECardAttributeType>
        AmountAttributesRequiringDefinition =
        [
            ECardAttributeType.AmmoMax,
            ECardAttributeType.HealAmount,
            ECardAttributeType.SlowAmount,
            ECardAttributeType.HasteAmount,
            ECardAttributeType.ChargeAmount,
            ECardAttributeType.DamageAmount,
            ECardAttributeType.FreezeAmount,
            ECardAttributeType.ReloadAmount,
            ECardAttributeType.BurnApplyAmount,
            ECardAttributeType.RageApplyAmount,
            ECardAttributeType.BurnRemoveAmount,
            ECardAttributeType.RageRemoveAmount,
            ECardAttributeType.RegenApplyAmount,
            ECardAttributeType.TempoApplyAmount,
            ECardAttributeType.PoisonApplyAmount,
            ECardAttributeType.ShieldApplyAmount,
            ECardAttributeType.TempoRemoveAmount,
            ECardAttributeType.PoisonRemoveAmount,
        ];

    /// <summary>
    /// The one place a card's persistent attributes move, so it is also the one
    /// place "when this item gains Damage" can be heard from.
    /// </summary>
    /// <summary>A permanent attribute change the engine itself makes (a quest's counter), announced
    /// like any other.</summary>
    internal static void AddToAttribute(CombatEngine engine, CardInstance card, ECardAttributeType type, int delta)
        => Accumulate(engine, card, type, delta, card);

    internal static void AddToAttribute(CombatEngine engine, CardInstance card,
                                        ECardAttributeType type, int delta, CardInstance? source)
        => Accumulate(engine, card, type, delta, source);

    private static void Accumulate(CombatEngine engine, CardInstance card,
                                   ECardAttributeType type, int delta, CardInstance? source,
                                   BazaarGameShared.Domain.Durations.ITDuration? duration = null)
    {
        if (delta == 0) return;
        // Ammo is the card's live count, not a layered attribute: written to CombatGains it
        // never showed, so Shuriken's "when you use this, spend all its Ammo" spent nothing and
        // it kept firing on its remaining ammo (reference: one use in 25 s, the sandbox four).
        if (type == ECardAttributeType.Ammo)
        {
            if (!card.HasAmmoAttribute) return;
            var had = card.Ammo;
            var max = card.GetAttributeValue(ECardAttributeType.AmmoMax) ?? had;
            card.Ammo = Math.Clamp(had + delta, 0, Math.Max(had, max));
            engine.TimeCardAttribute(duration, card, type, card.Ammo - had, source);
            engine.CardAttributeMoved(card, type, had, card.Ammo, source);
            return;
        }
        var before = card.GetAttributeValue(type) ?? 0;
        card.CombatGains[type] = card.CombatGains.GetValueOrDefault(type) + delta;
        // CombatGains is an additive layer, including CooldownMax before reduction.
        // Revert the stored delta, not an aura/reduced view of that layer.
        engine.TimeCardAttribute(duration, card, type, delta, source);
        engine.CardAttributeMoved(card, type, before, card.GetAttributeValue(type) ?? 0, source);
    }

    /// <summary>Writes the flying flag and reports whether it actually moved.</summary>
    private static readonly ECardAttributeType[] DestroyClears =
    {
        ECardAttributeType.Haste, ECardAttributeType.Slow, ECardAttributeType.Freeze,
        ECardAttributeType.Flying,
    };

    private static bool SetFlying(CombatEngine engine, CardInstance card, bool flying,
                                  CardInstance? source)
    {
        var was = (card.GetAttributeValue(ECardAttributeType.Flying) ?? 0) > 0;
        if (was == flying) return false;
        card.CombatGains[ECardAttributeType.Flying] = flying ? 1 : 0;
        engine.CardAttributeMoved(card, ECardAttributeType.Flying,
                                  was ? 1 : 0, flying ? 1 : 0, source);
        return true;
    }

    /// <summary>
    /// Picks from a weighted enchantment list. The weights are floats in the
    /// data, so the roll is done in float and the last entry catches any rounding
    /// that leaves the cursor past the end.
    /// </summary>
    private static EEnchantmentType WeightedPick(
        List<BazaarGameShared.Domain.Cards.Enchantments.TEnchantmentWeightedEntry> pool,
        Random random)
    {
        var total = pool.Sum(entry => MathF.Max(0f, entry.Weight));
        if (total <= 0f) return pool[random.Next(pool.Count)].Enchantment;

        var roll = (float)random.NextDouble() * total;
        foreach (var entry in pool)
        {
            roll -= MathF.Max(0f, entry.Weight);
            if (roll <= 0f) return entry.Enchantment;
        }
        return pool[^1].Enchantment;
    }

    /// <summary>Grants a tag that has to survive the per-frame aura rebuild.</summary>
    private static void Tag(CardInstance card, ECardTag tag)
    {
        card.CombatTags.Add(tag);
        card.Tags.Add(tag);
    }

    /// <summary>
    /// Fires a "when a card performs X" trigger once per card actually affected,
    /// after the whole action has landed rather than between targets. A listener
    /// is free to slow or haste things itself, and running it mid-loop would have
    /// it react to a board the action has not finished changing.
    /// </summary>
    private static void Announce<TTrigger>(CombatEngine engine, CardInstance host,
                                           List<CardInstance> affected)
        where TTrigger : TTriggerBase
    {
        foreach (var target in affected)
            engine.NotifyCardPerformed<TTrigger>(host, target, null);
    }

    /// <summary>Disco: "when you Enchant an item in combat". The enchanted card is the subject (its
    /// trigger asks for one in your hand), what enchanted it the source.</summary>
    private static void AnnounceEnchant(CombatEngine engine, CardInstance host, List<CardInstance> enchanted)
    {
        foreach (var target in enchanted)
            engine.Notify<TTriggerOnCardEnchanted>(new CombatEngine.TriggerScope { SubjectCard = target, SourceCard = host });
    }

    /// <summary>
    /// StartedFlying and StoppedFlying are about the card that took off or landed: all 40
    /// listeners in the data put it in Subject ("when this starts Flying", "when your Vehicles
    /// start Flying") and have no Target; what made it fly is the Source. Announced with the
    /// actor as subject, Rocket Drone's "when this starts Flying, reload it" never answered
    /// Caracara lifting it, so it fired once a fight (reference: 6.3 times in 25 s).
    /// </summary>
    private static void AnnounceFlight<TTrigger>(CombatEngine engine, CardInstance host,
                                                 List<CardInstance> affected)
        where TTrigger : TTriggerBase
    {
        foreach (var flyer in affected)
            engine.Notify<TTrigger>(new CombatEngine.TriggerScope { SubjectCard = flyer, SourceCard = host });
    }

    private static IEnumerable<CardInstance> Cards(CombatEngine engine, TTargetCardBase? target,
                                                   CardInstance host, BazaarGameShared.Domain.Values.ITValue? countValue,
                                                   ECardAttributeType? countAttribute)
    {
        var limit = 0;
        if (countValue is not null) limit = CombatEngine.Whole(engine.ResolveValue(countValue, host));
        else if (countAttribute is { } attr) limit = host.GetAttributeValue(attr) ?? 0;
        // Missing counts preserve the shipped target's convention (random: all;
        // self/positional/section: their selected set), as DestroyTargets does.
        return engine.ResolveCardTargets(target, host, limit > 0 ? (uint)limit : null)
                     .OfType<CardInstance>();
    }

    /// <summary>
    /// Applies a player payload and reports who received it, so the caller can
    /// fire the matching "when a card performs X" trigger. An empty list means
    /// nothing happened -- a zero payload, or targeting this executor could not
    /// resolve -- and nothing should be announced.
    /// </summary>
    private static List<Combatant> ForEachPlayer(CombatEngine engine, RunContext run,
                                                 Coverage coverage, TTargetPlayerBase target,
                                                 CardInstance host, Action<Combatant, int> apply,
                                                 int amount, string observationAction)
    {
        var affected = new List<Combatant>();
        if (amount <= 0) return affected;
        HashSet<IPlayer> targets;
        try
        {
            targets = target.GetTargets(engine.Targeting(host));
        }
        catch (Exception)
        {
            coverage.Unsupported("playerTarget:" + target.GetType().Name, host.Name);
            return affected;
        }
        foreach (var combatant in targets.OfType<Combatant>())
        {
            engine.RecordEffectExecution(observationAction, host, combatant);
            apply(combatant, amount);
            affected.Add(combatant);
        }
        return affected;
    }
}
