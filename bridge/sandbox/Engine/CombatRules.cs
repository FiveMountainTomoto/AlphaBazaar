namespace BazaarSandbox.Engine;

/// <summary>
/// Combat constants, split by how well each one is known.
///
/// SOURCED - documented on the community wiki and reproduced here:
///   Burn resolves twice per second and deals damage equal to its stacks.
///   Holding any Shield halves that tick's burn damage; the halved damage then
///   goes through the normal pipeline, so it still eats Shield before Health.
///   (Live frames refine this: once half the tick is more than the Shield, the
///   stacks the Shield did not cover hit Health unhalved. See TickDamageOverTime.)
///   Poison resolves once per second, deals damage equal to its stacks, does
///   not decay, and bypasses Shield entirely.
///   Regeneration and Poison settle on the same one-second clock as separate
///   adjustments. Neither decays, and neither consumes the other's stacks.
///   Non-lifesteal, non-regen healing removes Burn and Poison equal to 5% of
///   the heal. Lifesteal and regeneration do not cleanse. (Live frames add: at
///   least one stack, and the stacks left rounded half to even; see Heal.)
///   Shield blocks direct damage one for one.
///   The sandstorm begins 30 seconds into a fight.
///
/// EMPIRICALLY OBSERVED - frame-stepped live footage, audited 2026-08-20:
///   The sandstorm damage ramp. The client never learns these numbers: the
///   CombatSimEventSandstormStarted network message carries a zero-length
///   payload, so the client only plays a visual while the server applies the
///   damage. game_modes in GameData.db has no sandstorm fields either. Footage
///   from build 1.0.9173 shows ten 1-damage hits, then 3/5/7/... damage, with
///   five hits at 250ms, five at 200ms, and a 150ms floor thereafter.
/// </summary>
public sealed record CombatRules
{
    public const int DefaultFrameMs = 50;
    public int FrameMs { get; init; } = DefaultFrameMs;
    public int MulticastDelayMs { get; init; } = 250;
    public int MaxCombatMs { get; init; } = 120_000;

    /// <summary>
    /// Haste never runs an item faster than one use per this many milliseconds.
    /// Live, a 1-second item under Haste still advances 50ms a frame (543 of 543
    /// frames) and a 2-second one 100ms, the full double speed. Nothing between 1
    /// and 2 seconds was hasted in the recordings, so whether a 1.5-second item
    /// gets 75ms or the full 100ms is not measured; this takes the 1-second cap.
    /// </summary>
    public int MinHastedCycleMs { get; init; } = 1_000;

    /// <summary>
    /// Out-of-combat dispatch (RunSim/RunPhase.cs): the run's start-of-day, start-of-hour,
    /// fight-ended, sold, purchased and encounter-selected triggers run through this engine on a
    /// board built from the run. Stash cards listen too, each ability and aura gated by its
    /// ActiveIn (HandOnly, StashOnly, HandAndStash); upgrades and card spawns, which the run owns,
    /// are handed back as RunRequests. Off in fights, so combat is untouched.
    /// </summary>
    public bool RunPhase { get; init; }

    /// <summary>
    /// Who takes a fight in which both sides are down at the same frame end. The
    /// game gives it to the player: its result has no draw (CombatSim.Winner is
    /// Player or Opponent), and in the one live double kill (232221#2) both sides
    /// took the frame's sandstorm, only the opponent's death was announced, and the
    /// player won at -6 against -10. reference worker gives the player the fight
    /// even when the player ends lower (-14 against -9). Off by default, so a
    /// double kill stays a draw where the sandbox measures board strength and the
    /// seat should not count as a win (tournament, sweep); real-fight and the run
    /// simulator, which re-create the game, turn it on.
    /// </summary>
    public bool MutualKnockoutGoesToPlayer { get; init; }

    // ---- sourced ----
    public int BurnIntervalMs { get; init; } = 500;
    public bool ShieldHalvesBurn { get; init; } = true;
    public int PoisonIntervalMs { get; init; } = 1_000;
    public bool PoisonBypassesShield { get; init; } = true;
    public int RegenIntervalMs { get; init; } = 1_000;

