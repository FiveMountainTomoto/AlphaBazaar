using System.Reflection;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Quests;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Durations;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.Actions.Costs;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarGameShared.Domain.Events;
using BazaarGameShared.Domain.EventSystems.Events;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Prerequisites;
using BazaarGameShared.Domain.Targeting;
using BazaarGameShared.Domain.Values;
using BazaarGameShared.Domain.Values.ReferenceValues;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.Engine;

/// <param name="Ms">Combat clock when the strike resolved.</param>
/// <param name="N">1-based strike index.</param>
/// <param name="Damage">Damage dealt to each side by this strike.</param>
/// <param name="PlayerHp">Player health after the strike.</param>
/// <param name="OpponentHp">Opponent health after the strike.</param>
public sealed record SandstormStrike(int Ms, int N, int Damage, int PlayerHp, int OpponentHp);

/// <param name="Hp">Health at the sample.</param>
/// <param name="Shield">Shield pool held at the sample, not shield applied.</param>
/// <param name="Ledger">Cumulative output credited to this side so far.</param>
public sealed record SideSample(int Hp, int Shield, int Burn, int Poison, int Regen,
                                Dictionary<string, long> Ledger);

public sealed record TraceSample(int Ms, SideSample Player, SideSample Opponent);

/// <param name="Ms">Combat clock when it happened.</param>
/// <param name="Kind">use, damage, unblockable, heal, shield, crit.</param>
/// <param name="Side">Whose side it landed on: 0 player, 1 opponent.</param>
/// <param name="Slot">Board slot of the card responsible, or -1.</param>
/// <param name="Detail">Ledger key for damage, card name for a use.</param>
public sealed record CombatEvent(int Ms, string Kind, int Side, int Slot, int Amount, string Detail);

/// <summary>
/// One endpoint in the causal interaction ledger. Board slots use their real
/// 0-9 positions; skills and hidden effects receive stable synthetic slots and
/// are distinguished by Kind, so duplicate cards never collapse by name alone.
/// </summary>
public sealed record InteractionEndpoint(int Side, int Slot, string Kind, string Name);

/// <summary>
/// A causal edge observed while the simulator resolved an action. Trigger edges
/// connect the card that caused an event to the listener that reacted; payload
/// edges connect the executing card to a card or player pool it changed.
/// </summary>
public sealed record InteractionEvent(int Ms, string Kind, InteractionEndpoint Source,
                                      InteractionEndpoint Target, int Amount, string Detail);

/// <param name="Ms">Combat clock.</param>
/// <param name="Pools">hp, shield, burn, poison, regen for player then opponent.</param>
public sealed record FrameSample(int Ms, int[] Pools);

/// <summary>
/// One effect target reached by the local executor. Frame/source/action/target
/// deliberately mirrors replay-bridge/v1; it is analysis
/// telemetry and never participates in combat resolution.
/// </summary>
public sealed record EffectExecutionSample(int Frame, string SourceKey,
                                           string Action, string TargetKey);

/// <summary>
/// One ability that ran, whether or not its action reached anything. The server's CardStats
/// count a skill's UseCount this way: every run of an ability that is not Immediate, from
/// frame 1 on, targets or not (Toxic Flame with no Poison item to buff: 10-16 uses, no
/// events). Analysis telemetry only.
/// </summary>
public sealed record AbilityExecutionSample(int Frame, string SourceKey, string Ability,
                                            EEffectPriority Priority);

/// <summary>
/// A card a transform put on the board: its side, socket, name, and the frame it arrived in.
/// Endpoint keys are by socket, so this is what tells a replacement's records from the
/// replaced card's. Analysis telemetry only.
/// </summary>
public sealed record SpawnSample(int Frame, int Side, int Slot, string Name);

/// <summary>
/// One server-shaped health/shield adjustment. Critical remains attached only
/// to this frame/side observation; the current replay has no effect foreign key.
/// </summary>
public sealed record PoolAdjustmentSample(int Frame, string Side, string Pool,
                                          int Amount, bool Critical,
                                          string DamageType);

/// <summary>
/// End-of-frame card state delta in the subset exported by ReplayAuditor.
/// Cooldown is remaining time, not the engine's accumulated progress value.
/// </summary>
public sealed record CardStateCheckpointSample(int Frame, string Key,
                                               string Attribute, int Previous,
                                               int Current, int Delta);

/// <summary>
/// How a fight stopped. A same-frame double kill and a timeout are both draws
/// (a double kill is the player's win under CombatRules.MutualKnockoutGoesToPlayer),
/// so Winner cannot tell them apart on its own.
/// </summary>
public enum EEndReason { PlayerDown, OpponentDown, MutualKnockout, Timeout }

public sealed record CombatResult
{
    /// <summary>A side label, or "draw".</summary>
    public required string Winner { get; init; }

    /// <summary>Why the fight stopped. See EEndReason.</summary>
    public required EEndReason EndReason { get; init; }
    public required int ElapsedMs { get; init; }
    public required bool ReachedSandstorm { get; init; }

    /// <summary>
    /// One entry per sandstorm strike, in order. Recorded so the arena can print
    /// the exact schedule rather than asserting it matches the observed model.
    /// </summary>
    public required List<SandstormStrike> SandstormLog { get; init; }

    /// <summary>Crits landed, per side. Zero when CritEnabled is off.</summary>
    public required int PlayerCrits { get; init; }
    public required int OpponentCrits { get; init; }

    /// <summary>Tempo actually spent, and abilities skipped because it was short.</summary>
    public required int TempoSpent { get; init; }
    public required int TempoUnaffordable { get; init; }
    public required Dictionary<string, long> PlayerOutput { get; init; }
    public required Dictionary<string, long> OpponentOutput { get; init; }
    /// <summary>
    /// One sample per second per side: live pools plus a copy of the cumulative
    /// ledger. Health alone cannot produce a damage curve once shields absorb, and
    /// the ledger alone cannot show how much shield a board is sitting on, so both
    /// are recorded. Curves for any ledger key are differences of this.
    /// </summary>
    public required List<TraceSample> Trace { get; init; }

    /// <summary>
    /// Every visible thing that happened, in order. This is what a replay is
    /// rendered from; the per-second Trace is too coarse to animate.
    /// </summary>
    public required List<CombatEvent> Events { get; init; }

    /// <summary>
    /// Causal card-to-card and card-to-pool events. This is analysis-only data;
    /// appending to it must never participate in combat resolution.
    /// </summary>
    public required List<InteractionEvent> Interactions { get; init; }

    /// <summary>
    /// Both sides' pools, sampled on every frame in which any of them moved.
    /// Skipping unchanged frames keeps a 120-second fight to a few hundred rows
    /// instead of 2400 without losing anything a viewer could see.
    /// </summary>
    public required List<FrameSample> Frames { get; init; }

    /// <summary>Raw local observations consumed by ReplayBridgeAdapter.</summary>
    public required List<EffectExecutionSample> EffectExecutions { get; init; }
    public required List<AbilityExecutionSample> AbilityExecutions { get; init; }
    public required List<SpawnSample> Spawns { get; init; }
    public required List<PoolAdjustmentSample> PoolAdjustments { get; init; }
    public required List<CardStateCheckpointSample> CardStateCheckpoints { get; init; }
    public required Coverage Coverage { get; init; }
}

/// <summary>
/// Deterministic 50ms-step combat evaluator.
///
/// Targeting, reference values, conditionals and prerequisites are delegated to
/// the shipped BazaarGameShared implementations. What is written here is the
/// part the shipped assembly does not contain: the frame loop, aura folding,
/// trigger dispatch and the action executor.
/// </summary>
public sealed class CombatEngine
{
    private readonly CombatRules _rules;
    private readonly RunContext _run;
    private readonly Combatant _player;
    private readonly Combatant _opponent;
    private readonly Coverage _coverage = new();
    private readonly Random _random;

    private int _nowMs;
    // One queue preserves application order across player and card effects, even when
    // their expiry times differ. Remove due entries before dispatching their watchers.
    private sealed record TimedEffect(long ExpiresMs, Action Revert,
                                      CardInstance? Card = null, ECardAttributeType? Attribute = null);
    private readonly List<TimedEffect> _timedEffects = new();

    internal void TimeCardAttribute(ITDuration? duration, CardInstance card,
                                    ECardAttributeType type, int delta, CardInstance? source)
    {
        if (_rules.RunPhase || delta == 0 || duration is not TCombatDuration timed) return;
        if (source is not null) RecordCardInteraction("timed-apply", source, card, delta,
            $"{type};expires={((long)_nowMs + timed.DurationInMs)}");
        _timedEffects.Add(new TimedEffect((long)_nowMs + timed.DurationInMs, () =>
        {
            // Disabled items keep ordinary UntilEndOfCombat gains and can be repaired;
            // their timed gains expire too. Transforms/permanent removal replace the
            // instance, so neither the replacement nor watchers inherit its old timer.
            if (card.State == ECardState.Transformed) return;
            ActionExecutor.AddToAttribute(this, card, type, -delta, null);
            if (source is not null) RecordCardInteraction("timed-expire", source, card, -delta, type.ToString());
        }, card, type));
    }

    private void TimePlayerAttribute(ITDuration? duration, Combatant side,
                                     EPlayerAttributeType type, int delta, CardInstance? source)
    {
        if (_rules.RunPhase || delta == 0 || duration is not TCombatDuration timed) return;
        if (source is not null) RecordPlayerInteraction("timed-apply", source, side, delta,
            $"{type};expires={((long)_nowMs + timed.DurationInMs)}");
        _timedEffects.Add(new TimedEffect((long)_nowMs + timed.DurationInMs, () =>
        {
            ApplyPlayerAttribute(side, type, -delta);
            if (source is not null) RecordPlayerInteraction("timed-expire", source, side, -delta, type.ToString());
        }));
    }

    // Destruction already removes these statuses silently. Do not later subtract
    // their old timed delta from a repaired item or a newly applied status.
    internal void ForgetClearedTimers(CardInstance card, IEnumerable<ECardAttributeType> cleared)
        => _timedEffects.RemoveAll(t => ReferenceEquals(t.Card, card)
                                       && t.Attribute is { } a && cleared.Contains(a));

    private void ExpireTimedEffects()
    {
        var due = _timedEffects.Where(t => _nowMs >= t.ExpiresMs).ToList();
        foreach (var effect in due)
        {
            // A preceding expiry's synchronous listener may already have cleared it.
            if (!_timedEffects.Remove(effect)) continue;
            effect.Revert();
        }
    }

    private bool _sandstormActive;
    private bool _sandstormWarned;
    private int _sandstormDamage;
    private int _sandstormStrikeCount;
    private int _sandstormNextTickMs;
    private int _lastBurnMs;
    private int _lastPoisonMs;

    private readonly Dictionary<string, long> _outPlayer = new();
    private readonly Dictionary<string, long> _outOpponent = new();
    private readonly List<TraceSample> _trace = new();
    private readonly List<CombatEvent> _events = new();
    private readonly List<InteractionEvent> _interactions = new();
    private readonly HashSet<(CardInstance Source, CardInstance? CardTarget,
                              Combatant? PlayerTarget, string Detail)> _seenAuraEdges = new();
    private readonly List<FrameSample> _frames = new();
    private readonly List<EffectExecutionSample> _effectExecutions = new();
    private readonly List<AbilityExecutionSample> _abilityExecutions = new();
    private readonly List<SpawnSample> _spawns = new();
    private readonly List<PoolAdjustmentSample> _poolAdjustments = new();
    private readonly List<CardStateCheckpointSample> _cardStateCheckpoints = new();
    /// <summary>Per card, the last checkpoint value of each CheckpointNames entry (null: not seen yet).</summary>
    private readonly Dictionary<CardInstance, int?[]> _lastCardCheckpointValues = new();
    private int[] _lastPools = Array.Empty<int>();
    private readonly List<SandstormStrike> _sandstormLog = new();
    private int _playerCrits;
    private int _opponentCrits;
    private int _tempoSpent;
    private int _tempoUnaffordable;
    private int _lastPlayerTempoMs, _lastOpponentTempoMs;
    private bool _playerRunsTempo;
    private bool _opponentRunsTempo;
    private long _nextUseId;
    private readonly List<ScheduledUse> _scheduledUses = new();

    public CombatEngine(RunContext run, CombatRules rules, int seed = 12345)
    {
        _run = run;
        _rules = rules;
        _player = run.Player;
        _opponent = run.Opponent;
        _random = new Random(seed);
        _run.SetRandom(_random);
    }

    public CombatResult Run()
    {
        AttachPlayerEffects();
        foreach (var card in AllCards()) card.CooldownProgressMs = 0;

        _playerRunsTempo = RunsTempo(_player);
        _opponentRunsTempo = RunsTempo(_opponent);
        // Opening Burn/Poison/Regen settle in server frame 0. A status applied
        // by an OnFightStarted ability therefore also participates in that
        // first periodic pass; later ticks stay on the global 500/1000ms clocks.
        _lastBurnMs = -_rules.BurnIntervalMs;
        _lastPoisonMs = -_rules.PoisonIntervalMs;

        _inFight = true;
        _player.AuraHealthMaxApplied = _opponent.AuraHealthMaxApplied = 0;
        _foldReusable = false;  // the first fight fold always runs, so Health takes the aura Max Health
        RebuildAuras();
        // Every live board starts the fight with full ammo, auras included (276 of 276
        // cards in the recordings). Cards load their printed AmmoMax when built, so an aura
        // adding ammo never filled: Cannonball's +1 left Throwing Knives with the printed two
        // shots, not the live three, and a day-5 monster ran dry before it could finish Jules.
        foreach (var card in AllCards())
            if (card.HasAmmoAttribute)
                card.Ammo = card.GetAttributeValue(ECardAttributeType.AmmoMax) ?? card.Ammo;
        InitializeCardCheckpointState();
        // "At the start of each fight" can be limited to monster fights (CombatType PVE): Silver
        // Stake triples its damage against monsters only, and live, in a PvP, it hit for its
        // printed 40-90; dispatched to every fight, it hit three times as hard.
        RunListeners(AllCards(), (ability, _) => ability.Trigger is TTriggerOnFightStarted started
                                                 && (started.CombatType is not { } type || type == _run.CombatType),
                     null, nameof(TTriggerOnFightStarted));

        for (_nowMs = 0; _nowMs < _rules.MaxCombatMs; _nowMs += _rules.FrameMs)
        {
            // Frame order follows the game: advance every cooldown on both sides,
            // queue whatever came due, settle the damage-over-time and sandstorm
            // clocks, run the queue in effect-priority order, and only then look
            // for deaths. Nothing between opening the queue and the death check
            // can cancel a use that already came due.
            // Enrage is settled before the auras are folded, because being
            // Enraged is what switches on the 10% cooldown aura the Base Rage
            // Effect card carries; folding first would run it a frame late.
            TickEnrage();
            ExpireTimedEffects();
            RebuildAuras();
            TickTempo();
            OpenFrame();
            TickDamageOverTime();
            TickSandstorm();
            ProcessDelayedReactions();

            // Flying and other state-changing effects can switch conditional
            // auras inside the frame. Server card updates expose the resulting
            // cooldown/stat change in that same frame, so fold once more before
            // taking the analysis checkpoint.
            RebuildAuras();
            SampleCardCheckpoints();
            SamplePools();
            if (_nowMs % 1000 == 0)
                _trace.Add(new TraceSample(_nowMs, Sample(_player, _outPlayer),
                                           Sample(_opponent, _outOpponent)));

            // Announced before the fight is called, so a revive can answer it.
            AnnounceDeaths();
            if (_player.IsDead || _opponent.IsDead) break;
        }

        // Both sides down at the frame end is a draw, not a win for whoever the
        // queue happened to serve first, unless the rules re-create the game,
        // which gives it to the player (see MutualKnockoutGoesToPlayer). A timeout
        // is a draw: neither board finished the other inside the clock.
        var (winner, reason) = (_player.IsDead, _opponent.IsDead) switch
        {
            (true, true) => (_rules.MutualKnockoutGoesToPlayer ? _player.Label : "draw", EEndReason.MutualKnockout),
            (true, false) => (_opponent.Label, EEndReason.PlayerDown),
            (false, true) => (_player.Label, EEndReason.OpponentDown),
            _ => ("draw", EEndReason.Timeout),
        };

        NotifyFightEnded(reason);

        return new CombatResult
        {
            Winner = winner,
            EndReason = reason,
            ElapsedMs = _nowMs,
            ReachedSandstorm = _sandstormActive,
            SandstormLog = _sandstormLog,
            PlayerCrits = _playerCrits,
            OpponentCrits = _opponentCrits,
            TempoSpent = _tempoSpent,
            TempoUnaffordable = _tempoUnaffordable,
            PlayerOutput = _outPlayer,
            OpponentOutput = _outOpponent,
            Trace = _trace,
            Events = _events,
            Interactions = _interactions,
            Frames = _frames,
            EffectExecutions = _effectExecutions,
            AbilityExecutions = _abilityExecutions,
            Spawns = _spawns,
            PoolAdjustments = _poolAdjustments,
            CardStateCheckpoints = _cardStateCheckpoints,
            Coverage = _coverage,
        };
    }

    /// <summary>The ledger is copied, not referenced: it keeps mutating after this.</summary>
    private static SideSample Sample(Combatant side, Dictionary<string, long> ledger)
        => new(side.Health, side.Shield, side.Burn, side.Poison, side.EffectiveRegen,
               new Dictionary<string, long>(ledger));

    /// <summary>
    /// Board cards plus skills. Skills carry no CooldownMax, so IsPassive is true
    /// for them and OpenFrame skips them on its own; they take part in the aura
    /// rebuild and in trigger dispatch, which is the whole of what a skill does.
    /// </summary>
    private IEnumerable<CardInstance> AllCards() => _rules.RunPhase
        ? CardsOf(_player).Concat(_player.StashInventory.Cards).Concat(CardsOf(_opponent))
        : CardsOf(_player).Concat(CardsOf(_opponent));

    internal bool RulesRunPhase => _rules.RunPhase;

    /// <summary>
    /// Run phase only: a "Tooltip Handling" aura onto a Custom counter is there for the card's text,
    /// not its logic. Lucky Clover rolls 1-100 into Custom_0 and upgrades shelf items on 7 or less
    /// (Bronze: 7 + 2 + 1 = the 10% its text gives through that aura); folded in, the aura adds
    /// those 10 to the roll and no roll is ever low enough. My inference from the data, not seen
    /// live; fights keep every aura, as the 333 recorded fights were matched with them.
    /// </summary>
    private bool DisplayOnly(TCardAura aura)
        => aura.InternalName?.Contains("Tooltip", StringComparison.OrdinalIgnoreCase) == true
           && (aura.Action is TAuraActionPlayerModifyAttribute
               || _rules.RunPhase && aura.Action is TAuraActionCardModifyAttribute { AttributeType: var type }
                                  && type.ToString().StartsWith("Custom_", StringComparison.Ordinal));

    // A "Tooltip Handling" aura onto a player attribute is the number its card's text shows, in fights too
    // (S20 pool, live at the fight's start): Shortened Rage's real aura takes 1000 off EnragedDurationMax and its
    // tooltip one would add 0.1% of it back, live 4000 on 393 of 393 boards with it alone (Extended Rage 6000 on
    // 224 of 224, Karst alone 2500 on 4 of 4); A to G Minor's "+Custom_0 Tempo" is the Note's ability's amount
    // (the skills have no ability; the Note socket effect gains the Tempo), live Tempo 0 at the start on 97 of 97
    // C Minor boards; Resistance Bands' +Custom_1 Max Health is not in a level-6 board's 1300. Farm To Table,
    // Healthy Hoarder and Hunter's Pack carry one beside their real Max Health aura.

    /// <summary>Run phase only: whether an ability or aura works where its card is (ActiveIn).</summary>
    private bool WorksHere(CardInstance card, EEffectActiveIn activeIn)
        => !_rules.RunPhase || (card.Section == EInventorySection.Stash
            ? activeIn != EEffectActiveIn.HandOnly
            : activeIn != EEffectActiveIn.StashOnly);

