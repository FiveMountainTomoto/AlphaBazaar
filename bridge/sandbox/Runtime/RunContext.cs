using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Events;
using BazaarGameShared.Domain.Game;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Runs;

namespace BazaarSandbox.Runtime;

/// <summary>
/// Minimal IRun so the shipped targeting/conditional/value code has the ambient
/// context it expects. PublishEvent is the hook the game uses to broadcast
/// state changes, so we forward it into our own trigger dispatcher.
/// </summary>
public sealed class RunContext : IRun
{
    private sealed class RandomSeedManager(Random random, RunContext run) : ISeedManager
    {
        public double GetDouble() { run.RandomDraws++; return random.NextDouble(); }
        public int GetNumber() { run.RandomDraws++; return random.Next(); }
        public float GetNumber(float maxValue) { run.RandomDraws++; return (float)(random.NextDouble() * maxValue); }
        public float GetNumber(float minValue, float maxValue)
        {
            run.RandomDraws++;
            return minValue + (float)(random.NextDouble() * (maxValue - minValue));
        }
        public int GetNumber(int maxValue) { run.RandomDraws++; return random.Next(maxValue); }
        public int GetNumber(int minValue, int maxValue) { run.RandomDraws++; return random.Next(minValue, maxValue); }

        public T SelectRandomItem<T>(List<T> items, Func<T, double> weightSelector)
        {
            run.RandomDraws++;
            if (items.Count == 0) throw new InvalidOperationException("cannot select from an empty list");
            var weights = items.Select(item => Math.Max(0, weightSelector(item))).ToArray();
            var total = weights.Sum();
            if (total <= 0) return items[random.Next(items.Count)];
            var roll = random.NextDouble() * total;
            for (var i = 0; i < items.Count; i++)
            {
                roll -= weights[i];
                if (roll <= 0) return items[i];
            }
            return items[^1];
        }
    }

    private ISeedManager? _seedManager;
    public Guid GameModeId { get; init; } = Guid.Empty;
    public Version DataVersion { get; init; } = new(1, 0, 0);
    public uint Day { get; set; } = 10;
    public uint Hour { get; set; } = 1;
    public EPlayMode PlayMode => EPlayMode.Unranked;

    public Combatant Player = null!;
    public Combatant Opponent = null!;

    public bool SandstormActive;

    /// <summary>
    /// PVE against an NPC board, PVP against another player's. Only OnFightEnded
    /// filters on it, and 14 of its 41 uses do.
    /// </summary>
    public ECombatType CombatType
        => Opponent is { IsMonsterBoard: true } ? ECombatType.PVE : ECombatType.PVP;

    /// <summary>
    /// The Rage keyword ships as a card ("Base Rage Effect") rather than as
    /// engine code, so every combatant needs a copy of it; see
    /// CombatEngine.AddRage. It is parked here as a static rather than threaded
    /// through the dozen places a fight is set up because there is exactly one
    /// card database per process and every fight in that process reads it.
    /// </summary>
    public static TCardBase? BaseRageEffect;

    /// <summary>The 10-second visual countdown that precedes the first strike.</summary>
    public bool SandstormWarned;
    public Action<IGameEvent>? EventSink;

    public ISeedManager SeedManager => _seedManager!;
    public ISeedManager? GetSeedManager() => _seedManager;
    internal void SetRandom(Random random) => _seedManager = new RandomSeedManager(random, this);

    /// <summary>Draws through the seed manager and events published, so the engine can tell
    /// an aura fold that touched either (see CombatEngine.RebuildAuras).</summary>
    internal long RandomDraws, EventsPublished;
    public IPlayer GetPlayer() => Player;
    public IPlayer? GetOpponent() => Opponent;
    /// <summary>Between fights: what the player is choosing from (a merchant's shelf), for the
    /// "SelectionSet" target section (Lucky Clover upgrades shelf items, Merchant Club discounts one).</summary>
    public IRunState? State { get; set; }
    public IRunState? GetCurrentState() => State;
    public bool HasVisitedEncounter(Guid encounterId) => false;
    public bool IsSandstormActive() => SandstormActive;
    public void PublishEvent<TEvent>(TEvent @event) where TEvent : IGameEvent
    {
        EventsPublished++;
        EventSink?.Invoke(@event);
    }
    public void UpdateCombatStats(InstanceId instanceId, ECardStats type, int value) { }
}

/// <summary>The cards on offer, as the shipped targeting reads a run's current state.</summary>
public sealed class SelectionState(IReadOnlyList<ICard> cards, ICard? encounter = null) : IRunState
{
    public IEnumerable<ICard> GetCardsInSelectionSet() => cards;
    public ICard? GetCurrentEncounter() => encounter;
}

/// <summary>The encounter whose page is open, as the shipped conditions read one (a package sold at its
/// merchant: TRunConditionalCurrentEncounter).</summary>
public sealed class EncounterCard(Guid id, string name, ECardType type, ETier tier, HashSet<ECardTag> tags, HashSet<EHero> heroes) : ICard
{
    private readonly InstanceId _instanceId = new($"enc_{id}");
    public Guid TemplateId => id;
    public HashSet<EHero> Heroes => heroes;
    public HashSet<EHiddenTag> HiddenTags { get; } = new();
    public string Name => name;
    public ECardSize Size => ECardSize.Medium;
    public HashSet<ECardTag> Tags => tags;
    public ETier Tier => tier;
    public ECardType Type => type;
    public IPlayer? Owner { get; set; }
    public EContainerSocketId? LeftSocketId { get; set; }
    public EInventorySection? Section { get; set; }
    public ECardState State { get; set; } = ECardState.Alive;
    public InstanceId GetInstanceId() => _instanceId;
    public int? GetAttributeValue(ECardAttributeType type) => null;
    public int? GetUnscaledAttributeValue(ECardAttributeType type) => null;
    public bool TryGetAttributeValue(ECardAttributeType type, out int? value) { value = null; return false; }
    public ETier GetNextTier() => tier;
    public IEnumerable<BazaarGameShared.Domain.Effect.TCardAbility> GetActiveAbilities() => Array.Empty<BazaarGameShared.Domain.Effect.TCardAbility>();
    public ITCard? GetTemplate() => null;
}
