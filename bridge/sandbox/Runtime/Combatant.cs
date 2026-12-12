using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;

namespace BazaarSandbox.Runtime;

public sealed class Inventory : IPlayerInventory
{
    private SocketedContainer _container = new();
    SocketedContainer IPlayerInventory.Container
    {
        get => _container;
        set => _container = value;
    }
    public SocketedContainer Container => _container;

    public readonly List<CardInstance> Cards = new();

    public void ActivateItem(ISocketable item) { }

    public bool AddItem(ISocketable card, EContainerSocketId socketId, bool activateItem)
    {
        if (card is not CardInstance instance) return false;
        instance.LeftSocketId = socketId;
        _container.Sockets[(int)socketId] = instance;
        // A Medium/Large card occupies its trailing sockets too, so neighbour
        // lookups (adjacent, left-of, right-of) land on the right card.
        for (var i = 1; i < (int)instance.Size; i++)
        {
            var index = (int)socketId + i;
            if (index < SocketedContainer.SocketCount) _container.Sockets[index] = instance;
        }
        Cards.Add(instance);
        return true;
    }

    public bool HasSpaceForCard(ISocketable card) => true;

    public bool RemoveItem(ISocketable item)
    {
        if (item is not CardInstance instance) return false;
        for (var i = 0; i < SocketedContainer.SocketCount; i++)
            if (ReferenceEquals(_container.Sockets[i], instance))
                _container.Sockets[i] = null;
        return Cards.Remove(instance);
    }

    public List<ICard> GetItems() => Cards.Cast<ICard>().ToList();
    public IEnumerable<ICard> GetItemsAsEnumerable() => Cards;
}

public sealed class Combatant : IPlayer
{
    public ECombatantId CombatantId { get; init; }
    public EHero Hero { get; init; } = EHero.Common;
    public string Label { get; init; } = "";

    public Inventory HandInventory { get; } = new();
    public Inventory StashInventory { get; } = new();
    public Inventory SocketInventory { get; } = new();

    public IPlayerInventory Hand => HandInventory;
    public IPlayerInventory Stash => StashInventory;
    public IPlayerInventory Socket => SocketInventory;

    public readonly List<CardInstance> Skills = new();

    /// <summary>
    /// Hidden player-effect cards. The database ships the Rage keyword as one of
    /// these ("Base Rage Effect"), so it takes part in aura folding and trigger
    /// dispatch exactly like a skill, but it is not on the board and must not
    /// show up in a board dump or take a slot.
    /// </summary>
    public readonly List<CardInstance> Effects = new();

    /// <summary>Built from an NPC record rather than assembled by hand.</summary>
    public bool IsMonsterBoard;

    /// <summary>
    /// Rage thresholds. The monster records carry both (RageMax 100, sometimes
    /// 50; EnragedDurationMax 5000ms everywhere); a hand-built board gets the
    /// engine defaults.
    /// </summary>
    public int? RageMax;
    public int? EnragedDurationMaxMs;

    public int HealthMax;
    public int Health;
    public int Shield;
    public int Burn;
    public int Poison;
    public int Regen;

    /// <summary>TheDragons' resource. Gained on a timer, spent by ability costs.</summary>
    public int Tempo;

    /// <summary>Fractional carry so per-second effects stay exact at 50ms steps.</summary>
    public float BurnCarry, PoisonCarry, RegenCarry;

    /// <summary>Persistent in-combat player attributes (rage, tempo, ...).</summary>
    public readonly Dictionary<EPlayerAttributeType, int> Extra = new();

    /// <summary>Per-frame player aura contributions, rebuilt every frame.</summary>
    public readonly Dictionary<EPlayerAttributeType, int> AuraExtra = new();

    public bool IsDead => Health <= 0;

    /// <summary>
    /// Max Health as it stands: the side's own (HealthMax, what actions and the run move) plus its player
    /// auras' (AuraExtra: Belt, Large Appetites, Pawn Shop, Brawler...). Live, a board's fight-start HealthMax
    /// already has them: Large Appetites (Silver, +500) on a level-3 board shows 1090 = 550 + 500 + 40, and
    /// the bare 550 where its condition fails. The engine used to read HealthMax alone, so every own aura
    /// was dropped (the player) or carried only in the snapshot's number (a ghost).
    /// </summary>
    public int EffectiveHealthMax => Math.Max(1, HealthMax + AuraExtra.GetValueOrDefault(EPlayerAttributeType.HealthMax));

    /// <summary>Regeneration as it stands: own plus player auras (Regenerative, Soul Ring, Healthy Lifestyle...).
    /// Live, Regenerative (Silver, 20) on a board with no other regeneration shows HealthRegen 20.</summary>
    public int EffectiveRegen => Math.Max(0, Regen + AuraExtra.GetValueOrDefault(EPlayerAttributeType.HealthRegen));