    /// <summary>Run phase: what the actions asked of the run (upgrades, spawns), in order.</summary>
    internal readonly List<RunRequest> RunRequests = new();

    /// <param name="Limit">A spawn whose count is one of its card's attributes: that attribute when the
    /// action ran. Treasure Map spawns Custom_2 skills after a fight and its next ability zeroes Custom_2
    /// in the same trigger, so read at write-back the count was always 0.</param>
    internal sealed record RunRequest(CardInstance Host, ITAction Action, List<CardInstance> Targets, int? Limit = null);

    /// <summary>
    /// Run phase: the part of what the actions did that lasts only the day or the hour. Combat
    /// timers are separate (_timedEffects); between fights the run removes day/hour effects:
    /// Punch Punch sold gives your weapons +10 to +80 Damage
    /// "for the rest of the day", Relax 10% Max Health for the day, Mystery Flavor an enchantment for
    /// the day, and Crypto's value is a new roll every hour. The engine applies these as it applies
    /// any change (CombatGains, the side's attributes, Reenchant) and lists them here as well, so the
    /// run simulator keeps them apart from the permanent ones (RunSimulator.WriteBack). Nothing is
    /// listed in a fight, so fights are untouched.
    /// </summary>
    internal readonly List<RunTemporary> RunTemporaries = new();

    /// <summary>
    /// A fight: what the actions did that the game keeps after it, the changes with no Duration (Memory
    /// Card "permanently gains" value each use, live 1 -> 4 over a fight; Dragon Tooth's Damage, Atlas's
    /// and Crystal Bonsai's value, Peacewrought's Regen when destroyed, Old Barrel's Income, Concealed
    /// Dagger's gold, Walter Cooler's Max Health). UntilEndOfCombat and TCombatDuration ones are the
    /// fight's, so are CombatOnly abilities' and whatever the fight's own "when a fight ends" abilities
    /// do (the run's FightEnded does that, once). Listed for both sides and all cards, as they happen;
    /// RunSimulator.Fight keeps the player's own. Same records as RunTemporaries, Until null.
    /// </summary>
    internal readonly List<RunTemporary> FightKept = new();

    internal abstract record RunTemporary(EDeterminantDurationType? Until);
    /// <summary>Delta went into the card's CombatGains for Attribute.</summary>
    internal sealed record TemporaryCardGain(CardInstance Card, ECardAttributeType Attribute, int Delta,
                                             EDeterminantDurationType? Until) : RunTemporary(Until);
    /// <summary>Delta went onto the side's Attribute (Max Health is the only one GameData times).</summary>
    internal sealed record TemporaryPlayerGain(Combatant Player, EPlayerAttributeType Attribute, int Delta,
                                               EDeterminantDurationType? Until) : RunTemporary(Until);
    /// <summary>The card was enchanted with After for a while, over Before.</summary>
    internal sealed record TemporaryEnchantment(CardInstance Card, EEnchantmentType? Before, EEnchantmentType? After,
                                                EDeterminantDurationType? Until) : RunTemporary(Until);

    /// <summary>A fight: whether what an action does now is kept after the fight (FightKept): no
    /// Duration, not a CombatOnly ability, not the fight's own end.</summary>
    internal bool KeptAfterFight(ITDuration? duration, CardInstance host, ITAction action)
        => !_rules.RunPhase && !_fightOver && duration is null && WorksInOf(host, action) != EEffectWorksIn.CombatOnly;

    /// <summary>Set when the fight is decided, before its "when a fight ends" abilities.</summary>
    private bool _fightOver;
    internal bool FightOver => _fightOver;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ITAction, System.Runtime.CompilerServices.StrongBox<EEffectWorksIn>> WorksInByAction = new();

    /// <summary>WorksIn of the ability an action belongs to (Anywhere when none of the card's own:
    /// a quest's completion effect).</summary>
    private static EEffectWorksIn WorksInOf(CardInstance host, ITAction action)
    {
        if (WorksInByAction.TryGetValue(action, out var known)) return known.Value;
        var worksIn = host.GetActiveAbilities().FirstOrDefault(a => Holds(a.Action, action))?.WorksIn ?? EEffectWorksIn.Anywhere;
        WorksInByAction.AddOrUpdate(action, new System.Runtime.CompilerServices.StrongBox<EEffectWorksIn>(worksIn));
        return worksIn;

        static bool Holds(ITAction? outer, ITAction wanted)
            => ReferenceEquals(outer, wanted) || (outer is TActionAnd and && and.Actions.Any(inner => Holds(inner, wanted)));
    }

    /// <summary>Run phase: the day or hour an action's Duration ends with, or null when what it does
    /// stays: no Duration, or UntilEndOfCombat / UntilEndOfEncounter. Those hang on out-of-combat
    /// triggers only on watchers of Health, Tempo, Rage, Poison, Burn and Shield, which nothing between
    /// fights moves, on CombatOnly abilities, which do not run here (Notify), and on Thieves Guild
    /// Discount's price cut on the opponent's hand, which is empty here (2854 recorded moments and
    /// 120 bot runs: none ran).</summary>
    internal EDeterminantDurationType? Lapsing(ITDuration? duration)
        => _rules.RunPhase && duration is TDeterminantDuration
            { DurationType: EDeterminantDurationType.UntilEndOfDay or EDeterminantDurationType.UntilEndOfHour } timed
            ? timed.DurationType : null;

    /// <summary>Run phase: what ran and what it reached, for `run-trigger` to set against the
    /// server's events (a fight hands these over in its CombatResult).</summary>
    internal IReadOnlyList<AbilityExecutionSample> AbilitiesRun => _abilityExecutions;
    internal IReadOnlyList<EffectExecutionSample> EffectsRun => _effectExecutions;
    internal Coverage RunCoverage => _coverage;

    /// <summary>
    /// Everything on one side that can hold an ability or an aura. Socket effects (Cooler,
    /// Stove, the Notes) come last, so every card that was here before keeps its place in
    /// the aura fold and the listener order; the Heated/Chilled they hand out are folded
    /// ahead of everything else anyway (see FoldStateAuras).
    /// </summary>
    private static IEnumerable<CardInstance> CardsOf(Combatant side)
        => side.BoardCards.Concat(side.Skills).Concat(side.Effects).Concat(side.SocketEffects);

    /// <summary>A side's cards that hear a trigger meant for it; between fights the player's
    /// stash too (Caviar and Ambergris in the stash still count days and purchases).</summary>
    private IEnumerable<CardInstance> AudienceCards(Combatant side)
        => _rules.RunPhase && ReferenceEquals(side, _player) ? CardsOf(side).Concat(side.StashInventory.Cards) : CardsOf(side);

    internal Combatant OwnerOf(CardInstance card)
        => _player.BoardCards.Contains(card) || _player.Skills.Contains(card)
           || _player.Effects.Contains(card) || _player.SocketEffects.Contains(card)
           || (_rules.RunPhase && _player.StashInventory.Cards.Contains(card))
            ? _player
            // A destroyed card that turned into others is in no inventory any more and keeps its owner.
            : card.Owner is Combatant owner && ReferenceEquals(owner, _player) && card.State == ECardState.Transformed ? _player
            : _opponent;

    internal Combatant EnemyOf(Combatant side)
        => ReferenceEquals(side, _player) ? _opponent : _player;

    // ---------------- auras ----------------

    /// <summary>
    /// Auras are not persistent state: they are recomputed from scratch each
    /// frame so a value derived from another live attribute (the "deal damage
    /// equal to this item ammo" pattern) tracks that attribute correctly.
    /// </summary>
    /// <summary>Folds the auras without running a frame, so a board's opening values can be read.</summary>
    internal void FoldAurasForInspection()
    {
        _foldReusable = false;  // an inspected board's cards are changed from outside, also in what no fold reads (Holds)
        RebuildAuras();
    }

    /// <summary>Inspection only (PoolGains): the auras a fold leaves out, as a snapshot that does not have them. Null in fights.</summary>
    internal Func<CardInstance, TCardAura, bool>? AuraFilter;

    /// <summary>Inspection only: the cards an aura writes an attribute on now, and which.</summary>
    internal IEnumerable<(CardInstance Card, ECardAttributeType Type)> AuraWrites(CardInstance source, TCardAura aura)
        => aura.Action is TAuraActionCardModifyAttribute modify
            ? modify.Target.GetTargets(Targeting(source)).OfType<CardInstance>().Select(c => (c, modify.AttributeType))
            : Enumerable.Empty<(CardInstance, ECardAttributeType)>();

    /// <summary>
    /// Set when an effect moves a card or hero attribute; the next effect in the frame folds
    /// the auras again first. Live, the server re-applies auras between the actions of a frame
    /// (its AppliedTo events sit among them): a Pygmalien's Landscraper gained value from
    /// Abacus and from itself, and Heirlooms, shielding later in the same frame, already got
    /// the bigger "+Shield equal to Landscraper's value" (83, not the 45 folded at frame start).
    /// </summary>
    private bool _aurasStale;

    private void RefreshAurasIfStale()
    {
        if (_aurasStale) RebuildAuras();
    }

    private void RebuildAuras()
    {
        _aurasStale = false;
        // A fold whose inputs and results are exactly as the last fold left them would only
        // write the same values again; in a fight most folds are such repeats.
        if (_foldReusable && FoldReusableHere)
        {
            _foldRecording = false;
            _foldDiffers = false;
            _foldAt = _foldRefAt = 0;
            WalkFoldState();
            if (!_foldDiffers && _foldAt == _foldValues.Count && _foldRefAt == _foldRefs.Count) return;
        }
        var draws = _run.RandomDraws;
        var published = _run.EventsPublished;
        var unsupported = _coverage.UnsupportedCalls;
        _foldReads.Clear();
        FoldReads.Current = _foldReads;
        try
        {
            FoldAuras();
        }
        finally
        {
            FoldReads.Current = null;
        }
        if (_inFight)
        {
            FollowAuraHealthMax(_player);
            FollowAuraHealthMax(_opponent);
        }
        // A fold that drew a random number, published an event or hit something unsupported
        // has an effect beyond the values it writes, so it is never skipped after.
        _foldReusable = FoldReusableHere && draws == _run.RandomDraws
                        && published == _run.EventsPublished && unsupported == _coverage.UnsupportedCalls;
        if (!_foldReusable) return;
        _foldValues.Clear();
        _foldRefs.Clear();
        _foldRecording = true;
        _foldDiffers = false;
        WalkFoldState();
        _foldRecording = false;
    }

    /// <summary>Set by Run: a fold there moves Health with the auras' Max Health; an inspection fold does not.</summary>
    private bool _inFight;

    /// <summary>
    /// Health goes up with what the auras add to Max Health, as it does with an action's (ApplyPlayerAttribute),
    /// and never stays above the Max Health. At the fight's first fold that is the whole aura: a board starts the
    /// fight at its full Max Health, auras included (live: Health equals HealthMax at the start on every S20 board,
    /// Large Appetites' +500 included). A side built from a snapshot (Health already the live full value) is only
    /// held at the maximum.
    /// </summary>
    private static void FollowAuraHealthMax(Combatant side)
    {
        var aura = side.AuraExtra.GetValueOrDefault(EPlayerAttributeType.HealthMax);
        var gained = aura - side.AuraHealthMaxApplied;
        side.AuraHealthMaxApplied = aura;
        if (gained > 0 && side.Health > 0) side.Health += gained;
        side.Health = Math.Min(side.EffectiveHealthMax, side.Health);
    }

    private void FoldAuras()
    {
        foreach (var card in AllCards())
        {
            card.AuraAttributes.Clear();
            card.ResetTagsToBase();
        }
        // The shelf is in no inventory, and an aura on it (a partner's discount) must not pile up.
        if (_run.State is { } state)
            foreach (var offered in state.GetCardsInSelectionSet().OfType<CardInstance>()) offered.AuraAttributes.Clear();
        _player.AuraExtra.Clear();
        _opponent.AuraExtra.Clear();

        // Auras on the heroes first, so a card aura that reads a hero attribute sees it whole.
        // Ring King Gauntlets deals Custom_0 x Income and itself gives +Custom_1 Income. Live
        // its DamageAmount is Custom_0 times the Income the snapshot shows, its own Income
        // included, in all 14 recorded fights (22 = 2 x 11, 6 = 1 x 6, 24 = 3 x 8). Folded in
        // card order, its damage aura ran before its Income aura and read 9 for 18.
        _deferredAuras.Clear();
        _stateAuras.Clear();
        _heroAuras.Clear();
        _heroMultiplyBase.Clear();
        foreach (var source in AllCards())
        {
            if (source.State == ECardState.Disabled) continue;
            foreach (var aura in source.GetActiveAuras())
            {
                if (!WorksHere(source, aura.ActiveIn) || DisplayOnly(aura)) continue;
                if (AuraFilter is { } keep && !keep(source, aura)) continue;
                if (WritesState(aura)) _stateAuras.Add((source, aura));
                else if (aura.Action is TAuraActionPlayerModifyAttribute) _heroAuras.Add((source, aura));
                else _deferredAuras.Add((source, aura));
            }
        }
        // Heated and Chilled before anything else, hero auras included: they are switches the
        // other auras read. A Stove makes the item on it Heated, and Baked Potato's "Heated:
        // cooldown -2 s", Piping Hot's crit and Dragonmelon's "Chilled: +Max Health" (a hero
        // aura) all key off that.
        FoldStateAuras();
        // Adds before multipliers, as on the cards: live, Karst (x0.5) with Shortened Rage (-1000) enrages for
        // (5000 - 1000) x 0.5 = 2000 (20 of 20 S20 boards with both in hand), not 5000 x 0.5 - 1000 in card order.
        for (var stage = 0; stage < 2; stage++)
            foreach (var (source, aura) in _heroAuras)
                if ((HeroMultiplies(aura) ? 1 : 0) == stage && PrerequisitesMet(aura.Prerequisites, source))
                    ApplyAura(source, aura);
        // Then the auras that set a card's Custom_* counters, before the auras that read them.
        // Runed Bracelet gives the weapon to its left +Custom_0 Damage and doubles Custom_0 while
        // Enraged, the doubling listed second: live, Karnok's Bladed Armor went from 40 to 60
        // the frame Karnok Enraged; folded in list order the doubling came too late to count.
        // Of the 47 such pairs on one card in the data, 34 list the reader first.
        //
        // In each group the multipliers come after everything added: Wallace (Shielded, "double
        // Shield") shields 148 live, which is (40 printed + 20 Rear Shielding + 14 Heavy Mettle)
        // x 2; doubling first, in card order, gave 114, and real-fight's correction of the
        // printed value swung around the doubling and settled on nothing.
        // Stage by stage in list order: the stable sort by FoldStage this replaces.
        for (var stage = 0; stage < 4; stage++)
            foreach (var (source, aura) in _deferredAuras)
                if (FoldStage(aura) == stage && PrerequisitesMet(aura.Prerequisites, source))
                    ApplyAura(source, aura);

        // A Flying card takes half Slow and half Freeze. No card in the data grants it; the
        // live server does: every one of the 431 take-offs in the recordings adds 50 to the
        // card's PercentSlowReduction and PercentFreezeReduction in that same frame, and every
        // one of the 429 landings takes it off again. It counts within the use that set the
        // card flying: Weather Machine flies Lightning Focuser and then slows and freezes it,
        // 500 each live where it slows and freezes for 1000.
        foreach (var card in AllCards())
        {
            if ((card.GetAttributeValue(ECardAttributeType.Flying) ?? 0) <= 0) continue;
            foreach (var reduction in FlyingReductions)
                card.AuraAttributes[reduction] = card.AuraAttributes.GetValueOrDefault(reduction) + 50;
        }
    }

    // ---- what a fold reads and writes, recorded after a fold and compared before the next ----

    private bool _foldReusable, _foldRecording, _foldDiffers;
    private int _foldAt, _foldRefAt;
    private readonly List<long> _foldValues = new();
    private readonly List<object?> _foldRefs = new();
    private readonly FoldReads _foldReads = new();

    /// <summary>Fights only, outside any trigger event (which targeting and values can read).</summary>
    private bool FoldReusableHere => !_rules.RunPhase && _event is null && _run.State is null;

    private void Put(long value)
    {
        if (_foldRecording) _foldValues.Add(value);
        else if (_foldAt < _foldValues.Count && _foldValues[_foldAt] == value) _foldAt++;
        else _foldDiffers = true;
    }

    private void PutRef(object? value)
    {
        if (_foldRecording) _foldRefs.Add(value);
        else if (_foldRefAt < _foldRefs.Count && ReferenceEquals(_foldRefs[_foldRefAt], value)) _foldRefAt++;
        else _foldDiffers = true;
    }

    private static long Key(int key, int value) => ((long)key << 32) | (uint)value;

    private void PutMap(Dictionary<ECardAttributeType, int> map)
    {
        Put(map.Count);
        foreach (var (key, value) in map) Put(Key((int)key, value));
    }

    private void PutMap(Dictionary<EPlayerAttributeType, int> map)
    {
        Put(map.Count);
        foreach (var (key, value) in map) Put(Key((int)key, value));
    }

    private void PutSet(HashSet<ECardTag> set)
    {
        Put(set.Count);
        foreach (var tag in set) Put((int)tag);
    }

    private void PutSet(HashSet<EHiddenTag> set)
    {
        Put(set.Count);
        foreach (var tag in set) Put((int)tag);
    }

    /// <summary>
    /// Everything the shipped targeting, prerequisite and value code can reach through the run,
    /// the heroes and their cards (attributes: only those the last fold read), plus the fold's
    /// own results (auras, live tags), in a fixed order.
    /// </summary>
    private void WalkFoldState()
    {
        PutRef(_run.Player);
        PutRef(_run.Opponent);
        Put(_run.Day);
        Put(_run.Hour);
        Put(_run.SandstormActive ? 1 : 0);
        WalkSide(_player);
        if (!_foldDiffers) WalkSide(_opponent);
        // Attributes by what the last fold read: their layers below the auras. A Hasted card
        // counts its Haste down every frame, which matters only to a fold that reads it.
        foreach (var (card, type) in _foldReads.Cards)
        {
            if (_foldDiffers) return;
            Put(card.BaseAttributes.TryGetValue(type, out var printed) ? printed : long.MinValue);
            Put(card.Deltas.TryGetValue(type, out var delta) ? delta : long.MinValue);
            Put(card.CombatGains.TryGetValue(type, out var gain) ? gain : long.MinValue);
            Put(card.Overrides.ContainsKey(type) ? 1 : 0);
            if (type == ECardAttributeType.Ammo) Put(card.HasAmmoAttribute ? card.Ammo : long.MinValue);
        }
        foreach (var (side, type) in _foldReads.Heroes)
        {
            if (_foldDiffers) return;
            Put(type switch
            {
                EPlayerAttributeType.Health => side.Health,
                EPlayerAttributeType.HealthMax => side.HealthMax,
                EPlayerAttributeType.Shield => side.Shield,
                EPlayerAttributeType.Burn => side.Burn,
                EPlayerAttributeType.Poison => side.Poison,
                EPlayerAttributeType.HealthRegen => side.Regen,
                EPlayerAttributeType.Tempo => side.Tempo,
                _ => side.Extra.TryGetValue(type, out var extra) ? extra : long.MinValue,
            });
        }
    }

    private void WalkSide(Combatant side)
    {
        PutRef(side);
        PutMap(side.AuraExtra);
        WalkInventory(side.HandInventory);
        WalkInventory(side.StashInventory);
        WalkInventory(side.SocketInventory);
        WalkCards(side.Skills);
        WalkCards(side.Effects);
    }

    private void WalkInventory(Inventory inventory)
    {
        var container = inventory.Container;
        Put(container.UnlockedSockets);
        PutRef(container.Sockets);
        foreach (var socketed in container.Sockets) PutRef(socketed);
        WalkCards(inventory.Cards);
    }