    /// <summary>
    /// Burn decays 3% of its current stacks per resolution, rounded down, never
    /// less than 1. The community wiki instead says burn loses exactly one
    /// stack per resolution (10 burn would then total 10+9+...+1 = 55); that
    /// reading is not what the game does, and survives only as a comparison
    /// mode behind --burn-decay flat.
    ///
    /// The two agree exactly at 66 stacks or fewer, because 3% rounded down is 1
    /// there. Past that the difference is dimensional rather than numeric: -1
    /// makes total burn damage grow quadratically with stacks while 3% keeps it
    /// linear, so a 300-stack burn deals 45150 under -1 and 10864 under 3%.
    /// </summary>
    public bool BurnDecayIsPercent { get; init; } = true;
    public int BurnDecayFlat { get; init; } = 1;
    public int BurnDecayPercent { get; init; } = 3;

    public int BurnDecayFor(int stacks) => BurnDecayIsPercent
        ? Math.Max(1, stacks * BurnDecayPercent / 100)
        : BurnDecayFlat;
    public int HealCleansePercent { get; init; } = 5;
    /// <summary>
    /// Crit. A card with CritChance rolls once per complete use. The same result
    /// applies to every scalable payload in that use: damage, healing, shielding,
    /// burn, poison and regeneration. Each payload adds its matching *Crit bonus
    /// to the common CritBaseBonusPercent. The authoritative replays explicitly
    /// mark critical healing and shielding, so limiting this to weapon damage is
    /// not compatible with the current server frames.
    /// </summary>
    /// <summary>
    /// Tempo. The rate is not an attribute on any card and not in game_modes; it
    /// is stated in the tooltips table keyword: "You gain 1 Tempo per second.
    /// Tempo can be spent by items and skills for bonus effects."
    /// </summary>
    public bool TempoEnabled { get; init; } = true;
    public int TempoGainCooldownMs { get; init; } = 1000;
    public int TempoGainPerTick { get; init; } = 1;

    public bool CritEnabled { get; init; } = true;
    public int CritBaseBonusPercent { get; init; } = 100;

    public int SandstormWarningMs { get; init; } = 20_000;
    public int SandstormDamageStartMs { get; init; } = 30_000;

    // ---- empirically observed (1.0.9173 live footage) ----
    public int SandstormBaseTickFrames { get; init; } = 5;
    public int SandstormTickFrameDecrement { get; init; } = 1;
    public int SandstormTickFrameFloor { get; init; } = 3;
    public int SandstormTickStepHits { get; init; } = 5;
    public int SandstormBaseDamage { get; init; } = 1;
    public int SandstormFlatDamageHits { get; init; } = 10;
    public int SandstormDamageScalar { get; init; } = 2;

    public string Describe() =>
        $"frame={FrameMs}ms multicastDelay={MulticastDelayMs}ms "
        + $"max={MaxCombatMs / 1000}s | "
        + $"SOURCED burn={BurnIntervalMs}ms(shieldHalves+absorbs) "
        + $"poison/regen={PoisonIntervalMs}ms(separate, poisonBypassesShield) "
        + $"healCleanse={HealCleansePercent}%(no lifesteal/regen) "
        + $"crit={(CritEnabled ? "on(+" + CritBaseBonusPercent + "%)" : "off")} "
        + $"tempo={(TempoEnabled ? TempoGainPerTick + "/" + TempoGainCooldownMs + "ms" : "off")} | "
        + $"sandstorm@{SandstormDamageStartMs / 1000}s | "
        + $"OBSERVED sandstormRamp(1x{SandstormFlatDamageHits},+{SandstormDamageScalar}; "
        + $"tick={SandstormBaseTickFrames}->{SandstormTickFrameFloor}f/{SandstormTickStepHits}hits) "
        + $"| burnDecay={(BurnDecayIsPercent ? BurnDecayPercent + "%" : "-" + BurnDecayFlat)}";
}