    /// <summary>The aura Max Health the side's Health has been brought along with (CombatEngine, in a fight).</summary>
    internal int AuraHealthMaxApplied;

    /// <summary>
    /// One step of solving the side's own Max Health and regeneration for what a snapshot shows with its auras
    /// folded (null: that one is left as it is). A snapshot (a pool's board, a recorded fight, a replay) has the
    /// auras in its numbers, so taking them as the side's own counts them twice once the auras fold. Called after
    /// each fold until it returns false. The step is the difference over the response: multipliers make one point
    /// of the own value several of the total (Belt, Growth Spurt and Hunter's Pack together x2.7 on an S20 board),
    /// and moved by the bare difference such a solve overshoots and swings ever wider. The response is measured
    /// between steps (secant), first estimated as total / own, which is at least the true one.
    /// </summary>
    internal bool MoveBasesToward(int? healthMax, int? regen)
    {
        var moved = false;
        if (healthMax is { } wantMax && EffectiveHealthMax != wantMax)
        {
            var next = Math.Max(1, HealthMax + Step(wantMax, HealthMax, EffectiveHealthMax, ref _maxSolve));
            moved |= next != HealthMax;
            HealthMax = next;
        }
        if (regen is { } wantRegen && EffectiveRegen != wantRegen)
        {
            var next = Math.Max(0, Regen + Step(wantRegen, Regen, EffectiveRegen, ref _regenSolve));
            moved |= next != Regen;
            Regen = next;
        }
        return moved;
    }

    private (int Want, int Own, int Total, int Step)? _maxSolve, _regenSolve;

    /// <summary>The next move of the own value; 0 once it would only swing between the two values around one no own value gives
    /// (a multiplier's rounding), where it stays.</summary>
    private static int Step(int want, int own, int total, ref (int Want, int Own, int Total, int Step)? last)
    {
        double response = own > 0 && total > own ? (double)total / own : 1;
        if (last is { } l && l.Want == want && l.Own != own && (total - l.Total) / (double)(own - l.Own) is var slope && slope >= 0.5)
            response = slope;
        var step = (int)Math.Round((want - total) / Math.Clamp(response, 0.5, 64));
        if (step == 0) step = Math.Sign(want - total);
        if (Math.Abs(step) == 1 && last is { } p && p.Want == want && p.Step == -step) step = 0;
        last = (want, own, total, step);
        return step;
    }

    public int? GetAttributeValue(EPlayerAttributeType attrType)
    {
        FoldReads.Current?.Read(this, attrType);
        return Layered(attrType);
    }

    private int? Layered(EPlayerAttributeType attrType) => attrType switch
    {
        EPlayerAttributeType.Health => Health,
        EPlayerAttributeType.HealthMax => EffectiveHealthMax,
        EPlayerAttributeType.Shield => Shield,
        EPlayerAttributeType.Burn => Burn,
        EPlayerAttributeType.Poison => Poison,
        EPlayerAttributeType.HealthRegen => EffectiveRegen,
        // A pool, as Health: the data's only Tempo auras (A to G Minor) are "Tooltip Handling", display-only
        // (CombatEngine.DisplayOnly); live Tempo is 0 at the start on 97 of 97 C Minor boards.
        EPlayerAttributeType.Tempo => Tempo,
        _ => Sum(attrType),
    };

    private int? Sum(EPlayerAttributeType type)
    {
        var found = false;
        var total = 0;
        if (Extra.TryGetValue(type, out var e)) { total += e; found = true; }
        if (AuraExtra.TryGetValue(type, out var a)) { total += a; found = true; }
        // The server has every player at Enraged 0; "while you are not Enraged" (Double-Bladed Knife's 100 Crit Chance,
        // live on 29 of 32 copies at the fight's start) compares with it, and met no value here.
        return found ? total : type == EPlayerAttributeType.Enraged ? 0 : null;
    }

    public int? GetUnscaledAttributeValue(EPlayerAttributeType attrType)
        => GetAttributeValue(attrType);

    public IEnumerable<ICard> GetSkills() => Skills;

    public IEnumerable<CardInstance> BoardCards => HandInventory.Cards;

    /// <summary>
    /// Effects bound to a board socket rather than to an item: Jules' Cooler and Stove, The
    /// Dragons' Notes. They live in the player's Socket inventory, which is where the shipped
    /// targeting looks for them, and keep the socket as LeftSocketId: TTargetCardOccupying
    /// resolves to whatever item covers that socket in the Hand, so an aura or trigger on the
    /// effect follows the socket, not the item that started the fight there.
    /// </summary>
    public IEnumerable<CardInstance> SocketEffects => SocketInventory.Cards;

    public void AddSocketEffect(CardInstance effect, EContainerSocketId socket)
    {
        effect.Owner = this;
        SocketInventory.AddItem(effect, socket, true);
    }
}