    private void WalkCards(List<CardInstance> cards)
    {
        Put(cards.Count);
        foreach (var card in cards)
        {
            if (_foldDiffers) return;
            PutRef(card);
            PutRef(card.Owner);
            Put((long)card.State);
            Put(card.Section is { } section ? (long)section : long.MinValue);
            Put(card.LeftSocketId is { } socket ? (long)socket : long.MinValue);
            Put(card.Enchantment is { } enchantment ? (long)enchantment : long.MinValue);
            PutMap(card.AuraAttributes);
            PutSet(card.BaseTags);
            PutSet(card.CombatTags);
            PutSet(card.Tags);
            PutSet(card.BaseHiddenTags);
            PutSet(card.CombatHiddenTags);
            PutSet(card.HiddenTags);
        }
    }

    private static readonly ECardAttributeType[] FlyingReductions =
        { ECardAttributeType.PercentSlowReduction, ECardAttributeType.PercentFreezeReduction };

    private readonly List<(CardInstance Source, TCardAura Aura)> _stateAuras = new();
    private readonly List<(CardInstance Source, TCardAura Aura)> _heroAuras = new();

    /// <summary>Auras that make a card Heated or Chilled (sockets, Grill, Refrigerator...).</summary>
    private static bool WritesState(TCardAura aura)
        => aura.Action is TAuraActionCardModifyAttribute
        {
            AttributeType: ECardAttributeType.Heated or ECardAttributeType.Chilled,
        };

    /// <summary>
    /// Folds the Heated/Chilled auras until the set whose prerequisites hold stops changing.
    /// They chain: a Cooler socket chills the Refrigerator on it, and the Refrigerator, only
    /// while Chilled itself, chills its neighbours. In one pass in card order the Refrigerator
    /// read its own Chilled before the socket (folded after the board) had set it. Each pass
    /// reads every gate against the previous pass's result, then rebuilds the two flags.
    /// </summary>
    private void FoldStateAuras()
    {
        if (_stateAuras.Count == 0) return;
        List<int>? previous = null;
        for (var pass = 0; pass < 8; pass++)
        {
            var active = new List<int>();
            for (var i = 0; i < _stateAuras.Count; i++)
                if (PrerequisitesMet(_stateAuras[i].Aura.Prerequisites, _stateAuras[i].Source))
                    active.Add(i);
            if (previous is not null)
            {
                if (active.SequenceEqual(previous)) return;
                foreach (var card in AllCards())
                {
                    card.AuraAttributes.Remove(ECardAttributeType.Heated);
                    card.AuraAttributes.Remove(ECardAttributeType.Chilled);
                }
            }
            foreach (var i in active) ApplyAura(_stateAuras[i].Source, _stateAuras[i].Aura);
            previous = active;
        }
    }

    private static bool WritesCustom(TCardAura aura)
        => aura.Action is TAuraActionCardModifyAttribute { AttributeType: var type }
           && type.ToString().StartsWith("Custom_", StringComparison.Ordinal);

    /// <summary>Custom_* counters first, then the rest; inside each, adds before multipliers.</summary>
    private static int FoldStage(TCardAura aura)
    {
        var multiplies = aura.Action is TAuraActionCardModifyAttribute
        {
            Operation: EAttributeModifierOperation.Multiply or EAttributeModifierOperation.AdditiveMultiply,
        };
        return (WritesCustom(aura) ? 0 : 2) + (multiplies ? 1 : 0);
    }

    private readonly List<(CardInstance Source, TCardAura Aura)> _deferredAuras = new();

    private readonly Dictionary<(Combatant, EPlayerAttributeType), int> _heroMultiplyBase = new();

    private static bool HeroMultiplies(TCardAura aura) => aura.Action is TAuraActionPlayerModifyAttribute
    {
        Operation: EAttributeModifierOperation.Multiply or EAttributeModifierOperation.AdditiveMultiply,
    };

    /// <summary>
    /// Replay snapshots are captured from the server's opening message after
    /// static auras have already been folded into displayed attributes. Replay
    /// audit rebuilds those cards from templates, so offset the first resolved
    /// aura layer once; subsequent frame rebuilds then land on the captured
    /// opening values instead of double-counting the same aura. CooldownMax in
    /// the same snapshot is also already the final cooldown after flat/percent
    /// reduction, so its unreduced input is reconstructed before the run.
    /// </summary>
    internal void CalibrateAuraResolvedOpeningSnapshot()
    {
        var cards = AllCards().ToList();
        // The captured CooldownMax sits on the card as its printed value; reading it
        // through GetAttributeValue would take the reduction off before it is solved.
        var cardTargets = cards.ToDictionary(card => card,
            card => card.KnownAttributes.ToDictionary(type => type,
                type => (type == ECardAttributeType.CooldownMax
                    ? card.PrintedCooldown : card.GetAttributeValue(type)) ?? 0));
        var playerTargets = _player.Extra.ToDictionary(pair => pair.Key, pair => pair.Value);
        var opponentTargets = _opponent.Extra.ToDictionary(pair => pair.Key, pair => pair.Value);
        // Max Health and regeneration too: the snapshot's carry the side's own player auras (Belt, Regenerative...).
        var (playerMax, playerRegen) = (_player.HealthMax, _player.Regen);
        var (opponentMax, opponentRegen) = (_opponent.HealthMax, _opponent.Regen);

        AttachPlayerEffects();

        // Solve B + Aura(B) = captured opening value. One subtraction only works
        // for constant auras. Restorative/Shielded enchantments reference Damage,
        // while Damage itself may be aura-derived, so evaluating Aura(snapshot)
        // and subtracting it can turn a 4,768 shield into 18. Integer fixed-point
        // correction converges in a handful of passes for the shipped dependency
        // chains and preserves the exact authoritative opening snapshot.
        for (var pass = 0; pass < 16; pass++)
        {
            RebuildAuras();
            var moved = false;
            foreach (var (card, targets) in cardTargets)
                foreach (var (type, wanted) in targets)
                {
                    // No aura in the data moves CooldownMax; it is solved below.
                    if (type == ECardAttributeType.CooldownMax) continue;
                    var current = card.GetAttributeValue(type) ?? 0;
                    var correction = wanted - current;
                    if (correction == 0) continue;
                    card.Nudge(type, correction);
                    moved = true;
                }
            moved |= CorrectPlayerSnapshot(_player, playerTargets);
            moved |= CorrectPlayerSnapshot(_opponent, opponentTargets);
            moved |= _player.MoveBasesToward(playerMax, playerRegen);
            moved |= _opponent.MoveBasesToward(opponentMax, opponentRegen);
            if (!moved) break;
        }

        // EffectiveCooldown applies flat and percent modifiers at runtime. The
        // opening replay snapshot stores the result of that calculation, not its
        // raw input. Feeding the snapshot value back through EffectiveCooldown
        // applied reductions twice (Eternal Torch: 2,224ms -> 50ms), producing a
        // use every frame. Iteratively recover a raw CooldownMax whose runtime
        // result is the captured value; this also restores Hydraulic Press from
        // 14.44s to the captured 15.199s after its 5% reduction.
        foreach (var (card, targets) in cardTargets)
        {
            if (!targets.TryGetValue(ECardAttributeType.CooldownMax,
                                     out var resolvedCooldown)
                || resolvedCooldown <= 0) continue;
            for (var pass = 0; pass < 16; pass++)
            {
                var actual = EffectiveCooldown(card, _rules.FrameMs);
                var correction = resolvedCooldown - actual;
                if (correction == 0) break;
                card.Nudge(ECardAttributeType.CooldownMax, correction);
            }
        }

        foreach (var card in AllCards()) card.AuraAttributes.Clear();
        _player.AuraExtra.Clear();
        _opponent.AuraExtra.Clear();
    }

    private static bool CorrectPlayerSnapshot(
        Combatant side, Dictionary<EPlayerAttributeType, int> targets)
    {
        var moved = false;
        foreach (var (type, wanted) in targets)
        {
            var current = side.GetAttributeValue(type) ?? 0;
            var correction = wanted - current;
            if (correction == 0) continue;
            side.Extra[type] = side.Extra.GetValueOrDefault(type) + correction;
            moved = true;
        }
        return moved;
    }

    private void ApplyAura(CardInstance source, TCardAura aura)
    {
        switch (aura.Action)
        {
            case TAuraActionCardModifyAttribute modify:
            {
                List<ICard> targets;
                try
                {
                    targets = modify.Target.GetTargets(Targeting(source));
                }
                catch (Exception)
                {
                    _coverage.Unsupported("auraTarget:" + modify.Target.GetType().Name, source.Name);
                    break;
                }

                var perTarget = TargetCardRead(modify.Value);
                foreach (var target in targets.OfType<CardInstance>())
                {
                    if (!target.Holds(modify.AttributeType)) continue;
                    var current = target.GetAttributeValue(modify.AttributeType) ?? 0;
                    var delta = ModifierDelta(modify.Operation, current, perTarget is null
                                                  ? ResolveValue(modify.Value, source)
                                                  : ResolveForTarget(perTarget, source, target));
                    target.AuraAttributes[modify.AttributeType] =
                        target.AuraAttributes.GetValueOrDefault(modify.AttributeType) + delta;
                    if (delta != 0 && _seenAuraEdges.Add((source, target, null,
                                                         modify.AttributeType.ToString())))
                        RecordCardInteraction("aura", source, target, delta,
                                              modify.AttributeType.ToString());
                }
                _coverage.Executed("aura:ModifyAttribute");
                break;
            }
            case TAuraActionPlayerModifyAttribute playerModify:
            {
                HashSet<IPlayer> targets;
                try
                {
                    targets = playerModify.Target.GetTargets(Targeting(source));
                }
                catch (Exception)
                {
                    _coverage.Unsupported("auraTarget:" + playerModify.Target.GetType().Name, source.Name);
                    break;
                }

                var value = ResolveValue(playerModify.Value, source);
                foreach (var combatant in targets.OfType<Combatant>())
                {
                    var current = combatant.GetAttributeValue(playerModify.AttributeType) ?? 0;
                    // Additive multipliers add up on one base (what the adds left), not on each other: Belt's 40% and
                    // Growth Spurt's 10% are +50%, as their operation's name says. The base is taken at the first multiplier.
                    if (HeroMultiplies(aura) && !_heroMultiplyBase.TryAdd((combatant, playerModify.AttributeType), current)
                        && playerModify.Operation == EAttributeModifierOperation.AdditiveMultiply)
                        current = _heroMultiplyBase[(combatant, playerModify.AttributeType)];
                    var delta = ModifierDelta(playerModify.Operation, current, value);
                    combatant.AuraExtra[playerModify.AttributeType] =
                        combatant.AuraExtra.GetValueOrDefault(playerModify.AttributeType) + delta;
                    if (delta != 0 && _seenAuraEdges.Add((source, null, combatant,
                                                         playerModify.AttributeType.ToString())))
                        RecordPlayerInteraction("aura", source, combatant, delta,
                                                playerModify.AttributeType.ToString());
                }
                _coverage.Executed("aura:PlayerModifyAttribute");
                break;
            }

            case TAuraActionCardAddTagsList addTags:
                foreach (var target in ResolveCardTargets(addTags.Target, source)
                             .OfType<CardInstance>())
                    foreach (var tag in addTags.Tags)
                    {
                        target.Tags.Add(tag);
                        var detail = "tag:" + tag;
                        if (_seenAuraEdges.Add((source, target, null, detail)))
                            RecordCardInteraction("aura-tag", source, target, 1, detail);
                    }
                _coverage.Executed("aura:AddTagsList");
                break;

            case TAuraActionCardAddTagsBySource addFromSource:
            {
                // Copies the tag set of one card onto another, e.g. "this counts
                // as a copy of the item to the left".
                var donors = ResolveCardTargets(addFromSource.Source, source)
                    .OfType<CardInstance>().ToList();
                foreach (var target in ResolveCardTargets(addFromSource.Target, source)
                             .OfType<CardInstance>())
                    foreach (var donor in donors)
                    {
                        // Types only: live, Hunter's Sled, Cargo Shorts and Cauldron have every type of the board and
                        // none of its hidden tags (S20 pool: 0 of their copies carry one the card does not print).
                        foreach (var tag in donor.BaseTags) target.Tags.Add(tag);
                        var detail = "tags-from:" + donor.Name;
                        if (_seenAuraEdges.Add((source, target, null, detail)))
                            RecordCardInteraction("aura-tag", source, target, 1, detail);
                    }
                _coverage.Executed("aura:AddTagsBySource");
                break;
            }

            default:
                _coverage.Unsupported("aura:" + aura.Action.GetType().Name, source.Name);
                break;
        }
    }

    // ---------------- cards ----------------

    /// <summary>
    /// One ability waiting to resolve inside the current frame. UseId keeps the
    /// abilities belonging to one multicast shot together for its one
    /// OnItemUsed notification.
    /// </summary>
    private readonly record struct QueuedEffect(CardInstance Host, TCardAbility Ability,
                                                long UseId, bool IsCrit = false);

    /// <summary>
    /// One shot of an activation. The official CombatSim replays consistently
    /// place the first shot one frame after the cooldown resets and later
    /// multicast shots five frames (250ms) apart.
    /// </summary>
    private readonly record struct ScheduledUse(CardInstance Host, int DueMs, long UseId, bool First = false);

    private readonly record struct DelayedReaction(CardInstance Host, TCardAbility Ability,
                                                   CardInstance? TriggerSource,
                                                   string? TriggerKind,
                                                   ITriggerEvent? Event,
                                                   long UseId = 0,
                                                   bool IsCrit = false);

    private sealed class PendingUse(CardInstance host, int remainingEffects)
    {
        public CardInstance Host { get; } = host;
        public int RemainingEffects = remainingEffects;
        public bool Announced;
    }

    private sealed class ReactionLane(CardInstance host, TCardAbility ability)
    {
        public CardInstance Host { get; } = host;
        public TCardAbility Ability { get; } = ability;
        public Queue<DelayedReaction> Pending { get; } = new();
        public int NextReadyMs;
    }

    private readonly List<ReactionLane> _reactionLanes = new();
    private readonly List<DelayedReaction> _reactionsToAddNextFrame = new();
    private readonly HashSet<long> _beforeUseQueued = new();
    private readonly Dictionary<long, PendingUse> _pendingUses = new();

    /// <summary>
    /// Opens the frame: advances every card's clock on BOTH sides first, then
    /// locks in whatever came due. The split is the whole point. Firing inline
    /// while iterating meant a lethal strike from an early slot ended the frame
    /// before a card in a later slot had even had its cooldown advanced, which
    /// handed the fight to whichever side was iterated first.
    /// </summary>
    private void OpenFrame()
    {
        var ready = new List<CardInstance>();
        _frozenThisFrame.Clear();
        foreach (var card in AllCards().ToList())
        {
            if (card.State != ECardState.Alive) continue;
            if (card.IsPassive) continue;

            // Haste and Slow are spent before they act: the frame that takes the last
            // 50ms off runs at normal speed, so a second of Haste is 19 fast frames,
            // not 20. Every recorded live fight shows it (369 Haste and 536 Slow
            // endings advance the cooldown by a plain 50ms, and with the other one
            // still running, by its rate alone). They also run down while the card
            // is Frozen (241 of 241 frozen frames). Freeze itself holds through its
            // last frame (57 of 57).
            var haste = Spend(card, ECardAttributeType.Haste);
            var slow = Spend(card, ECardAttributeType.Slow);
            // Frozen this frame, even if this frame took the last of it.
            if (Spend(card, ECardAttributeType.Freeze) >= 0)
            {
                _frozenThisFrame.Add(card);
                continue;
            }

            var cooldownMax = EffectiveCooldown(card, _rules.FrameMs);
            var rate = _rules.FrameMs;
            if (haste > 0) rate *= 2;
            if (slow > 0) rate /= 2;
            // Haste and Slow together run at the plain rate, and the cap only bites
            // on what is left of the speed-up (1-second items: 54 of 54 frames at 50).
            if (rate > _rules.FrameMs)
                rate = Math.Max(_rules.FrameMs,
                    Math.Min(rate, _rules.FrameMs * cooldownMax / _rules.MinHastedCycleMs));

            card.CooldownProgressMs += rate;
            if (cooldownMax <= 0 || card.CooldownProgressMs < cooldownMax) continue;

            // Crossing the ready boundary resets to a full cooldown; overshoot
            // from a 50ms step is discarded. The server snapshot therefore goes
            // 24 -> 2224 rather than carrying 26ms forward as 24 -> 2198.
            card.CooldownProgressMs = 0;
            ready.Add(card);
        }

        // Cards that come due together are booked opponent's board first, each side left to
        // right. Live, in all 212 frames where items on both boards were used for the first
        // time together, the opponent's acted first, by socket. A use opens its abilities'
        // lanes, and lanes run in the order they were opened, so this is also the order those
        // items act in for the rest of the fight (412 of 413 later frames). The engine used to
        // book the player first: a day-7 monster's heals then came after Silver Stake's hit
        // instead of being wasted at full Health before it.
        foreach (var card in ready.OrderBy(card => ReferenceEquals(OwnerOf(card), _player) ? 1 : 0)
                                  .ThenBy(card => card.LeftSocketId is { } socket ? (int)socket : 99))
            ScheduleUse(card);
        PrepareNextFrameUses();

        var due = _scheduledUses.Where(use => use.DueMs <= _nowMs)
                                .OrderBy(use => use.DueMs)
                                .ThenBy(use => use.UseId)
                                .ToList();
        foreach (var use in due)
        {
            _scheduledUses.Remove(use);
            _beforeUseQueued.Remove(use.UseId);
            BeginUse(use);
        }
    }

    private readonly HashSet<CardInstance> _frozenThisFrame = new();

    /// <summary>
    /// A charge that fills the cooldown uses the card in that frame, the way the frame's own
    /// step does: the cooldown resets at once and the shot follows on the next frame. Live,
    /// 865 charges filled a cooldown and every one reset it in the frame of the charge; 839
    /// of those shots show their effects on the next frame, as a cooldown run out does. The
    /// engine held the full bar until the next frame's step, and the item fired a frame late
    /// (Bushel and Pearl in 230809#8). A frozen card takes the charge and waits: live, 4
    /// charges took a frozen card to 0, and it reset in the frame after its Freeze ran out.
    /// </summary>
    internal void ChargeFilled(CardInstance card)
    {
        if (card.State != ECardState.Alive || card.IsPassive || _frozenThisFrame.Contains(card)) return;
        card.CooldownProgressMs = 0;
        ScheduleUse(card);
        PrepareNextFrameUses();
    }

    /// <summary>What OpenFrame does for every use due on the next frame, also run for one a charge booked.</summary>
    private void PrepareNextFrameUses()
    {
        // A before-use listener is itself an effect. Queue it one frame before
        // the shot so the official one-frame enqueue delay lets it resolve in
        // the same CombatSim frame as that shot.
        foreach (var use in _scheduledUses
                     .Where(use => use.DueMs == _nowMs + _rules.FrameMs)
                     .OrderBy(use => use.UseId))
        {
            if (!_beforeUseQueued.Add(use.UseId)) continue;
            Notify<TTriggerOnBeforeItemUsed>(new TriggerScope
            {
                SubjectCard = use.Host,
                SourceCard = use.Host,
                Audience = OwnerOf(use.Host),
            });
        }

        // A shot's Immediate abilities do not wait for the next frame: they run in the
        // frame before the shot, the one in which the cooldown came due, and the rest of
        // the shot follows on the next frame as usual. Live, all 20 Immediate on-use
        // abilities in the recordings ran on the frame of the cooldown reset (Ticket
        // Terra's Tempo, Angle Grinder Drone, Bubble Gum) and all 4674 others a frame
        // later; Ticket Terra's Tempo landing first is what gave a Hero8's Arcade Machine,
        // which takes Multicast from Tempo gained, its second shot on the first use. Only
        // single shots were seen; a later multicast shot is taken the same way, one frame
        // before it. The crit roll and the gates move forward with them, for those cards only.
        foreach (var use in _scheduledUses
                     .Where(use => use.DueMs == _nowMs + _rules.FrameMs)
                     .OrderBy(use => use.UseId)
                     .ToList())
            OpenImmediate(use);
    }

    /// <summary>Shots whose Immediate abilities already ran: the crit and the gated rest.</summary>
    private readonly Dictionary<long, (bool IsCrit, List<TCardAbility> Remaining)> _openedUses = new();

    private void OpenImmediate(ScheduledUse use)
    {
        var card = use.Host;
        if (card.State != ECardState.Alive || _openedUses.ContainsKey(use.UseId)) return;
        var onUse = card.GetActiveAbilities().Where(ability => ability.Trigger is TTriggerOnCardFired).ToList();
        if (!onUse.Any(ability => ability.Priority == EEffectPriority.Immediate)) return;
        var isCrit = RollCrit(card);
        var gated = onUse.Where(ability => PrerequisitesMet(ability.Prerequisites, card)).ToList();
        _openedUses[use.UseId] = (isCrit, gated.Where(a => a.Priority != EEffectPriority.Immediate).ToList());
        foreach (var ability in gated.Where(a => a.Priority == EEffectPriority.Immediate))
        {
            RecordAbilityExecution(card, ability);
            Execute(ability.Action, card, isCrit, use.UseId);
        }
    }

    /// <summary>
    /// Takes one frame off a timed card status and returns what is left, or -1 when
    /// the card had none this frame. A status running out sets off its attribute change.
    /// </summary>
    private int Spend(CardInstance card, ECardAttributeType type)
    {
        var value = card.GetAttributeValue(type) ?? 0;
        if (value <= 0) return -1;
        var left = Math.Max(0, value - _rules.FrameMs);
        card.CombatGains[type] = left;
        if (left == 0) CardAttributeMoved(card, type, value, 0, null);
        return left;
    }

    /// <summary>
    /// The cooldown a card actually runs on: the game's CooldownMax, which already
    /// has flat and percent reduction taken off (CardInstance.GetAttributeValue).
    /// Floored at one frame so no card can reach a zero-length cooldown and fire
    /// forever.
    /// </summary>
    public static int EffectiveCooldown(CardInstance card, int frameMs)
    {
        if ((card.PrintedCooldown ?? 0) <= 0) return 0;
        return Math.Max(frameMs, card.GetAttributeValue(ECardAttributeType.CooldownMax) ?? 0);
    }

    /// <summary>
    /// Spends the use. Ammo is paid here, at lock-in, so a use that came due is
    /// paid for even if its owner dies before the queue drains. Prerequisites are
    /// evaluated here too, at queue time rather than at execution: the gate is
    /// locked in along with the use. Gatling Gun is the proof. Its "first time you
    /// use this" ability is gated on Custom_2 == 0 at priority High, while the
    /// ability that SETS Custom_2 sits at priority Immediate -- so if the gate were
    /// read at execution time the flag would already be 1 and the halving could
    /// never fire on any use, which is not how the card behaves in the game.
    /// </summary>
    /// <summary>
    /// Sort key for the effect queue: Highest, High, Medium, Low, Lowest, and then
    /// Immediate LAST.
    ///
    /// Immediate reading as "last" is not what the name suggests, so here is why.
    /// 403 of the 461 Immediate abilities in the database write a Custom_* counter
    /// and carry no tooltip -- they are bookkeeping, not player-facing effects, and
    /// the gates that read those counters sit on higher bands. Gatling Gun is the
    /// clean case: "the first time you use this, this item's Cooldown is halved" is
    /// gated on Custom_2 == 0 at High, while the ability that increments Custom_2
    /// is Immediate. Run Immediate first and the flag is already 1 when the gate is
    /// read, so the halving can never fire on any use. Run it last and the card does
    /// exactly what its tooltip says, once.
    /// </summary>
    private static int Rank(EEffectPriority priority)
        => priority == EEffectPriority.Immediate ? int.MaxValue : -(int)priority;

    private void ScheduleUse(CardInstance card)
    {
        // Counted after the ammo check, not before: an out-of-ammo card comes due
        // every cooldown but does not use, and counting those made the board dump
        // report fired=120 for a 2-ammo item.
        int? shots = null;
        if (card.HasAmmoAttribute)
        {
            if (card.Ammo <= 0) return;
            // A card whose Multicast is its own Ammo fires the count it shows before this use
            // spends any: Shuriken ("Multicast equal to its current Ammo", and at Immediate
            // "when you use this, spend all its Ammo") and Dive Weights ("+Multicast equal to
            // its Ammo"). Read on the next frame like the rest (BookFollowUps), Shuriken always
            // fired once, so its Multicast line never did anything, and Dive Weights one shot
            // short. No recording has either card; reference fires them this way too (Bronze
            // Shuriken, 3 Ammo: 3 shots, 45 damage).
            if (MulticastIsAmmo(card))
                shots = Math.Max(1, card.GetAttributeValue(ECardAttributeType.Multicast) ?? 1);
            card.Ammo--;
            CardAttributeMoved(card, ECardAttributeType.Ammo, card.Ammo + 1, card.Ammo, card);
        }

        // The first shot is booked now and the rest when it starts (BeginUse): the number of
        // shots is read then, not here. A Hero8's Arcade Machine went to Multicast 2 on the
        // frame its cooldown came due, from the Tempo Ticket Terra gave in that frame, and
        // that use fired twice live; read here, it fired once.
        _scheduledUses.Add(new ScheduledUse(card, _nowMs + _rules.FrameMs, ++_nextUseId, First: true));
        if (shots is { } count) _shotCounts[_nextUseId] = count;
    }

    /// <summary>Shot counts read before the use paid its Ammo (ScheduleUse).</summary>
    private readonly Dictionary<long, int> _shotCounts = new();

    private static bool MulticastIsAmmo(CardInstance card) =>
        card.GetActiveAuras().Any(aura => aura.Action is TAuraActionCardModifyAttribute
        {
            AttributeType: ECardAttributeType.Multicast, Target: TTargetCardSelf,
            Value: TReferenceValueCardAttribute { AttributeType: ECardAttributeType.Ammo, Target: TTargetCardSelf },
        });

    private void BookFollowUps(ScheduledUse first)
    {
        var card = first.Host;
        if (!_shotCounts.Remove(first.UseId, out var multicast))
            multicast = Math.Max(1, card.GetAttributeValue(ECardAttributeType.Multicast) ?? 1);
        // One activation, however many casts: "use" (and the server's UseCount) counts each
        // cast, reference UsageCount counts this.
        Record("activate", OwnerOf(card), multicast, card.Name, card);
        for (var cast = 1; cast < multicast; cast++)
            _scheduledUses.Add(new ScheduledUse(
                card, first.DueMs + cast * _rules.MulticastDelayMs, ++_nextUseId));
    }

    private void BeginUse(ScheduledUse use)
    {
        var card = use.Host;
        if (use.First) BookFollowUps(use);
        // Active and triggered abilities share the same official per-ability
        // throttle lane. A later cooldown completion must not jump ahead of
        // copies of this ability that are already waiting in that lane.
        // Gated as the use locks in, before any of its abilities has run, so Gatling
        // Gun's "first time" gate is read before the Immediate ability that closes
        // it. The gate went missing when uses moved onto the ability lanes; Boom Boom
        // Bot shows it live: "if this is Flying, destroy this" passes on the first use,
        // which only starts it Flying, and blows on the second with 440-480 damage
        // built up from Burn. Ungated, it blew on the first for 120. A shot with
        // Immediate abilities was gated and rolled a frame earlier (OpenImmediate).
        bool isCrit;
        List<TCardAbility> abilities;
        if (_openedUses.Remove(use.UseId, out var opened))
            (isCrit, abilities) = opened;
        else
        {
            isCrit = RollCrit(card);
            abilities = card.GetActiveAbilities()
                .Where(ability => ability.Trigger is TTriggerOnCardFired
                                  && PrerequisitesMet(ability.Prerequisites, card))
                .ToList();
        }
        if (abilities.Count == 0)
        {
            AnnounceUse(card);
            DispatchItemUsed(card);
            return;
        }

        _pendingUses[use.UseId] = new PendingUse(card, abilities.Count);
        foreach (var ability in abilities)
            EnqueueReaction(new DelayedReaction(card, ability, card,
                nameof(TTriggerOnCardFired), null, use.UseId, isCrit), nextFrame: false);
    }

    private void AnnounceUse(CardInstance card)
    {
        card.FireCount++;
        Record("use", OwnerOf(card), 0, card.Name, card);
    }

    private int _forceUseDepth;

    /// <summary>
    /// Fires a card outside its cooldown. Two cards can force-use each other, so
    /// the recursion is capped rather than left to blow the stack.
    /// </summary>
    internal void ForceUse(CardInstance card)
    {
        if (_forceUseDepth >= 8) { _coverage.Unsupported("forceUse:depthLimit", card.Name); return; }
        _forceUseDepth++;
        try { FireCard(card); }
        finally { _forceUseDepth--; }
    }

    /// <summary>
    /// A use raised from inside the frame rather than by a cooldown. It resolves
    /// immediately as its own one-card batch: the effect that raised it is already
    /// executing, so it cannot be made to wait for a queue that is already draining.
    /// </summary>
    private void FireCard(CardInstance card)
    {
        ScheduleUse(card);
    }

    // ---------------- damage over time ----------------

    /// <summary>
    /// Burn runs on its own half-second clock. Poison and regeneration share a
    /// one-second clock but remain separate server adjustments: poison lands
    /// first, then regeneration restores health. Neither consumes the other's
    /// persistent stacks.
    /// </summary>
    private void TickDamageOverTime()
    {
        if (_nowMs - _lastBurnMs >= _rules.BurnIntervalMs)
        {
            _lastBurnMs = _nowMs;
            foreach (var side in new[] { _player, _opponent })
            {
                if (side.Burn <= 0) continue;
                // Shield takes half the tick, rounded down (a 29-stack tick deals 14). When
                // that half is more than the shield holds, the shield is spent and the stacks
                // it did not cover land on Health in full: 18 Burn on 4 Shield is 4 Shield and
                // 10 Health. Halving the whole tick dealt 4 and 5. All 535 live ticks on a
                // shield fit this, the 52 that broke through included.
                var amount = side.Burn;
                if (_rules.ShieldHalvesBurn && side.Shield > 0)
                    amount = side.Burn / 2 <= side.Shield ? side.Burn / 2 : side.Burn - side.Shield;
                // A tick that halves to nothing (1 Burn on a Shield) does not decay either: the
                // stack stays until the shield is gone (213 of 213 live ticks; 49 of 49 without
                // a shield decayed).
                if (amount <= 0) continue;
                DealDamage(side, amount, "burn", EnemyOf(side));
                side.Burn = Math.Max(0, side.Burn - _rules.BurnDecayFor(side.Burn));
            }
        }

        if (_nowMs - _lastPoisonMs < _rules.PoisonIntervalMs) return;
        _lastPoisonMs = _nowMs;
        foreach (var side in new[] { _player, _opponent })
        {
            // Poison bypasses shield and is emitted independently even when
            // regeneration in the same frame offsets some or all of the loss.
            if (side.Poison > 0)
                ApplyUnblockable(side, side.Poison, "poison", EnemyOf(side));
            // Regeneration is not a heal: it does not cleanse burn or poison.
            if (side.EffectiveRegen > 0)
                Heal(side, side.EffectiveRegen, "regen", cleanses: false);
        }
    }

    /// <summary>
    /// Three attack-speed steps and two damage steps, reconstructed frame by frame
    /// from live footage (see xiaoheihe/sandstorm_mechanism_audit_2026-08-20.md).
    ///
    /// The update order below is load-bearing: the strike resolves with the
    /// CURRENT damage, then the counter advances, then period and damage are
    /// recomputed for the NEXT strike. That is what makes strike 10 still deal 1
    /// and strike 11 deal 3, and what puts the 4-frame step after strike 5 rather
    /// than before it.
    /// </summary>
    private void TickSandstorm()
    {
        if (!_sandstormWarned && _nowMs >= _rules.SandstormWarningMs)
        {
            _sandstormWarned = true;
            _run.SandstormWarned = true;
        }

        if (!_sandstormActive)
        {
            if (!_sandstormForced && _nowMs < _rules.SandstormDamageStartMs) return;
            _sandstormActive = true;
            _run.SandstormActive = true;
            _sandstormDamage = _rules.SandstormBaseDamage;
            _sandstormStrikeCount = 0;
            _sandstormNextTickMs = _nowMs;
            Dispatch<TTriggerOnSandstorm>(null);
        }

        if (_nowMs < _sandstormNextTickMs) return;

        // Sandstorm goes through the normal damage path so shields still absorb.
        DealDamage(_player, _sandstormDamage, "sandstorm", null);
        DealDamage(_opponent, _sandstormDamage, "sandstorm", null);

        _sandstormStrikeCount++;
        _sandstormLog.Add(new SandstormStrike(_nowMs, _sandstormStrikeCount, _sandstormDamage,
                                              _player.Health, _opponent.Health));
        var completedSteps = _sandstormStrikeCount / _rules.SandstormTickStepHits;
        var frames = Math.Max(_rules.SandstormTickFrameFloor,
            _rules.SandstormBaseTickFrames
            - completedSteps * _rules.SandstormTickFrameDecrement);
        _sandstormNextTickMs = _nowMs + frames * _rules.FrameMs;
        if (_sandstormStrikeCount >= _rules.SandstormFlatDamageHits)
            _sandstormDamage += _rules.SandstormDamageScalar;
    }

    /// <summary>
    /// Brings the sandstorm forward of its 30-second clock. Two cards do this,
    /// and both of them win by outlasting rather than by out-damaging.
    /// </summary>
    internal void BeginSandstormNow() => _sandstormForced = true;

    private bool _sandstormForced;

    // ---------------- primitives ----------------

    private Dictionary<string, long> Ledger(Combatant dealer)
        => ReferenceEquals(dealer, _player) ? _outPlayer : _outOpponent;

    private int SideIndex(Combatant side) => ReferenceEquals(side, _player) ? 0 : 1;

    private InteractionEndpoint Endpoint(CardInstance card)
    {
        var owner = OwnerOf(card);
        var side = SideIndex(owner);
        if (owner.BoardCards.Contains(card))
            return new InteractionEndpoint(side,
                card.LeftSocketId is { } socket ? (int)socket : -1, "item", card.Name);

        var skill = owner.Skills.IndexOf(card);
        if (skill >= 0)
            return new InteractionEndpoint(side, 100 + skill, "skill", card.Name);

        // A socket effect by its socket, 300 up: one can share a socket with an item.
        if (owner.SocketEffects.Contains(card))
            return new InteractionEndpoint(side,
                300 + (card.LeftSocketId is { } at ? (int)at : 0), "socket", card.Name);

        // Run phase: a stash card by its stash socket, 400 up.
        if (_rules.RunPhase && owner.StashInventory.Cards.Contains(card))
            return new InteractionEndpoint(side,
                400 + (card.LeftSocketId is { } stashed ? (int)stashed : 0), "stash", card.Name);

        var effect = owner.Effects.IndexOf(card);
        return new InteractionEndpoint(side, 200 + Math.Max(0, effect), "effect", card.Name);
    }

    private InteractionEndpoint Endpoint(Combatant side, string pool)
        => new(SideIndex(side), -1, "pool", pool);

    private string EndpointKey(CardInstance card)
    {
        var endpoint = Endpoint(card);
        return $"{endpoint.Side}/{endpoint.Kind}/{endpoint.Slot}";
    }

    private string EndpointKey(Combatant side)
        => ReferenceEquals(side, _player) ? "player" : "opponent";

    internal void RecordEffectExecution(string action, CardInstance source,
                                        CardInstance target)
        => _effectExecutions.Add(new EffectExecutionSample(
            _nowMs / _rules.FrameMs, EndpointKey(source), action, EndpointKey(target)));

    internal void RecordEffectExecution(string action, CardInstance source,
                                        Combatant target)
        => _effectExecutions.Add(new EffectExecutionSample(
            _nowMs / _rules.FrameMs, EndpointKey(source), action, EndpointKey(target)));

    internal void RecordCardInteraction(string kind, CardInstance source,
                                        CardInstance target, int amount, string detail)
        => _interactions.Add(new InteractionEvent(_nowMs, kind, Endpoint(source),
                                                  Endpoint(target), amount, detail));

    internal void RecordPlayerInteraction(string kind, CardInstance source,
                                          Combatant target, int amount, string detail)
        => _interactions.Add(new InteractionEvent(_nowMs, kind, Endpoint(source),
                                                  Endpoint(target, detail), amount, detail));

    private void Record(string kind, Combatant side, int amount, string detail,
                        CardInstance? card = null)
        => _events.Add(new CombatEvent(_nowMs, kind, SideIndex(side),
                                       card?.LeftSocketId is { } socket ? (int)socket : -1,
                                       amount, detail));

    /// <summary>
    /// Snapshots both sides if anything moved since the last snapshot. Called at
    /// the end of every frame, so the replay can hold state between rows without
    /// re-deriving shield absorption from the event list.
    /// </summary>
    private void SamplePools()
    {
        ReadOnlySpan<int> pools = stackalloc int[]
        {
            _player.Health, _player.Shield, _player.Burn, _player.Poison, _player.EffectiveRegen,
            _opponent.Health, _opponent.Shield, _opponent.Burn, _opponent.Poison, _opponent.EffectiveRegen,
        };
        if (_lastPools.Length == pools.Length && _lastPools.AsSpan().SequenceEqual(pools)) return;
        _lastPools = pools.ToArray();
        _frames.Add(new FrameSample(_nowMs, _lastPools));
    }

    private static readonly (string Name, ECardAttributeType Type)[]
        BridgeCardAttributes =
        {
            ("Multicast", ECardAttributeType.Multicast),
            ("DamageAmount", ECardAttributeType.DamageAmount),
            ("HealAmount", ECardAttributeType.HealAmount),
            ("ShieldApplyAmount", ECardAttributeType.ShieldApplyAmount),
            ("FlatCooldownReduction", ECardAttributeType.FlatCooldownReduction),
            ("PercentCooldownReduction", ECardAttributeType.PercentCooldownReduction),
        };

    /// <summary>Checkpoint attribute names: Cooldown and CooldownMax (cards with a cooldown
    /// only), then BridgeCardAttributes.</summary>
    private static readonly string[] CheckpointNames =
        new[] { "Cooldown", "CooldownMax" }.Concat(BridgeCardAttributes.Select(pair => pair.Name)).ToArray();

    private readonly int[] _checkpointValues = new int[2 + BridgeCardAttributes.Length];

    /// <summary>Fills _checkpointValues for one card; false if it has no cooldown (the first two
    /// entries are then not read).</summary>
    private bool ReadCheckpointValues(CardInstance card)
    {
        var cooldown = EffectiveCooldown(card, _rules.FrameMs);
        if (cooldown > 0)
        {
            _checkpointValues[0] = Math.Max(0, cooldown - card.CooldownProgressMs);
            // CombatSim exposes the aura-resolved maximum under CooldownMax;
            // the sandbox keeps an unreduced backing value so it can recompute
            // auras, therefore GetAttributeValue(CooldownMax) is not comparable.
            _checkpointValues[1] = cooldown;
        }
        for (var i = 0; i < BridgeCardAttributes.Length; i++)
            _checkpointValues[2 + i] = card.GetAttributeValue(BridgeCardAttributes[i].Type) ?? 0;
        return cooldown > 0;
    }

    /// <summary>The bridge cards in order: the player's board and skills, then the opponent's.</summary>
    private void ForEachBridgeCard(Action<CardInstance> visit)
    {
        foreach (var card in _player.HandInventory.Cards) visit(card);
        foreach (var card in _player.Skills) visit(card);
        foreach (var card in _opponent.HandInventory.Cards) visit(card);
        foreach (var card in _opponent.Skills) visit(card);
    }

    private void InitializeCardCheckpointState()
    {
        _lastCardCheckpointValues.Clear();
        ForEachBridgeCard(card =>
        {
            var last = new int?[CheckpointNames.Length];
            var first = ReadCheckpointValues(card) ? 0 : 2;
            for (var i = first; i < last.Length; i++) last[i] = _checkpointValues[i];
            _lastCardCheckpointValues[card] = last;
        });
    }

    private void SampleCardCheckpoints() => ForEachBridgeCard(_sampleCardCheckpoint ??= SampleCardCheckpoint);

    private Action<CardInstance>? _sampleCardCheckpoint;

    private void SampleCardCheckpoint(CardInstance card)
    {
        var frame = _nowMs / _rules.FrameMs;
        string? key = null;
        if (!_lastCardCheckpointValues.TryGetValue(card, out var last))
            _lastCardCheckpointValues[card] = last = new int?[CheckpointNames.Length];
        var first = ReadCheckpointValues(card) ? 0 : 2;
        for (var i = first; i < last.Length; i++)
        {
            var current = _checkpointValues[i];
            var previous = last[i] ?? current;
            last[i] = current;
            if (previous == current) continue;
            key ??= EndpointKey(card);
            _cardStateCheckpoints.Add(new CardStateCheckpointSample(
                frame, key, CheckpointNames[i], previous, current, current - previous));
        }
    }

    // ---------------- tempo ----------------

    /// <summary>
    /// The gate is a data card -- "Base Tempo Gain Cooldown Effect" -- whose aura
    /// subtracts 1e15 from FlatTempoGainCooldownReduction unless the player runs
    /// at least one Tempo card in hand or in skills. That value does not survive
    /// an int, so the same condition is evaluated directly here instead of
    /// loading the card: a side with no Tempo card never accrues Tempo.
    /// </summary>
    private static bool RunsTempo(Combatant side)
        => side.BoardCards.Concat(side.Skills).Any(card =>
               card.HiddenTags.Contains(EHiddenTag.Tempo)
               || card.HiddenTags.Contains(EHiddenTag.TempoReference)
               || (card.PrintedTempoCost ?? 0) > 0);

    /// <summary>
    /// Tempo income. Live (nine fights, Hero8, Mak and a monster, all on a 1000ms clock) the
    /// first point lands on frame 20 and every later one 21 frames on: the clock starts again
    /// the frame after a gain, the way it starts the fight. Each gain is announced like any
    /// other change to the hero: Arcade Machine counts the Tempo gained and takes +1 Multicast
    /// per 10 (live: Multicast 2 from the tenth point, 3 from the twentieth, 12 shots from 6
    /// uses), and it never heard a gain the engine made silently.
    /// </summary>
    private void TickTempo()
    {
        if (!_rules.TempoEnabled) return;
        if (_playerRunsTempo && _nowMs - _lastPlayerTempoMs >= EffectiveTempoInterval(_player))
        {
            _lastPlayerTempoMs = _nowMs + _rules.FrameMs;
            GainTempo(_player);
        }
        if (_opponentRunsTempo && _nowMs - _lastOpponentTempoMs >= EffectiveTempoInterval(_opponent))
        {
            _lastOpponentTempoMs = _nowMs + _rules.FrameMs;
            GainTempo(_opponent);
        }
    }

    private void GainTempo(Combatant side)
    {
        var before = side.Tempo;
        side.Tempo += _rules.TempoGainPerTick;
        PlayerAttributeMoved(side, EPlayerAttributeType.Tempo, before, side.Tempo, null);
    }

    /// <summary>
    /// Each side's own clock: its TempoGainCooldownMax where the board carries one (1000 on a
    /// live Hero8), less its own reductions, flat first, then percent, matching how the other
    /// cooldown reductions in the data are worded. Floored at one frame so a large reduction
    /// cannot produce a zero-length interval. Both sides used to run on the player's
    /// reductions, so once real-fight carried the hero's live attributes, a Vanessa's
    /// -999999999 (she runs no Tempo) stopped her Hero8 opponent's Tempo as well.
    /// </summary>
    private int EffectiveTempoInterval(Combatant side)
    {
        long interval = side.GetAttributeValue(EPlayerAttributeType.TempoGainCooldownMax) is > 0 and var max
            ? max : _rules.TempoGainCooldownMs;
        var flat = side.GetAttributeValue(EPlayerAttributeType.FlatTempoGainCooldownReduction) ?? 0;
        var percent = side.GetAttributeValue(EPlayerAttributeType.PercentTempoGainCooldownReduction) ?? 0;
        interval -= flat;
        if (percent > 0) interval -= interval * Math.Min(100, percent) / 100;
        return (int)Math.Clamp(interval, _rules.FrameMs, int.MaxValue);
    }

    /// <summary>
    /// Pays an action's cost, or reports that it cannot be paid so the caller
    /// skips the action. A skipped paid ability is correct behaviour, not a
    /// coverage gap: the card simply did not have the Tempo for its upgrade.
    /// </summary>
    internal bool TryPayCost(ITActionCost? cost, CardInstance host)
    {
        // With Tempo off the engine goes back to what it did before costs existed:
        // every paid ability fires for free. That is the comparison baseline, not
        // a second "no Tempo income" mode -- starving the pool would silently turn
        // every upgrade off instead.
        if (!_rules.TempoEnabled) return true;
        if (cost is not TActionCostPlayerAttribute attribute) return true;

        var owner = OwnerOf(host);
        var price = Whole(ResolveValue(attribute.Value, host));
        if (price <= 0) return true;

        var held = owner.GetAttributeValue(attribute.PlayerAttributeType) ?? 0;
        if (held < price)
        {
            _tempoUnaffordable++;
            return false;
        }

        ApplyPlayerAttribute(owner, attribute.PlayerAttributeType, -price);
        if (attribute.PlayerAttributeType == EPlayerAttributeType.Tempo) _tempoSpent += price;
        return true;
    }

    /// <summary>Fires the "when you gain Tempo" listeners on the granting side.</summary>
    internal void NotifyTempoPerformed(CardInstance host)
    {
        var side = OwnerOf(host);
        RunListeners(side.BoardCards.Concat(side.Skills),
                     (ability, _) => ability.Trigger is TTriggerOnCardPerformedTempo,
                     host, nameof(TTriggerOnCardPerformedTempo));
    }

    // ---------------- crit ----------------

    /// <summary>
    /// One roll per use of a card, not per target: a multicast or multi-target
    /// weapon crits as a whole. CritChance above 100 is a guaranteed crit rather
    /// than a second roll, which is how a 175% roll on a Deadly board behaves.
    ///
    /// The roll consumes the seeded RNG, so a run stays reproducible for a given
    /// seed but is no longer seed-independent; compare crit boards across several
    /// seeds rather than trusting one number.
    /// </summary>
    internal bool RollCrit(CardInstance host)
    {
        if (!_rules.CritEnabled) return false;
        // The owner's own Crit Chance (Wild Strength: "You have +5% Crit Chance", the one player CritChance in the
        // data) comes on top of the item's. Read nowhere before. Not checked live: Wild Strength never spawns
        // (SpawningEligibility Never) and no board of either S20 pool has it.
        var chance = (host.GetAttributeValue(ECardAttributeType.CritChance) ?? 0)
                     + (OwnerOf(host).GetAttributeValue(EPlayerAttributeType.CritChance) ?? 0);
        if (chance <= 0) return false;
        return chance >= 100 || _random.Next(100) < chance;
    }

    internal int ScaleForCrit(CardInstance host, int amount, bool crit,
                              ECardAttributeType bonusAttribute)
    {
        if (!crit || amount <= 0) return amount;
        var bonus = _rules.CritBaseBonusPercent
                    + (host.GetAttributeValue(bonusAttribute) ?? 0);
        return amount + amount * bonus / 100;
    }

    /// <summary>Records the crit and fires the "when you crit" listeners.</summary>
    private readonly HashSet<long> _announcedCritUses = new();

    internal void NotifyCrit(CardInstance host, long useId)
    {
        if (useId != 0 && !_announcedCritUses.Add(useId)) return;
        var critSide = OwnerOf(host);
        if (ReferenceEquals(critSide, _player)) _playerCrits++;
        else _opponentCrits++;
        Record("crit", critSide, 0, host.Name, host);

        Notify<TTriggerOnCardCritted>(new TriggerScope
        {
            SubjectCard = host,
            SourceCard = host,
            Audience = critSide,
        });
    }

    private static void Add(Dictionary<string, long> ledger, string key, long amount)
        => ledger[key] = ledger.GetValueOrDefault(key) + amount;

    /// <summary>
    /// Ledger keys that land on the owner rather than the enemy. Heal() credits
    /// the TARGET's ledger, so regeneration and healing appear in the same table
    /// as damage; counting them as output silently inflates any sustain board's
    /// DPS, and inflates it most for exactly the enchantments (Mossy,
    /// Restorative) whose effect is being measured.
    /// </summary>
    private static readonly HashSet<string> DefensiveKeys = new()
        { "shield", "heal", "regen", "lifesteal" };

    /// <summary>Everything in a ledger that actually damages the other side.</summary>
    public static long Offense(Dictionary<string, long> ledger)
        => ledger.Where(k => !DefensiveKeys.Contains(k.Key)).Sum(k => k.Value);

    /// <summary>The shield, healing, regeneration and lifesteal a ledger's side made for itself.</summary>
    public static long Defense(Dictionary<string, long> ledger)
        => ledger.Where(k => DefensiveKeys.Contains(k.Key)).Sum(k => k.Value);

    public void DealDamage(Combatant victim, int amount, string source, Combatant? dealer,
                           CardInstance? sourceCard = null, bool isCritical = false)
    {
        if (amount <= 0) return;
        amount = AfterReduction(victim, amount);
        if (amount <= 0) return;
        if (dealer is not null) Add(Ledger(dealer), source, amount);

        var absorbed = Math.Min(victim.Shield, amount);
        var shieldBefore = victim.Shield;
        var healthBefore = victim.Health;
        victim.Shield -= absorbed;
        victim.Health -= amount - absorbed;
        var damageType = AdjustmentDamageType(source);
        RecordPoolAdjustment(victim, "Shield", -absorbed, isCritical, damageType);
        RecordPoolAdjustment(victim, "Health", -(amount - absorbed),
                             isCritical, damageType);
        Record("damage", victim, amount, source);
        if (sourceCard is not null)
            RecordPlayerInteraction("damage", sourceCard, victim, amount, source);

        PlayerAttributeMoved(victim, EPlayerAttributeType.Shield, shieldBefore, victim.Shield, null);
        PlayerAttributeMoved(victim, EPlayerAttributeType.Health, healthBefore, victim.Health, null);
        NotifyDamaged(victim, amount, sourceCard);

        // Lifesteal: the attacker heals by the whole hit, the part the shield soaked included,
        // scaled by the card's Lifesteal percentage. Every live lifesteal hit on a shield that
        // did not run into the Health cap says so (61: Bilge Worm's 10 into a shield healed 10,
        // an Arcade Machine hit of 100 Shield and 61 Health healed 161). The engine used to
        // count the Health part only, read off Leeches hits that had in fact healed to the cap.
        if (sourceCard is not null && dealer is not null && source == "damage")
        {
            var lifesteal = sourceCard.GetAttributeValue(ECardAttributeType.Lifesteal) ?? 0;
            if (lifesteal > 0)
                Heal(dealer, amount * lifesteal / 100, "lifesteal", cleanses: false, sourceCard: sourceCard);
        }
    }

    /// <summary>Damage that skips the shield pool: burn (already halved) and poison.</summary>
    private void ApplyUnblockable(Combatant victim, int amount, string source, Combatant dealer)
    {
        if (amount <= 0) return;
        amount = AfterReduction(victim, amount);
        if (amount <= 0) return;
        Add(Ledger(dealer), source, amount);
        var healthBefore = victim.Health;
        victim.Health -= amount;
        RecordPoolAdjustment(victim, "Health", -amount, false,
                             AdjustmentDamageType(source));
        Record("unblockable", victim, amount, source);
        PlayerAttributeMoved(victim, EPlayerAttributeType.Health, healthBefore, victim.Health, null);
        NotifyDamaged(victim, amount, null);
    }

    /// <summary>"When you take damage" (Flamberge): any damage a side takes, the part its Shield soaks
    /// included, whatever dealt it (Burn, Poison and the sandstorm too). The shipped trigger only says
    /// the amount compares with ComparisonAmount (0) and, where set, the card that dealt it; the
    /// server's test is not in it, so counting absorbed and periodic damage is the plain reading of
    /// the text, not seen live.</summary>
    private void NotifyDamaged(Combatant victim, int amount, CardInstance? sourceCard)
    {
        if (amount > 0)
            Notify<TTriggerOnPlayerDamaged>(new TriggerScope { SubjectPlayer = victim, SourceCard = sourceCard, Amount = amount });
    }

    private static int AfterReduction(Combatant victim, int amount)
    {
        var percent = victim.GetAttributeValue(EPlayerAttributeType.PercentDamageReduction) ?? 0;
        // Scale the surviving damage, then truncate. Subtracting a truncated
        // reduction rounds the opposite way (53 at 5% became 51 instead of the
        // authoritative 50; 14 became 14 instead of 13).
        if (percent > 0) amount = amount * Math.Max(0, 100 - percent) / 100;
        var flat = victim.GetAttributeValue(EPlayerAttributeType.FlatDamageReduction) ?? 0;
        return Math.Max(0, amount - flat);
    }

    /// <summary>
    /// Non-lifesteal healing strips burn and poison equal to a percentage of the
    /// heal, which is why lifesteal callers pass cleanses: false.
    ///
    /// The amount is a real number, never less than one stack, and the stacks left are
    /// rounded half to even: 5% of a 50 heal is 2.5, so 13 Poison goes to 10 and 16 to 14,
    /// and a 4 heal still takes one stack. Every single-heal frame in the recordings (132)
    /// fits this, on the requested amount and after that frame's burn tick. Truncating 5%
    /// to whole stacks fitted 64: heals under 20 cleansed nothing, and Ambergris's 4-point
    /// heals left a day-3 monster's Poison and Burn on the player for the whole fight.
    /// </summary>
    public void Heal(Combatant target, int amount, string source, bool cleanses = true,
                     CardInstance? sourceCard = null, bool isCritical = false)
    {
        if (amount <= 0) return;
        Add(Ledger(target), source, amount);
        if (sourceCard is not null)
            RecordPlayerInteraction("heal-requested", sourceCard, target, amount, source);
        var before = target.Health;
        // The server keeps the requested amount when healing can land, but emits
        // no HealthAdjustment at all for a full-health no-op.
        if (before < target.EffectiveHealthMax)
            RecordPoolAdjustment(target, "Health", amount, isCritical,
                                 AdjustmentDamageType(source));
        target.Health = Math.Min(target.EffectiveHealthMax, target.Health + amount);
        Record("heal", target, target.Health - before, source);
        if (sourceCard is not null && target.Health != before)
            RecordPlayerInteraction("heal", sourceCard, target, target.Health - before, source);
        PlayerAttributeMoved(target, EPlayerAttributeType.Health, before, target.Health, null);

        if (!cleanses || _rules.HealCleansePercent <= 0) return;
        var cleansed = Math.Max(1.0, amount * _rules.HealCleansePercent / 100.0);
        int Left(int stacks) => stacks <= 0 ? 0
            : Math.Max(0, (int)Math.Round(stacks - cleansed, MidpointRounding.ToEven));
        var burnBefore = target.Burn;
        var poisonBefore = target.Poison;
        target.Burn = Left(target.Burn);
        target.Poison = Left(target.Poison);
        PlayerAttributeMoved(target, EPlayerAttributeType.Burn, burnBefore, target.Burn, null);
        PlayerAttributeMoved(target, EPlayerAttributeType.Poison, poisonBefore, target.Poison, null);
    }

    /// <summary>
    /// Routes a player attribute change to the field that actually backs it,
    /// so a card that raises Max Health or Shield does not land in a side table
    /// the rest of the engine never reads.
    /// </summary>
    public void ApplyPlayerAttribute(Combatant target, EPlayerAttributeType type, int delta,
                                     CardInstance? source = null, ITDuration? duration = null)
    {
        if (delta == 0) return;
        var before = target.GetAttributeValue(type) ?? 0;
        switch (type)
        {
            case EPlayerAttributeType.Health:
                target.Health = Math.Min(target.EffectiveHealthMax, target.Health + delta); break;
            case EPlayerAttributeType.HealthMax:
                target.HealthMax = Math.Max(1, target.HealthMax + delta);
                target.Health = Math.Min(target.EffectiveHealthMax, target.Health + Math.Max(0, delta));
                break;
            case EPlayerAttributeType.Shield: target.Shield = Math.Max(0, target.Shield + delta); break;
            case EPlayerAttributeType.Burn: target.Burn = Math.Max(0, target.Burn + delta); break;
            case EPlayerAttributeType.Poison: target.Poison = Math.Max(0, target.Poison + delta); break;
            case EPlayerAttributeType.HealthRegen: target.Regen = Math.Max(0, target.Regen + delta); break;
            case EPlayerAttributeType.Tempo: target.Tempo = Math.Max(0, target.Tempo + delta); break;
            default:
                target.Extra[type] = target.Extra.GetValueOrDefault(type) + delta; break;
        }
        var after = target.GetAttributeValue(type) ?? 0;
        TimePlayerAttribute(duration, target, type, after - before, source);
        if (source is not null && after != before)
            RecordPlayerInteraction("player-attribute", source, target, after - before,
                                    type.ToString());
        PlayerAttributeMoved(target, type, before, after, source);
    }

    public void AddShield(Combatant target, int amount, CardInstance? source = null,
                          bool isCritical = false)
    {
        if (amount <= 0) return;
        Add(Ledger(target), "shield", amount);
        var before = target.Shield;
        target.Shield += amount;
        RecordPoolAdjustment(target, "Shield", amount, isCritical, "Shield");
        Record("shield", target, amount, "shield");
        if (source is not null)
            RecordPlayerInteraction("shield", source, target, amount, "shield");
        PlayerAttributeMoved(target, EPlayerAttributeType.Shield, before, target.Shield, null);
    }

    private static string AdjustmentDamageType(string source) => source switch
    {
        "damage" => "Damage",
        "heal" => "Heal",
        "shield" => "Shield",
        "burn" => "Burn",
        "poison" => "Poison",
        "regen" => "Regen",
        "sandstorm" => "Sandstorm",
        "revive" => "Heal",
        _ => source,
    };

    private void RecordPoolAdjustment(Combatant side, string pool, int amount,
                                      bool critical, string damageType)
    {
        if (amount == 0) return;
        _poolAdjustments.Add(new PoolAdjustmentSample(
            _nowMs / _rules.FrameMs, EndpointKey(side), pool,
            amount, critical, damageType));
    }

    private bool PrerequisitesMet(List<ITPrerequisite>? prerequisites, CardInstance card)
    {
        if (prerequisites is null || prerequisites.Count == 0) return true;
        var ctx = Prereqs(card);
        foreach (var prerequisite in prerequisites)
        {
            try
            {
                if (!prerequisite.IsSatisfiedBy(ctx)) return false;
            }
            catch (Exception)
            {
                _coverage.Unsupported("prereq:" + prerequisite.GetType().Name, card.Name);
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Collects matching listeners across a set of cards and runs them in effect
    /// priority order rather than in board order, so an Immediate reaction beats a
    /// Medium one wherever it sits. Priority is not decorative in this data: only
    /// 55% of abilities are Medium, and 726 cards carry more than one priority
    /// across their own abilities.
    /// </summary>
    private void RunListeners(IEnumerable<CardInstance> cards,
                              Func<TCardAbility, CardInstance, bool> matches,
                              CardInstance? triggerSource = null,
                              string? triggerKind = null,
                              bool delayed = false)
    {
        var queued = new List<QueuedEffect>();
        var quests = new List<(CardInstance Card, TQuestEntry Entry)>();
        foreach (var card in cards.ToList())
        {
            if (card.State != ECardState.Alive) continue;
            foreach (var entry in card.QuestEntries)
                if (!entry.IsComplete(card) && matches(QuestListener(entry), card)
                    && PrerequisitesMet(entry.Prerequisites, card))
                    quests.Add((card, entry));
            foreach (var ability in card.GetActiveAbilities())
            {
                if (!WorksHere(card, ability.ActiveIn)) continue;
                // Between fights a CombatOnly ability does nothing. Tea Set and Hammock ("when you gain
                // Max Health, your Burn / Heal / Shield items gain ... for the fight") are the ones that
                // hear something out of combat: every level-up and Wishful Drinking raise Max Health, and
                // their "for the fight" gains were written back for good, a few more each level.
                if (_rules.RunPhase && ability.WorksIn == EEffectWorksIn.CombatOnly) continue;
                // And in a fight an OutOfCombatOnly one does nothing: Chimeric Egg upgrading itself as
                // its value grows, Chunk of Lead's Chunk of Gold, Tour Schedule's and Treasure Map's
                // skill the moment a quest completes. Those two count a completion in a fight instead
                // (CombatOnly, Custom_2) and hand the skills over when the fight has ended (FightEnded,
                // the run phase; RunSimulator.Fight carries the count out of the fight).
                if (!_rules.RunPhase && ability.WorksIn == EEffectWorksIn.OutOfCombatOnly) continue;
                if (!matches(ability, card)) continue;
                // Gated on the state at the moment the trigger fired, not on the
                // state left behind by the listener that ran before this one.
                //
                // "The first time you fall below half Health, Heal 30% of your Max
                // Health" is four abilities on one card: three effects gated on a
                // counter, and an Immediate one that sets the counter. Read the
                // gates at execution time and the heal fires first, puts you back
                // above half Health, and the counter's own "below half" gate then
                // fails -- so the counter never closes and the card heals on every
                // hit for the rest of the fight. It healed thirty times against
                // Mr. Moo before this.
                //
                // Effects still resolve in priority order and still see each
                // other's results; it is only the gates that are snapshotted.
                // Between fights the server reads each gate as its ability comes up instead: Business
                // Card counts a merchant visit (ability 1) and upgrades at the fifth (ability 2,
                // "Custom_1 is 5") on that same visit, not the next.
                if (!_rules.RunPhase && !PrerequisitesMet(ability.Prerequisites, card)) continue;
                // Immediate is the current enum spelling of the recovered
                // priority-500 synchronous path. Ordinary listeners enter their
                // next-frame/lane queue; Immediate bookkeeping executes inside
                // the publishing frame and is still protected by the recursion
                // guard below.
                if (delayed && ability.Priority != EEffectPriority.Immediate)
                {
                    _reactionsToAddNextFrame.Add(new DelayedReaction(
                        card, ability, triggerSource, triggerKind, _event));
                    continue;
                }
                queued.Add(new QueuedEffect(card, ability, 0));
            }
        }

        // Between fights the server runs each card's abilities in their own order, priority aside
        // (Business Card's upgrade, ability 2, comes before its ability 4 that ranks above it).
        foreach (var effect in queued.OrderBy(e => _rules.RunPhase ? 0 : Rank(e.Ability.Priority)))
        {
            if (effect.Host.State != ECardState.Alive) continue;
            if (_rules.RunPhase)
            {
                if (!PrerequisitesMet(effect.Ability.Prerequisites, effect.Host)) continue;
                // An upgrade makes the card anew: the old tier's remaining abilities do not run
                // (Business Card upgrading on its fifth visit skips its ability 4 that visit).
                if (RunRequests.Any(r => r.Action is TActionCardUpgrade && r.Targets.Contains(effect.Host))) continue;
            }
            if (_guardReactions && !_reacting.Add((effect.Host, effect.Ability))) continue;
            if (triggerSource is not null)
                RecordCardInteraction("trigger", triggerSource, effect.Host, 1,
                                      triggerKind ?? "trigger");
            RecordAbilityExecution(effect.Host, effect.Ability);
            RefreshAurasIfStale();
            Execute(effect.Ability.Action, effect.Host);
        }
        foreach (var (card, entry) in quests) AdvanceQuest(card, entry);
    }

    /// <summary>A quest entry seen as a listener: only its trigger is read by the matchers.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TQuestEntry, TCardAbility> QuestListeners = new();

    private static TCardAbility QuestListener(TQuestEntry entry)
        => QuestListeners.GetValue(entry, e => new TCardAbility { Id = "quest:" + e.AttributeType, Trigger = e.Trigger });

    /// <summary>
    /// A quest's trigger fired: its counter goes up by the entry's Update, and when it reaches the
    /// target the reward's abilities, auras and attributes are part of the card from then on and
    /// "when you complete a quest" listeners hear it (Treasure Map, Tour Schedule, Side Quests,
    /// Tomb of the Ancients). Bookkeeping, so it runs at once, after the abilities of the moment.
    /// </summary>
    private void AdvanceQuest(CardInstance card, TQuestEntry entry)
    {
        if (card.State != ECardState.Alive || entry.IsComplete(card)) return;
        var amount = entry.Update?.Value is { } value ? Whole(ResolveValue(value, card)) : 1;
        ActionExecutor.AddToAttribute(this, card, entry.AttributeType, amount);
        if (!entry.IsComplete(card)) return;
        _coverage.Executed("quest:" + entry.AttributeType);
        // Done once, the moment it completes (Recycling Truck's three quests each hand over a card).
        foreach (var effect in entry.CompletionEffects?.Values ?? Enumerable.Empty<TCardAbility>())
        {
            RecordAbilityExecution(card, effect);
            Execute(effect.Action, card);
        }
        _aurasStale = true;
        _liveTriggers = null;  // the reward's abilities may listen for something new
        Notify<TTriggerOnCardQuestCompleted>(new TriggerScope { SubjectCard = card, SourceCard = card },
                                             delayed: !_rules.RunPhase);
    }

    private void RecordAbilityExecution(CardInstance host, TCardAbility ability)
        => _abilityExecutions.Add(new AbilityExecutionSample(
            _nowMs / _rules.FrameMs, EndpointKey(host), ability.Id, ability.Priority));

    /// <summary>
    /// The server serializes effect executions through one lane per ability:
    /// newly triggered work cannot execute until the next 50ms frame, and one
    /// lane releases at most one action every 250ms. This is visible in every
    /// saved multicast replay and matches the queue in BazaarBattleService.
    /// </summary>
    /// <summary>Run phase: there is no next frame outside a fight, so play out every reaction the
    /// dispatch queued, a second apart so each lane's spacing is honoured, until none is left.</summary>
    internal void SettleRunPhase()
    {
        for (var round = 0; round < 64; round++)
        {
            foreach (var reaction in _reactionsToAddNextFrame) EnqueueReaction(reaction, nextFrame: false);
            _reactionsToAddNextFrame.Clear();
            if (_reactionLanes.All(lane => lane.Pending.Count == 0)) return;
            _nowMs += 1000;
            RefreshAurasIfStale();
            ProcessDelayedReactions();
        }
        _coverage.Unsupported("runPhase:unsettled");
    }

    private void ProcessDelayedReactions()
    {
        foreach (var lane in _reactionLanes
                     .Where(lane => lane.Pending.Count > 0 && _nowMs >= lane.NextReadyMs)
                     .OrderBy(lane => Rank(lane.Ability.Priority))
                     .ToList())
        {
            var reaction = lane.Pending.Dequeue();
            lane.NextReadyMs = _nowMs + _rules.MulticastDelayMs;
            if (reaction.UseId != 0
                && _pendingUses.TryGetValue(reaction.UseId, out var pending)
                && !pending.Announced)
            {
                AnnounceUse(pending.Host);
                pending.Announced = true;
            }

            var outer = _event;
            _event = reaction.Event;
            try
            {
                if (reaction.Host.State == ECardState.Alive
                    && reaction.TriggerSource is not null
                    && reaction.UseId == 0)
                    RecordCardInteraction("trigger", reaction.TriggerSource,
                                          reaction.Host, 1,
                                          reaction.TriggerKind ?? "trigger");
                // Between fights the reactions a trigger set off (a value gained, a quest completed) are
                // gated as the trigger's own listeners are: each ability's prerequisites as it comes up,
                // and none of a card's once an ability has upgraded it (the card is made anew). Chimeric
                // Egg's three "value reached" upgrades (to Diamond over 29, Gold over 19, Silver over 9,
                // each only from the tiers below) all ran with no check: a Silver egg over 29 went to
                // Diamond, then Gold, then Silver in one morning. Live (recordings): Bronze at 14 went
                // Silver, Silver at 24 went Gold.
                if (reaction.Host.State == ECardState.Alive && _rules.RunPhase
                    && (!PrerequisitesMet(reaction.Ability.Prerequisites, reaction.Host)
                        || RunRequests.Any(r => r.Action is TActionCardUpgrade && r.Targets.Contains(reaction.Host))))
                { }
                // "When this is destroyed" runs on the frame after, when its card is no longer alive: 21 of the
                // shipped abilities that hear their own destruction are not Immediate (Maker's Mark's Rage,
                // Leather Jacket's Haste, Box of Fireworks' Burn and Firecrackers), and none of them ever ran.
                else if (reaction.Host.State == ECardState.Alive || reaction.TriggerKind == nameof(TTriggerOnBeforeCardDestroyed))
                {
                    RecordAbilityExecution(reaction.Host, reaction.Ability);
                    RefreshAurasIfStale();
                    Execute(reaction.Ability.Action, reaction.Host,
                            reaction.IsCrit, reaction.UseId);
                }
            }
            finally
            {
                _event = outer;
            }

            if (reaction.UseId != 0
                && _pendingUses.TryGetValue(reaction.UseId, out pending)
                && --pending.RemainingEffects == 0)
            {
                _pendingUses.Remove(reaction.UseId);
                if (pending.Announced) DispatchItemUsed(pending.Host);
            }
        }

        foreach (var reaction in _reactionsToAddNextFrame)
            EnqueueReaction(reaction, nextFrame: false);
        _reactionsToAddNextFrame.Clear();
    }

    private void EnqueueReaction(DelayedReaction reaction, bool nextFrame)
    {
        if (nextFrame)
        {
            _reactionsToAddNextFrame.Add(reaction);
            return;
        }
        var lane = _reactionLanes.FirstOrDefault(candidate =>
            ReferenceEquals(candidate.Host, reaction.Host)
            && ReferenceEquals(candidate.Ability, reaction.Ability));
        if (lane is null)
        {
            lane = new ReactionLane(reaction.Host, reaction.Ability);
            _reactionLanes.Add(lane);
        }
        lane.Pending.Enqueue(reaction);
    }

    private void Dispatch<TTrigger>(CardInstance? source) where TTrigger : TTriggerBase
        => RunListeners(AllCards(), (ability, _) => ability.Trigger is TTrigger,
                        source, typeof(TTrigger).Name);

    /// <summary>
    /// OnItemUsed is broadcast to both sides. Each listener's shipped Subject,
    /// Target and Source filters decide whether it accepts a friendly or enemy
    /// use. Restricting this to the user's side silently removed enemy-listening
    /// skills that are visible in the authoritative replay.
    /// </summary>
    private void DispatchItemUsed(CardInstance used)
    {
        // Go through Notify rather than the legacy direct listener walk. Actions
        // such as Jabalian Drum's "Haste the Weapon that was just used" target
        // TTargetCardTriggerSource, which is read from the ambient trigger event.
        // The old walk matched the trigger but supplied no event, so the action
        // silently resolved an empty target list while coverage still looked clean.
        Notify<TTriggerOnItemUsed>(new TriggerScope
        {
            SubjectCard = used,
            SourceCard = used,
        });
    }

    /// <summary>
    /// Resolves the trigger subject through the shipped targeting code and asks
    /// whether the card that just acted is in that set.
    /// </summary>
    private bool SubjectMatches(TTargetCardBase? subject, CardInstance listener, CardInstance actor)
    {
        if (subject is null) return true;
        try
        {
            var targets = subject.GetTargets(Targeting(listener));
            return targets.Any(t => ReferenceEquals(t, actor));
        }
        catch (Exception)
        {
            _coverage.Unsupported("triggerSubject:" + subject.GetType().Name, listener.Name);
            return false;
        }
    }

    // ---------------- trigger dispatch ----------------

    /// <summary>
    /// What a trigger is being told about.
    ///
    /// Subject is who acted, Target what they acted on, Source what caused it.
    /// Each is a card for some triggers and a player for others -- OnCardPerformedSlow
    /// names a card as its Target, OnCardPerformedPoison a player -- so both slots
    /// are carried and the shipped targeting decides which one it wanted.
    ///
    /// Written as a bag with named fields rather than seven positional arguments,
    /// most of which are null at any call site and two of which are the same type.
    /// </summary>
    internal sealed class TriggerScope
    {
        public CardInstance? SubjectCard;
        public Combatant? SubjectPlayer;
        public CardInstance? TargetCard;
        public Combatant? TargetPlayer;
        public CardInstance? SourceCard;

        /// <summary>Only one side may hear it. Null means both.</summary>
        public Combatant? Audience;

        /// <summary>The attribute-change event, for the two triggers that read one.</summary>
        public ITriggerEvent? Event;

        /// <summary>OnFightEnded only, and it differs per side.</summary>
        public EVictoryCondition? Outcome;

        /// <summary>OnPlayerDamaged only: the damage taken.</summary>
        public int Amount;

        /// <summary>OnEncounterSelected, Entered, Exited and CardsDealt only (run phase): the encounter.</summary>
        public EncounterInfo? Encounter;

        /// <summary>OnCardUpgraded only (run phase): the upgrade came from merging a copy, which
        /// most listeners leave out (ExcludeFusion).</summary>
        public bool Fusion;
    }

    /// <summary>An encounter as encounter conditions read it: its tags (Merchant), template and
    /// card type (EventEncounter, CombatEncounter, PedestalEncounter).</summary>
    internal sealed record EncounterInfo(HashSet<string> Tags, Guid? TemplateId, string? CardType, string? Tier = null);

    /// <summary>
    /// Minimal event for trigger families that do not carry a specialized delta
    /// object. The shipped targeting code only needs TriggerSource and its owner
    /// to resolve TTargetCardTriggerSource correctly.
    /// </summary>
    private sealed record EventWithSource(ICard? TriggerSource,
                                          IPlayer? TriggerSourcePlayerOwner)
        : ITriggerEvent;

    /// <summary>
    /// The same, for "a card did something to a card" triggers (OnCardPerformedHaste/Slow/...):
    /// the shipped TTargetCardTriggerTarget resolves only when the event is an ITargetCardEvent,
    /// so without this every "it gains ..." ability aimed at the affected card hit nothing. Live:
    /// a monster's Precision Tools ("when you Haste a Tool, it gains damage") fired 46 times and
    /// its Rivet Gun hit for ~60; the engine fired it 0 times and the gun hit for ~10.
    /// </summary>
    private sealed record EventWithTarget(ICard? TriggerSource, IPlayer? TriggerSourcePlayerOwner,
                                          ICard TargetCard)
        : ITriggerEvent, ITargetCardEvent;

    /// <summary>
    /// Trigger types some card in this fight actually listens for.
    ///
    /// Dispatching costs one targeting query per listener, and the attribute
    /// hooks fire many times a second, so a board carrying no such listener must
    /// not pay for the walk. The set is built on first use and rebuilt after
    /// anything that changes a card's abilities mid-fight: a transform puts new
    /// cards on the board, an enchantment adds or takes away abilities. Built once,
    /// it never knew them: Mak's Potion Potion turned into Crocodile Tears ("when
    /// an enemy loses Health, this gains 10 Damage"), nothing else on either board
    /// listened for Health changes, and the potion fired for 1 instead of the 201
    /// it hit for live.
    /// </summary>
    private HashSet<Type>? _liveTriggers;

    internal void AbilitiesChanged()
    {
        _liveTriggers = null;
        _aurasStale = true;
    }

    private bool AnyoneListensFor(Type wanted)
    {
        _liveTriggers ??= AllCards()
            .SelectMany(card => card.GetActiveAbilities().Select(ability => ability.Trigger)
                .Concat(card.QuestEntries.Select(entry => entry.Trigger)))
            .SelectMany(Flatten)
            .Select(trigger => trigger.GetType())
            .ToHashSet();
        return _liveTriggers.Contains(wanted);
    }

    private int _notifyDepth;

    /// <summary>
    /// Abilities already running inside the current reaction chain.
    ///
    /// The database ships abilities that feed themselves. Beast Call hastes an
    /// item when an item gains Haste. Moon Orb hastes on Slow and slows on Haste.
    /// Rapid Thaw adds Freeze when an item gains Freeze. Read literally each of
    /// those is an infinite loop, and the game plainly does not hang, so the rule
    /// has to be that an ability fires once per originating event rather than
    /// once per event it can reach through its own consequences.
    ///
    /// A per-ability guard alone would not stop Moon Orb, whose two halves feed
    /// each other, so the set spans the whole chain and is emptied when the
    /// outermost dispatch returns. The same ability reacts again to the next
    /// genuine event.
    ///
    /// This is inference from the shipped cards, not a sourced rule.
    /// </summary>
    private readonly HashSet<(CardInstance, TCardAbility)> _reacting = new();

    private bool _guardReactions;

    /// <summary>
    /// Runs every ability listening for TTrigger whose filters accept this scope.
    ///
    /// The event is installed as ambient state for the duration, because the
    /// shipped code reads it out of the context struct rather than from a
    /// parameter: a Subject of TTargetCardTriggerSource resolves to "whatever
    /// caused this", and a value of TReferenceValueAttributeChange resolves to
    /// "by how much". It is saved and restored so a reaction raised from inside
    /// a reaction does not leave the outer one reading the inner one's event.
    /// </summary>
    internal void Notify<TTrigger>(TriggerScope scope, bool delayed = true)
        where TTrigger : TTriggerBase
    {
        if (!AnyoneListensFor(typeof(TTrigger))) return;
        // "When you Slow, slow something" is a legal pair of cards, and so is
        // "when you take damage, take damage", so the recursion is capped.
        //
        // The cap is deliberately far above the force-use one. Legitimate chains
        // nest several deep without looping -- a use applies burn, the burn is a
        // player attribute gain, a listener heals, the heal is another attribute
        // change -- and a cap of 8 was cutting real boards off mid-chain rather
        // than catching runaways.
        if (_notifyDepth >= 32)
        {
            // Named, because "something looped" is not actionable and "this
            // trigger looped" points straight at the pair of cards doing it.
            _coverage.Unsupported("trigger:depthLimit:" + typeof(TTrigger).Name, (scope.SourceCard ?? scope.SubjectCard)?.Name);
            return;
        }

        var outer = _event;
        var outerGuard = _guardReactions;
        var outermost = _notifyDepth == 0;
        var ambientSource = scope.SourceCard ?? scope.SubjectCard ?? scope.TargetCard;
        _event = scope.Event ?? (ambientSource is null ? null
            : scope.TargetCard is { } affected
                ? new EventWithTarget(ambientSource, OwnerOf(ambientSource), affected)
                : new EventWithSource(ambientSource, OwnerOf(ambientSource)));
        _guardReactions = true;
        _notifyDepth++;
        try
        {
            RunListeners(scope.Audience is { } side ? AudienceCards(side) : AllCards(),
                (ability, listener) =>
                    Flatten(ability.Trigger).OfType<TTrigger>().Any(trigger =>
                        TriggerMatches(trigger, listener, scope)),
                scope.SourceCard ?? scope.SubjectCard ?? scope.TargetCard,
                typeof(TTrigger).Name,
                delayed);
        }
        finally
        {
            _notifyDepth--;
            _event = outer;
            _guardReactions = outerGuard;
            if (outermost) _reacting.Clear();
        }
    }

    /// <summary>
    /// The "a card did X to Y" shape, which is most of them: OnCardPerformed
    /// Slow / Haste / Freeze / Burn / Poison / Shield / Heal / Regen / Damage /
    /// Reload / Destruction / OverHeal, and the four flying triggers.
    /// </summary>
    internal void NotifyCardPerformed<TTrigger>(CardInstance actor, CardInstance? affectedCard,
                                                Combatant? affectedPlayer)
        where TTrigger : TTriggerBase
        => Notify<TTrigger>(new TriggerScope
        {
            SubjectCard = actor,
            TargetCard = affectedCard,
            TargetPlayer = affectedPlayer,
        });

    /// <summary>
    /// Every trigger in the shipped assembly derives straight from TTriggerBase
    /// and declares its own Subject / Target / Source, with no intermediate base
    /// to cast to, so the filters are read reflectively and the lookup cached.
    /// The alternative is a switch naming all sixty-odd trigger types by hand.
    /// </summary>
    private readonly record struct TriggerShape(PropertyInfo? Subject, PropertyInfo? Target,
                                                PropertyInfo? Source);

    private readonly Dictionary<Type, TriggerShape> _triggerShapes = new();

    private TriggerShape ShapeOf(Type type)
    {
        if (_triggerShapes.TryGetValue(type, out var known)) return known;
        var shape = new TriggerShape(type.GetProperty("Subject"), type.GetProperty("Target"),
                                     type.GetProperty("Source"));
        _triggerShapes[type] = shape;
        return shape;
    }

    private bool TriggerMatches(TTriggerBase trigger, CardInstance listener, TriggerScope scope)
    {
        // "When you buy this": only the card taken hears it (Machine Learning upgrades your Cores).
        if (trigger is TTriggerOnCardSelected) return ReferenceEquals(listener, scope.SubjectCard);
        var shape = ShapeOf(trigger.GetType());
        // AfterTransform's Subject is left at its default, Self, on the one card that has it (Get Back In
        // There!, "when one of your items is ... transformed, Haste it"): read as a filter, the skill
        // would have to transform itself. What the trigger picks by is its Target, the new card.
        if (trigger is TTriggerOnCardAfterTransform)
            return FilterMatches(shape.Target?.GetValue(trigger), listener, scope.TargetCard, null);
        return FilterMatches(shape.Subject?.GetValue(trigger), listener,
                             scope.SubjectCard, scope.SubjectPlayer)
               && FilterMatches(shape.Target?.GetValue(trigger), listener,
                                scope.TargetCard, scope.TargetPlayer)
               && FilterMatches(shape.Source?.GetValue(trigger), listener,
                                scope.SourceCard, null)
               && PlainFiltersMatch(trigger, scope);
    }

    /// <summary>
    /// Resolves one of a trigger's targeting filters against the listener and
    /// asks whether the thing that happened is in the result. A filter that names
    /// nothing accepts anything; a filter that names something but was handed
    /// nothing to check it against cannot be satisfied, and stays quiet rather
    /// than firing wide.
    /// </summary>
    private bool FilterMatches(object? filter, CardInstance listener,
                               CardInstance? card, Combatant? player)
        => filter switch
        {
            null => true,
            TTargetCardBase wanted => card is not null && SubjectMatches(wanted, listener, card),
            TTargetPlayerBase wanted => player is not null && PlayerTargetMatches(wanted, listener, player),
            _ => true,
        };

    /// <summary>
    /// The filters that are plain fields rather than targeting queries. Only
    /// three triggers carry any. PreviousValue and CurrentValue are null on all
    /// ninety OnCardAttributeChanged in the database, so they are honoured but
    /// never actually decide anything.
    /// </summary>
    private bool PlainFiltersMatch(TTriggerBase trigger, TriggerScope scope) => trigger switch
    {
        TTriggerOnPlayerAttributeChanged changed =>
            scope.Event is EventPlayerAttributeChanged moved
            && changed.AttributeType == moved.AttributeType
            && DirectionMatches(changed.ChangeType, moved.IsGain),

        TTriggerOnCardAttributeChanged changed =>
            scope.Event is EventCardAttributeChanged moved
            && changed.AttributeChanged == moved.AttributeType
            && DirectionMatches(changed.ChangeType, moved.IsGain)
            && Compares(changed.PreviousValue, moved.PreviousValue)
            && Compares(changed.CurrentValue, moved.CurrentValue),

        TTriggerOnFightEnded ended =>
            (ended.CombatType is not { } type || type == _run.CombatType)
            && (ended.CombatOutcome is not { } outcome || outcome == scope.Outcome),

        TTriggerOnEncounterSelected selected => EncounterMatches(selected.Conditions, scope.Encounter),

        TTriggerOnCardUpgraded upgraded => !(upgraded.ExcludeFusion && scope.Fusion),

        TTriggerOnEncounterCardsDealt dealt => EncounterMatches(dealt.Conditions, scope.Encounter),

        TTriggerOnEncounterEntered entered => EncounterMatches(entered.Conditions, scope.Encounter),

        TTriggerOnEncounterExited exited => EncounterMatches(exited.Conditions, scope.Encounter),

        TTriggerOnPlayerDamaged damaged => damaged.ComparisonOperator switch
        {
            EComparisonOperator.Equal => scope.Amount == damaged.ComparisonAmount,
            EComparisonOperator.NotEqual => scope.Amount != damaged.ComparisonAmount,
            EComparisonOperator.GreaterThan => scope.Amount > damaged.ComparisonAmount,
            EComparisonOperator.LessThan => scope.Amount < damaged.ComparisonAmount,
            EComparisonOperator.GreaterThanOrEqual => scope.Amount >= damaged.ComparisonAmount,
            EComparisonOperator.LessThanOrEqual => scope.Amount <= damaged.ComparisonAmount,
            _ => true,
        },

        _ => true,
    };

    /// <summary>An encounter condition read against the chosen encounter: tags (Rewards Card, "when
    /// you visit a Merchant"; Operator Any, All or None), template id (an expedition ticket
    /// destroyed at its own expedition), card type, and And/Or of those.</summary>
    private bool EncounterMatches(object? condition, EncounterInfo? encounter)
    {
        if (condition is null) return true;
        if (encounter is null) return false;
        var type = condition.GetType();
        var negate = type.GetProperty("IsNot")?.GetValue(condition) is true;
        List<object> Inner() => (type.GetProperty("Conditions")?.GetValue(condition) as System.Collections.IEnumerable)?
            .Cast<object>().ToList() ?? new();
        switch (type.Name)
        {
            case "TCardConditionalAnd":
                return Inner().All(inner => EncounterMatches(inner, encounter));
            case "TCardConditionalOr":
                return Inner().Any(inner => EncounterMatches(inner, encounter));
            case "TCardConditionalId":
                var id = type.GetProperty("Id")?.GetValue(condition)?.ToString();
                return (Guid.TryParse(id, out var wantedId) && wantedId == encounter.TemplateId) != negate;
            case "TCardConditionalType":
                return (type.GetProperty("CardType")?.GetValue(condition)?.ToString() == encounter.CardType) != negate;
            case "TCardConditionalTier":
                // Treasure Map counts the Gold, Diamond and Legendary encounters you choose.
                var tiers = (type.GetProperty("Tiers")?.GetValue(condition) as System.Collections.IEnumerable)?
                    .Cast<object>().Select(t => t.ToString()).ToList() ?? new();
                return tiers.Contains(encounter.Tier) != negate;
            case "TCardConditionalTag":
                var wanted = (type.GetProperty("Tags")?.GetValue(condition) as System.Collections.IEnumerable)?
                    .Cast<object>().Select(t => t.ToString()!).ToList() ?? new();
                var hit = type.GetProperty("Operator")?.GetValue(condition)?.ToString() switch
                {
                    "All" => wanted.All(encounter.Tags.Contains),
                    "None" => !wanted.Any(encounter.Tags.Contains),
                    _ => wanted.Any(encounter.Tags.Contains),
                };
                return hit != negate;
            default:
                _coverage.Unsupported("encounterCondition:" + type.Name);
                return false;
        }
    }

    private static bool DirectionMatches(EAttributeChangeType wanted, bool isGain)
        => wanted == EAttributeChangeType.Any || (wanted == EAttributeChangeType.Gain) == isGain;

    private static bool Compares(TCardAttributeComparator? comparator, int value)
        => comparator is null || comparator.ComparisonOperator switch
        {
            EComparisonOperator.Equal => value == comparator.ComparisonValue,
            EComparisonOperator.NotEqual => value != comparator.ComparisonValue,
            EComparisonOperator.GreaterThan => value > comparator.ComparisonValue,
            EComparisonOperator.LessThan => value < comparator.ComparisonValue,
            EComparisonOperator.GreaterThanOrEqual => value >= comparator.ComparisonValue,
            EComparisonOperator.LessThanOrEqual => value <= comparator.ComparisonValue,
            _ => true,
        };

    /// <summary>
    /// A TTriggerOr holds several triggers and fires on any of them, and 47 cards
    /// carry one. Flattening it here is what makes "when you Slow or Freeze" hear
    /// both halves instead of neither.
    /// </summary>
    private static IEnumerable<TTriggerBase> Flatten(TTriggerBase? trigger)
    {
        switch (trigger)
        {
            case null:
                yield break;
            case TTriggerOr composite:
                foreach (var inner in composite.Triggers)
                    foreach (var flat in Flatten(inner))
                        yield return flat;
                yield break;
            default:
                yield return trigger;
                yield break;
        }
    }

    private bool PlayerTargetMatches(TTargetPlayerBase target, CardInstance listener,
                                     Combatant affected)
    {
        try
        {
            return target.GetTargets(Targeting(listener))
                         .Any(player => ReferenceEquals(player, affected));
        }
        catch (Exception)
        {
            _coverage.Unsupported("triggerPlayerTarget:" + target.GetType().Name, listener.Name);
            return false;
        }
    }

    // ---------------- attribute changes ----------------

    /// <summary>
    /// Announces a player attribute that moved.
    ///
    /// 163 of the 214 OnPlayerAttributeChanged in the database watch Health going
    /// down, which makes this the "when you take damage" hook; the rest watch
    /// Rage, Tempo, Burn and the run-level resources.
    ///
    /// Only discrete moves are announced. Aura contributions are recomputed from
    /// scratch every frame and are derived rather than changed, so folding them
    /// in would fire a burst of phantom gains and losses every 50ms.
    /// </summary>
    private void PlayerAttributeMoved(Combatant side, EPlayerAttributeType type,
                                      int before, int after, CardInstance? source)
    {
        if (before == after) return;
        _aurasStale = true;
        if (!AnyoneListensFor(typeof(TTriggerOnPlayerAttributeChanged))) return;

        Notify<TTriggerOnPlayerAttributeChanged>(new TriggerScope
        {
            SubjectPlayer = side,
            SourceCard = source,
            Event = new EventPlayerAttributeChanged(side, type, before, after, source!,
                                                    source is null ? side : OwnerOf(source)),
        });
    }

    /// <summary>
    /// Announces a card attribute that moved: an effect granting damage, ammo
    /// spent or reloaded, flight taken or lost, a timed status running out.
    ///
    /// The per-frame countdown of Slow, Freeze and Haste is deliberately not
    /// announced tick by tick -- "this loses Slow" means the slow ended, not that
    /// another 50ms of it elapsed -- so those announce once, on reaching zero.
    /// Flying is the most watched of these by a distance: 25 of the 90
    /// OnCardAttributeChanged in the database are about it.
    /// </summary>
    internal void CardAttributeMoved(CardInstance card, ECardAttributeType type,
                                     int before, int after, CardInstance? source)
    {
        if (before == after) return;
        _aurasStale = true;
        if (source is not null
            && !(ReferenceEquals(source, card) && type == ECardAttributeType.Ammo))
            RecordCardInteraction("card-attribute", source, card, after - before,
                                  type.ToString());
        if (!AnyoneListensFor(typeof(TTriggerOnCardAttributeChanged))) return;

        // The event's trigger source is the card that changed, not the card that changed it.
        // Headset ("when an item starts Flying, Haste it") hastes TTargetCardTriggerSource:
        // live, Weather Machine set Lightning Focuser flying and Headset hasted the Focuser,
        // with the Focuser as the event's TriggerSource. None of the 39 such triggers in the
        // data filters on Source. Of 180 such events in the recordings, 142 name as
        // TriggerSource a card whose attribute changed that frame or the one before (110 of
        // those changes made by another card); the rest are later shots of a multicast.
        var owner = OwnerOf(card);
        Notify<TTriggerOnCardAttributeChanged>(new TriggerScope
        {
            SubjectCard = card,
            SourceCard = source,
            Event = new EventCardAttributeChanged(card, type, before, after, card, owner),
        });
    }

    /// <summary>
    /// Gives each player side the hidden cards the real game runs with. Only one of
    /// the ten TCardPlayerEffect entries in the database is a combat mechanic rather
    /// than a run-level counter, and that one is the Rage keyword: an
    /// OnPlayerEnraged pair that clears Slow and Freeze off your board, and an
    /// aura worth 10% cooldown reduction while Enraged. Attaching it is what
    /// makes Enrage do anything.
    ///
    /// A monster board does not get it. Live, all 35 hero Enrages (Karnok, and
    /// Vanessa, Mak or Stelle on Inspired Rage, ghosts included) run a hidden
    /// card that puts +10 PercentCooldownReduction on that side's items in the
    /// Enrage frame, and the 15 items slowed or frozen then are cleared in the
    /// next. The three monsters that Enraged through Karst did it six times with
    /// no hidden card, no cooldown change, and the 5 slowed items ticking on.
    ///
    /// The seeded thresholds go on at the same time, so a board that never reads
    /// its monster record still has the defaults the tooltip states.
    /// </summary>
    private void AttachPlayerEffects()
    {
        foreach (var side in new[] { _player, _opponent })
        {
            if (side.RageMax is { } rageMax)
                side.Extra[EPlayerAttributeType.RageMax] = rageMax;
            if (side.EnragedDurationMaxMs is { } enraged)
                side.Extra[EPlayerAttributeType.EnragedDurationMax] = enraged;

            if (RunContext.BaseRageEffect is not { } template) continue;
            if (side.IsMonsterBoard) continue;
            if (side.Effects.Count > 0) continue;

            var tier = ((BazaarGameShared.Domain.Cards.Interfaces.IHasTierData)template)
                .Tiers.Keys.FirstOrDefault();
            side.Effects.Add(new CardInstance(template, tier, null, (EContainerSocketId)0)
            {
                Owner = side,
            });
        }
    }

    // ---------------- rage ----------------

    /// <summary>Reach 100 Rage to Enrage. Overridden per NPC by the monster record.</summary>
    private const int DefaultRageMax = 100;

    /// <summary>5000ms everywhere in the monster records; nothing else states it.</summary>
    private const int DefaultEnragedDurationMs = 5000;

    /// <summary>
    /// Karnok's resource, and the one keyword in this data that is almost
    /// entirely expressed as a card. The tooltip is the whole spec: "Reach 100
    /// Rage to become Enraged, removing Slow and Freeze from your items. When
    /// Enraged, your item cooldowns are reduced by 10%."
    ///
    /// Only the state machine is coded here -- fill the pool, flip Enraged, run
    /// the timer down, flip it back. Neither visible consequence is: the "Base
    /// Rage Effect" player-effect card in the database carries an OnPlayerEnraged
    /// ability that multiplies Slow and Freeze by zero across your board, and an
    /// aura that adds its Custom_0 (10) to PercentCooldownReduction while Enraged
    /// is above zero. Loading that card onto each player side (not a monster's,
    /// see AttachPlayerEffects) is what implements the keyword, the same way the
    /// item pool implements everything else.
    ///
    /// RageMax and EnragedDurationMax come off the monster record where there is
    /// one (100 and 5000ms almost everywhere, 50 on a few early NPCs); the
    /// constants above cover boards assembled by hand.
    /// </summary>
    internal void AddRage(Combatant side, int amount, CardInstance? source)
    {
        if (amount <= 0) return;
        // Rage stops at RageMax and stays there for the whole Enrage; the pool empties when
        // the Enrage ends, not when it starts. Four live Karnok fights show it: 96 + 6 lands on
        // 100, Enraged turns on in that frame, every Rage gain during the Enrage leaves it at
        // 100, and it drops to 0 in the frame the Enrage runs out (2500 ms later). The engine
        // used to empty the pool on Enraging and let it refill meanwhile, so the next Enrage
        // came early: reference Karnok's Rage gave 157 Rage in 25 s against the dummy, the
        // sandbox 290.
        //
        // You cannot become Enraged while you already are, which is the load-bearing half of
        // the mechanic: without it, Wildman's board enraged four times a second (Bagpipes gains
        // permanent cooldown reduction on every enrage, which grants more Rage).
        var max = Math.Max(1, side.GetAttributeValue(EPlayerAttributeType.RageMax) ?? DefaultRageMax);
        var rage = side.GetAttributeValue(EPlayerAttributeType.Rage) ?? 0;
        ApplyPlayerAttribute(side, EPlayerAttributeType.Rage, Math.Max(0, Math.Min(amount, max - rage)), source);

        if ((side.GetAttributeValue(EPlayerAttributeType.Enraged) ?? 0) > 0) return;
        if ((side.GetAttributeValue(EPlayerAttributeType.Rage) ?? 0) < max) return;
        Enrage(side, source);
    }

    private void Enrage(Combatant side, CardInstance? source)
    {
        var duration = side.GetAttributeValue(EPlayerAttributeType.EnragedDurationMax)
                       ?? DefaultEnragedDurationMs;
        side.Extra[EPlayerAttributeType.EnragedDuration] = Math.Max(_rules.FrameMs, duration);
        ApplyPlayerAttribute(side, EPlayerAttributeType.Enraged,
                             1 - (side.GetAttributeValue(EPlayerAttributeType.Enraged) ?? 0), source);
        Record("enrage", side, 0, "enrage", source);
        Notify<TTriggerOnPlayerEnraged>(new TriggerScope
        {
            SubjectPlayer = side,
            SourceCard = source,
        });
    }

    private void TickEnrage()
    {
        foreach (var side in new[] { _player, _opponent })
        {
            if ((side.GetAttributeValue(EPlayerAttributeType.Enraged) ?? 0) <= 0) continue;

            var left = side.Extra.GetValueOrDefault(EPlayerAttributeType.EnragedDuration)
                       - _rules.FrameMs;
            if (left > 0)
            {
                side.Extra[EPlayerAttributeType.EnragedDuration] = left;
                continue;
            }

            side.Extra[EPlayerAttributeType.EnragedDuration] = 0;
            ApplyPlayerAttribute(side, EPlayerAttributeType.Rage,
                                 -(side.GetAttributeValue(EPlayerAttributeType.Rage) ?? 0), null);
            ApplyPlayerAttribute(side, EPlayerAttributeType.Enraged,
                                 -(side.GetAttributeValue(EPlayerAttributeType.Enraged) ?? 0), null);
            Notify<TTriggerOnPlayerEnrageEnded>(new TriggerScope { SubjectPlayer = side });
        }
    }

    // ---------------- death, revival, and the end of the fight ----------------

    private readonly HashSet<Combatant> _deathAnnounced = new();

    /// <summary>
    /// Announces a side reaching zero, before the loop decides the fight is over.
    /// A listener is allowed to bring it back -- TActionPlayerReviveHeal is what
    /// the eight cards carrying this trigger exist for -- so the announcement is
    /// made once per death and armed again if the side comes back.
    /// </summary>
    private void AnnounceDeaths()
    {
        foreach (var side in new[] { _player, _opponent })
        {
            if (!side.IsDead) { _deathAnnounced.Remove(side); continue; }
            if (!_deathAnnounced.Add(side)) continue;
            // Death listeners must resolve before the frame-end winner check so
            // revive actions can bring the side back into the fight.
            Notify<TTriggerOnPlayerDied>(
                new TriggerScope { SubjectPlayer = side }, delayed: false);
        }
    }

    /// <summary>
    /// Heals a side that is already down. Overkill is not paid off first: a side
    /// at -400 revived for 100 comes back at 100, not at -300, which is the only
    /// reading under which the word "revive" means anything.
    /// </summary>
    internal void ReviveHeal(Combatant side, int amount)
    {
        if (amount <= 0) return;
        var before = side.Health;
        side.Health = Math.Min(side.EffectiveHealthMax, Math.Max(0, side.Health) + amount);
        Add(Ledger(side), "heal", side.Health - before);
        Record("heal", side, side.Health - before, "revive");
        PlayerAttributeMoved(side, EPlayerAttributeType.Health, before, side.Health, null);
    }

    /// <summary>The player's cards' CombatGains just before the fight's own "when a fight ends"
    /// abilities ran (null when nobody listens). The fight runs them, as the recorded fights were
    /// matched with them, but the run owns them: its own FightEnded runs them once more on the run's
    /// cards, so what the run keeps from the fight is taken from here. Safe's quest counted every fight
    /// twice (here and in the run), Tour Schedule and Treasure Map zero their count of quests completed
    /// in the fight here (RunSimulator.Fight). Read only; the fight goes on as without it.</summary>
    internal Dictionary<CardInstance, Dictionary<ECardAttributeType, int>>? GainsBeforeFightEnded { get; private set; }

    /// <summary>
    /// The outcome filter on OnFightEnded is per side: the same fight is a Win
    /// for one board and a Lose for the other, so dispatching to everyone with a
    /// single outcome would fire both halves of every pair of cards.
    /// </summary>
    private void NotifyFightEnded(EEndReason reason)
    {
        _fightOver = true;
        if (!AnyoneListensFor(typeof(TTriggerOnFightEnded))) return;
        GainsBeforeFightEnded = CardsOf(_player).ToDictionary(card => card, card => new Dictionary<ECardAttributeType, int>(card.CombatGains));

        foreach (var side in new[] { _player, _opponent })
        {
            var won = reason switch
            {
                EEndReason.OpponentDown => ReferenceEquals(side, _player),
                EEndReason.PlayerDown => ReferenceEquals(side, _opponent),
                EEndReason.MutualKnockout when _rules.MutualKnockoutGoesToPlayer => ReferenceEquals(side, _player),
                _ => (bool?)null,
            };
            // Post-fight rewards are outside the combat clock; there is no next
            // frame in which a delayed lane could release them.
            Notify<TTriggerOnFightEnded>(new TriggerScope
            {
                Audience = side,
                Outcome = won switch
                {
                    true => EVictoryCondition.Win,
                    false => EVictoryCondition.Lose,
                    null => EVictoryCondition.Draw,
                },
            }, delayed: false);
        }
    }

    // ---------------- destruction ----------------

    /// <summary>
    /// Takes a card out of play.
    ///
    /// ECardState has no Destroyed member -- Alive, Casting, Disabled,
    /// Transformed -- and Transformed is the state the game keeps a card in once
    /// it is no longer the card it was, so that is where a destroyed card lands.
    /// Everything that walks the board already skips any state but Alive, which
    /// is the behaviour that matters.
    ///
    /// DestroyImmunity is the Radiant attribute. An immune card is not destroyed
    /// and nothing is announced, because nothing happened.
    /// </summary>
    /// <summary>
    /// What a card turns into (TActionCardTransform): given the ability's raw spawn query and the
    /// card being transformed, the templates and tiers that replace it. The combat engine has no
    /// card catalogue of its own, so the caller that loaded GameData supplies this; without it a
    /// transform is recorded as unsupported, which is what the engine did before.
    /// </summary>
    public static Func<Newtonsoft.Json.Linq.JObject, CardInstance, Random, List<(TCardBase Template, ETier Tier)>>? TransformPicker;
    public static Dictionary<(Guid Card, string Ability), Newtonsoft.Json.Linq.JObject> TransformContexts = new();

    /// <summary>
    /// Replaces a card on the board for the rest of the fight. Live (10-18): Mak's Potion Potion
    /// became two Small Potions in its own two sockets; Virus turned a Small item on each board
    /// into a Virus. The replacements take the old card's sockets left to right.
    ///
    /// They also take the old card's cooldown progress: every live transform of a card with a
    /// cooldown (14, in both Virus fights and Potion Potion) starts the new card at the old
    /// card's elapsed milliseconds, counted after this frame's step (Calico 2550 of 6000 became a
    /// Virus at 2550 of 8000, Pesky Pete 7150 of 8000 at 7150). Where the new cooldown is the
    /// shorter, the elapsed share is kept instead, to the whole percent: the one such case, Mantis
    /// Shrimp at 4100 of 9000, became a Virus at 3680 of 8000 (46%). A card without a cooldown
    /// (Crypto) hands over nothing. The engine used to start every replacement from zero, which
    /// held the player's fresh Viruses back by up to a full cooldown in the Virus fights.
    /// </summary>
    /// <param name="copies">What TSpawnFilterTarget names, resolved by the shipped targeting (Copies); null
    /// asks the run layer's picker.</param>
    internal bool TransformCard(CardInstance target, CardInstance host, string? abilityId,
                                List<(TCardBase Template, ETier Tier)>? copies = null)
    {
        if (target.State != ECardState.Alive || target.LeftSocketId is not { } socket) return false;
        if (TransformPicker is null || abilityId is null
            || !TransformContexts.TryGetValue((host.Template.Id, abilityId), out var context))
        {
            _coverage.Unsupported("TActionCardTransform", host.Name);
            return false;
        }
        var picks = copies ?? TransformPicker(context, target, _random);
        if (picks.Count == 0) return false;
        var owner = OwnerOf(target);
        var elapsed = target.CooldownProgressMs;
        var oldCooldown = EffectiveCooldown(target, _rules.FrameMs);
        // "When you transform a Reagent" (The Tome of Yyahan, Vial Launcher, the Reagents Transformed
        // counter) asks for a Reagent among your cards, so the old card is the subject and is still
        // there when the trigger is matched; what it sets off runs on what the transform leaves
        // (Alembic's enchantments enchant the card to its left once transformed).
        Notify<TTriggerOnCardTransformed>(new TriggerScope { SubjectCard = target, SourceCard = host });
        if (target.State != ECardState.Alive) return false;
        target.State = ECardState.Transformed;
        owner.HandInventory.RemoveItem(target);
        var next = (int)socket;
        var made = new List<CardInstance>();
        foreach (var (template, tier) in picks)
        {
            if (next > 9) break;
            var instance = new CardInstance(template, tier, null, (EContainerSocketId)next) { Owner = owner };
            // A Tiny card's sockets only fit a Tiny replacement (not seen live).
            if (target.IsTiny) instance.Nudge(ECardAttributeType.Tiny, 1);
            if (!owner.HandInventory.AddItem(instance, (EContainerSocketId)next, true)) break;
            _spawns.Add(new SpawnSample(_nowMs / _rules.FrameMs, SideIndex(owner), next, instance.Name));
            var newCooldown = EffectiveCooldown(instance, _rules.FrameMs);
            if (oldCooldown > 0 && newCooldown > 0)
                instance.CooldownProgressMs = newCooldown >= oldCooldown
                    ? elapsed
                    : (int)Math.Round(100.0 * elapsed / oldCooldown) * newCooldown / 100;
            next += (int)instance.Size;
            made.Add(instance);
        }
        Record("transform", owner, picks.Count, target.Name, target);
        AbilitiesChanged();
        RebuildAuras();
        foreach (var instance in made)
            Notify<TTriggerOnCardAfterTransform>(new TriggerScope { SubjectCard = target, TargetCard = instance, SourceCard = host });
        return true;
    }

    /// <summary>
    /// "Transform into a copy of" a board card (TSpawnFilterTarget: Mirror and Green Screen the item to the
    /// left, 3D Printer, Quicksilver, Hologram Projector, Grabinator): the card the filter's own target
    /// resolves to, at its tier, or none. Null when the spawn names no such target. The run layer's picker
    /// has no host and took any card passing the target's conditions, wherever it stood.
    /// </summary>
    internal List<(TCardBase Template, ETier Tier)>? Copies(BazaarGameShared.Domain.Spawning.SpawningContexts.ITSpawnContext? spawn, CardInstance host)
    {
        if (spawn is not BazaarGameShared.Domain.Spawning.SpawningContexts.TSpawnContextQuery query) return null;
        var named = query.Groups.SelectMany(g => g.Filters.OfType<BazaarGameShared.Domain.Spawning.SpawnFilters.TSpawnFilterTarget>().Select(f => (g, f))).ToList();
        if (named.Count == 0) return null;
        return named.Where(n => PrerequisitesMet(n.g.Prerequisites, host))
            .SelectMany(n => ResolveCardTargets(n.f.Target, host, 1).OfType<CardInstance>().Where(c => c.State == ECardState.Alive).Take(1))
            .Select(c => (c.Template, c.Tier)).Take(1).ToList();
    }

    /// <summary>
    /// A destroyed card becomes others (Box of Fireworks' Firecrackers, Abducted Cow's Jerky): the
    /// wreck goes and the new cards, alive, take its sockets from the left, starting from zero. A Tiny
    /// Box makes one (its data's own second ability), so the count always fits.
    /// </summary>
    internal bool TransformDestroyed(CardInstance target, CardInstance host, string? abilityId, int? count)
    {
        if (target.State == ECardState.Transformed || target.LeftSocketId is not { } socket) return false;
        if (TransformPicker is null || abilityId is null || !TransformContexts.TryGetValue((host.Template.Id, abilityId), out var context))
        {
            _coverage.Unsupported("TActionCardTransformDestroyed", host.Name);
            return false;
        }
        var owner = OwnerOf(target);
        var room = (int)target.Size;
        // A count that is one of the card's attributes (Abducted Cow's Custom_0) is read here: the picker
        // evaluates the raw query, which has no card to read.
        if (count is { } fixedCount)
        {
            context = (Newtonsoft.Json.Linq.JObject)context.DeepClone();
            context["Limit"] = new Newtonsoft.Json.Linq.JObject { ["$type"] = "TFixedValue", ["Value"] = fixedCount };
        }
        var picks = TransformPicker(context, target, _random);
        if (picks.Count == 0) return false;
        target.State = ECardState.Transformed;
        owner.HandInventory.RemoveItem(target);
        var next = (int)socket;
        foreach (var (template, tier) in picks)
        {
            var instance = new CardInstance(template, tier, null, (EContainerSocketId)next) { Owner = owner };
            if ((int)instance.Size > room || next > 9) break;
            owner.HandInventory.AddItem(instance, (EContainerSocketId)next, true);
            _spawns.Add(new SpawnSample(_nowMs / _rules.FrameMs, SideIndex(owner), next, instance.Name));
            next += (int)instance.Size;
            room -= (int)instance.Size;
        }
        Record("transform", owner, picks.Count, target.Name, target);
        AbilitiesChanged();
        RebuildAuras();
        return true;
    }

    /// <summary>
    /// Who a random Freeze with no condition on its target picks. 48 random Freezes in the
    /// data are written that way, and the shipped targeting then draws from every item in the
    /// section. Live the items with no cooldown are left out: 264 such freezes in the
    /// recordings (Yeti Crab, Snow Wisp, Strawberries, Rainbow Potion...), none on an item
    /// without a cooldown, against 58 if the whole hand were in the draw. An item already
    /// frozen stays in it (4 such freezes live, 3.4 expected). Random Slows and Hastes write
    /// CooldownMax > 0 into the data themselves almost everywhere.
    ///
    /// Called only when the shipped draw took an item with no cooldown, to draw again among
    /// the ones that have one. Keeping a draw that came out clean and redrawing one that did
    /// not is still uniform over the items with a cooldown, and a fight that never draws such
    /// an item keeps the random stream it had.
    /// </summary>
    internal List<CardInstance> FreezeTargets(TTargetCardRandom target, CardInstance host, int count)
    {
        var qualifying = ResolveCardTargets(target, host, 1000).OfType<CardInstance>()
            .Where(HasCooldown).Distinct().ToList();
        return qualifying.OrderBy(_ => _random.Next()).Take(Math.Max(0, count)).ToList();
    }

    internal static bool HasCooldown(CardInstance card)
        => (card.GetAttributeValue(ECardAttributeType.CooldownMax) ?? 0) > 0;

    /// <summary>
    /// What a repair mends. The shipped targeting offers live cards only, and a repair is for
    /// the destroyed ones, so through it the sandbox's repairs always landed on whole cards
    /// and mended nothing. Live, all 7 repairs took destroyed cards, two at once where two
    /// were down (Recycler Bot bringing back a Stelle's Fire Bomb and Firecrackers, so they
    /// fired four times instead of once). So the destroyed cards are offered as if whole, and
    /// up to the count of those that qualify are taken: at random for a random target, all of
    /// them for a section.
    /// </summary>
    internal List<CardInstance> RepairTargets(TTargetCardBase target, CardInstance host,
                                              ITValue? countValue)
    {
        var broken = AllCards().Where(card => card.State == ECardState.Disabled).ToList();
        if (broken.Count == 0) return new List<CardInstance>();
        foreach (var card in broken) card.State = ECardState.Alive;
        List<CardInstance> qualifying;
        try
        {
            qualifying = ResolveCardTargets(target, host, 1000).OfType<CardInstance>()
                .Where(broken.Contains).Distinct().ToList();
        }
        finally
        {
            foreach (var card in broken) card.State = ECardState.Disabled;
        }
        if (target is not TTargetCardRandom) return qualifying;
        var count = countValue is null ? 1 : Whole(ResolveValue(countValue, host));
        return qualifying.OrderBy(_ => _random.Next()).Take(Math.Max(0, count)).ToList();
    }

    internal bool DestroyCard(CardInstance card, CardInstance? source)
    {
        if (card.State != ECardState.Alive) return false;
        if ((card.GetAttributeValue(ECardAttributeType.DestroyImmunity) ?? 0) > 0) return false;

        Notify<TTriggerOnBeforeCardDestroyed>(new TriggerScope
        {
            SubjectCard = card,
            SourceCard = source,
            TargetCard = card,  // Grabinator turns into the card it destroys (TTargetCardTriggerTarget)
        });
        // 33 cards react to their own impending destruction, and some of them
        // destroy or disable something in turn, so the state is re-read.
        if (card.State != ECardState.Alive) return false;

        card.State = ECardState.Transformed;
        Record("destroy", OwnerOf(card), 0, card.Name, card);
        return true;
    }

    private void Execute(ITAction action, CardInstance host, bool isCrit = false,
                         long useId = 0)
        => ActionExecutor.Execute(this, _run, _coverage, _random, action, host,
                                  isCrit, useId);

    /// <summary>
    /// The event currently being reacted to, if any.
    ///
    /// The shipped targeting and value code reads this: TTargetCardTriggerSource
    /// resolves to "the card that caused this", and TReferenceValueAttributeChange
    /// resolves to "by how much it changed". Neither can work from the host card
    /// alone. It is held as ambient state rather than threaded through twenty
    /// signatures because that is also how the game supplies it -- every context
    /// struct takes it as a third field.
    /// </summary>
    private ITriggerEvent? _event;

    internal TargetingContext Targeting(CardInstance host) => new(_run, host, _event);
    private ValueContext Values(CardInstance host) => new(_run, host, _event);
    private PrereqContext Prereqs(CardInstance host) => new(_run, host, _event);

    /// <summary>
    /// A resolved value as the whole number an attribute holds: truncated, not rounded. The
    /// shipped code already rounds (half away from zero) where a modifier says ShouldRound;
    /// where it says not to, the fraction is dropped. Arcade Machine's "+1 Multicast per 10
    /// Tempo" is Tempo x 0.1 unrounded and stayed at +0 on 9 Tempo live, where rounding gave
    /// +1 from 5. The data agrees: 15 percentage auras multiply by 0.0100001 instead of 0.01,
    /// which only matters if the result is truncated.
    /// </summary>
    internal static int Whole(float value) => (int)value;

    /// <summary>
    /// What a modifier adds to an attribute it is applied to. A Multiply factor is not cut to a
    /// whole number first; the product is. Live, Karst ("your Enrage lasts half as long",
    /// Multiply 0.5) leaves its side an EnragedDurationMax of 2500 out of 5000. With the factor
    /// truncated that was 0, and Great Eagle's "Flying weapons deal x1.5" was x1 (x2 while the
    /// factor was rounded, before 10-19).
    /// </summary>
    internal static int ModifierDelta(EAttributeModifierOperation operation, int current, float value) => operation switch
    {
        EAttributeModifierOperation.Add => Whole(value),
        EAttributeModifierOperation.Subtract => -Whole(value),
        EAttributeModifierOperation.Multiply => (int)(current * (double)value) - current,
        // The data's only AdditiveMultiply are seven player Max Health auras, each a fraction (Custom_0 x 0.01): live, Growth
        // Spurt's 10 gives 7900 x 1.1 = 8690 at level 16, Belt's 40 gives 8730 x 1.4 = 12222 (164 of 164 S20 boards with one
        // alone fit it). Read as a whole percent (current x Whole(0.4) / 100) every one of them added 0. The fraction is a
        // single-precision 40 x 0.01 = 0.39999998: taken as it is, 8730 x it is 3491.9998 and Belt's board lost a point, so
        // it is rounded to six places first.
        EAttributeModifierOperation.AdditiveMultiply => (int)Math.Floor(current * Math.Round((double)value, 6) + 1e-6),
        _ => 0,
    };

    /// <summary>
    /// A card-attribute reference without a Target reads the card being changed, not the
    /// card doing the changing: Eagle Sigil's "your items gain Damage equal to their Crit
    /// Chance" (its enchant text says "their"). Live, on Enrage it lifted Wrist Blade's
    /// Damage 176 to 556 with Wrist Blade at 380 Crit Chance; the sigil itself has none.
    /// Streaming Setup's "equal to their value" auras are written the same way. The shipped
    /// value code returns the default (0) for a missing Target, so the reference is read as
    /// TTargetCardSelf against the target card instead. Its Modifier is still the source's: Clean Storefront's "your Heal
    /// items gain Heal equal to N times their value" reads N, its own Custom_0, through TTargetCardSelf. Read on the
    /// healed card, Kicks (Custom_0 40, value 16) healed for 640 more, live 16 x 8; Whistling Glaive 1200, live 12 x 4.
    /// </summary>
    internal static TReferenceValueCardAttribute? TargetCardRead(ITValue? value)
        => value is TReferenceValueCardAttribute { Target: null } reference ? reference : null;

    internal float ResolveForTarget(TReferenceValueCardAttribute reference, CardInstance host, CardInstance target)
    {
        try
        {
            float value = target.GetAttributeValue(reference.AttributeType) ?? reference.DefaultValue;
            return reference.Modifier?.GetModifiedValue(value, Values(host)) ?? value;
        }
        catch (Exception)
        {
            _coverage.Unsupported("value:" + reference.GetType().Name, host.Name);
            return 0f;
        }
    }

    /// <summary>War Almanac reads each recipient's unscaled Damage, while its
    /// percentage modifier still reads Custom_0 from the skill that applies it.</summary>
    internal float ResolveUnscaledForTarget(TReferenceValueCardAttributeUnscaled reference,
                                            CardInstance host, CardInstance target)
    {
        var value = target.GetUnscaledAttributeValue(reference.AttributeType) ?? reference.DefaultValue;
        return reference.Modifier?.GetModifiedValue(value, Values(host)) ?? value;
    }

    internal float ResolveValue(ITValue? value, CardInstance host)
    {
        if (value is null) return 0f;
        try
        {
            return value.GetValue(Values(host));
        }
        catch (Exception)
        {
            _coverage.Unsupported("value:" + value.GetType().Name, host.Name);
            return 0f;
        }
    }

    internal float ResolveReference(ITReferenceValue? value, CardInstance host)
    {
        if (value is null) return 0f;
        try
        {
            return value.GetValue(Values(host));
        }
        catch (Exception)
        {
            _coverage.Unsupported("refValue:" + value.GetType().Name, host.Name);
            return 0f;
        }
    }

    internal List<ICard> ResolveCardTargets(TTargetCardBase? target, CardInstance host,
                                            uint? numberOfAllowedTargets = null)
    {
        if (target is null) return new List<ICard>();
        try
        {
            return target.GetTargets(Targeting(host), numberOfAllowedTargets);
        }
        catch (Exception)
        {
            _coverage.Unsupported("target:" + target.GetType().Name, host.Name);
            return new List<ICard>();
        }
    }

    internal List<IPlayerRef> ResolvePlayerTargets(TTargetPlayerBase? target, CardInstance host)
        => new();
}

/// <summary>Placeholder so the executor signature stays stable.</summary>
public interface IPlayerRef { }
