using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Interfaces;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Entity;
using BazaarGameShared.Domain.Players;

namespace BazaarSandbox.Runtime;

/// <summary>
/// One card sitting in a combatant's hand.
///
/// Implementing the shipped ICard interface is the whole point of this class:
/// it lets the game's own targeting, reference-value and conditional code run
/// against our state, so none of that logic has to be reimplemented or guessed.
/// </summary>
public sealed class CardInstance : ICard, ISocketable, IEnchantable
{
    private static int _nextId;
    // InstanceId.New() pulls in Nanoid for a random id; a deterministic
    // counter keeps runs byte-reproducible and drops the dependency.
    private readonly InstanceId _instanceId = new($"sbx_{Interlocked.Increment(ref _nextId)}");

    /// <summary>Tier attributes merged cumulatively, plus the enchantment overlay.</summary>
    public Dictionary<ECardAttributeType, int> BaseAttributes { get; }

    /// <summary>Per-tick aura contributions, rebuilt from scratch every frame.</summary>
    public Dictionary<ECardAttributeType, int> AuraAttributes { get; } = new();

    /// <summary>Permanent in-combat gains (e.g. "this gains 10 Damage" on trigger).</summary>
    public Dictionary<ECardAttributeType, int> CombatGains { get; } = new();

    /// <summary>
    /// Pre-combat tuning, set from the board spec or the editor. Deliberately a
    /// separate layer from BaseAttributes so it composes the way the game's own
    /// derived values do: when one attribute is written as a reference to another
    /// ("deal damage equal to this item's Shield"), nudging the referenced
    /// attribute moves the derived one too, and a nudge on the derived attribute
    /// stacks on top. Set +b on Shield and +a on the damage and the strike lands
    /// for Shield + b + a, which is the arithmetic the game performs.
    /// </summary>
    public Dictionary<ECardAttributeType, int> Deltas { get; } = new();

    /// <summary>
    /// Any card, not just an item. Skills carry the same Tiers / Abilities /
    /// Auras shape as items and run through the same executor; only the
    /// enchantment overlay is item-only, and that is guarded where it is read.
    /// </summary>
    public TCardBase Template { get; }

    /// <summary>
    /// Tier blocks live on IHasTierData rather than on TCardBase; both items and
    /// skills implement it, so this is the one cast needed to treat them alike.
    /// </summary>
    private IHasTierData Tiered => (IHasTierData)Template;

    /// <summary>Whether the card has a tier above its own (a Diamond, or a card printed only up to
    /// Gold, cannot be upgraded; an upgrade that picks it does nothing).</summary>
    public bool CanUpgrade => Array.IndexOf(UpgradeLadder, Tier) is var at and >= 0
                              && at + 1 < UpgradeLadder.Length && Tiered.Tiers.ContainsKey(UpgradeLadder[at + 1]);

    private static readonly ETier[] UpgradeLadder = { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond };
    public EEnchantmentType? Enchantment { get; private set; }
    public ETier Tier { get; }

    /// <summary>Milliseconds of cooldown accumulated toward the next use.</summary>
    public int CooldownProgressMs;
    public int Ammo;
    public int FireCount;
    public bool HasAmmoAttribute;

    public CardInstance(TCardBase template, ETier tier, EEnchantmentType? enchantment,
                        EContainerSocketId socket,
                        EInventorySection section = EInventorySection.Hand)
    {
        Template = template;
        Tier = tier;
        Enchantment = enchantment;
        LeftSocketId = socket;
        Section = section;
        State = ECardState.Alive;
        BaseAttributes = TierResolver.Resolve(template, tier, enchantment);

        BaseTags = new HashSet<ECardTag>(template.Tags);
        BaseHiddenTags = new HashSet<EHiddenTag>(template.HiddenTags);
        if (enchantment is { } e && template is TCardItem { Enchantments: { } map }
            && map.TryGetValue(e, out var enchant))
        {
            foreach (var t in enchant.Tags) BaseTags.Add(t);
            foreach (var t in enchant.HiddenTags) BaseHiddenTags.Add(t);
        }
        Tags = new HashSet<ECardTag>(BaseTags);
        HiddenTags = new HashSet<EHiddenTag>(BaseHiddenTags);

        HasAmmoAttribute = BaseAttributes.ContainsKey(ECardAttributeType.AmmoMax);
        Ammo = BaseAttributes.GetValueOrDefault(ECardAttributeType.AmmoMax);

        if (template is TCardItem { Quests: { Count: > 0 } quests })
        {
            QuestEntries = quests.SelectMany(group => group.Entries).ToList();
            _questCounters = QuestEntries.Select(entry => entry.AttributeType).ToHashSet();
        }
    }

    /// <summary>
    /// The card's quests (36 items: Waystones, Treasure Map, Eternal Torch...). Each entry counts
    /// on its own attribute (Quest_1, Quest_2...) when its trigger fires, and once the count
    /// reaches its target the reward is part of the card: abilities and auras (below), and
    /// attributes, which take the place of the card's own (Darkstone Engine's EnchantTargets goes
    /// from 1 to 2, not 3).
    /// </summary>
    public IReadOnlyList<BazaarGameShared.Domain.Cards.Quests.TQuestEntry> QuestEntries { get; }
        = Array.Empty<BazaarGameShared.Domain.Cards.Quests.TQuestEntry>();

    private readonly HashSet<ECardAttributeType>? _questCounters;

    public bool IsQuestCounter(ECardAttributeType type) => _questCounters?.Contains(type) == true;

    /// <summary>What a completed quest sets this attribute to, if one does.</summary>
    private int? QuestRewardValue(ECardAttributeType type)
    {
        if (_questCounters is null || _questCounters.Contains(type) || _overrides.ContainsKey(type)) return null;
        int? found = null;
        foreach (var entry in QuestEntries)
        {
            if (entry.Reward is not { } reward) continue;
            int? value = null;
            if (reward.Tiers is { } tiers && tiers.TryGetValue(Tier == ETier.Legendary ? ETier.Diamond : Tier, out var tier)
                && tier?.Attributes is { } tierAttributes && tierAttributes.TryGetValue(type, out var v))
                value = v;
            else if (reward.Attributes is { } attributes && attributes.TryGetValue(type, out var w))
                value = w;
            if (value is not null && entry.IsComplete(this)) found = value;
        }
        return found;
    }

    /// <summary>
    /// Replaces a resolved base attribute, for the board spec's {Attr=Value}
    /// override. Ammo is derived from AmmoMax at construction, so it is re-synced
    /// here; everything else is read through GetAttributeValue and needs nothing.
    /// </summary>
    public void Override(ECardAttributeType type, int value)
    {
        BaseAttributes[type] = value;
        _overrides[type] = value;
        Deltas.Remove(type);
        ResyncAmmo();
    }

    /// <summary>
    /// Board-spec overrides, kept separately from the resolved attributes only so
    /// that re-resolving (which a mid-combat enchant does) does not quietly throw
    /// away what the caller asked for.
    /// </summary>
    private readonly Dictionary<ECardAttributeType, int> _overrides = new();

    internal Dictionary<ECardAttributeType, int> Overrides => _overrides;

    /// <summary>
    /// Changes the card's enchantment during a fight.
    ///
    /// An enchantment is not a modifier sitting on top: it contributes attributes,
    /// tags, abilities and auras that the tier resolver folds in, so changing it
    /// means resolving the card again. Abilities and auras are read live from
    /// Enchantment, so only the resolved state has to be rebuilt here.
    /// </summary>
    /// <summary>
    /// The shipped "has an enchantment" conditional reads the card through IEnchantable;
    /// without it every card counted as neither enchanted nor plain. Neon Sign enchants the
    /// plain items at the start of a fight and shields for each enchanted one, and did
    /// neither (reference: 990 shield in 25 s, the sandbox 0).
    /// </summary>
    EEnchantmentType? IEnchantable.Enchantment
    {
        get => Enchantment;
        set => Reenchant(value);
    }

    public System.Collections.ObjectModel.ReadOnlyDictionary<EEnchantmentType, BazaarGameShared.Domain.Cards.Enchantments.TEnchantment> GetEnchantments()
        => new(Template is TCardItem { Enchantments: { } map }
            ? new Dictionary<EEnchantmentType, BazaarGameShared.Domain.Cards.Enchantments.TEnchantment>(map)
            : new Dictionary<EEnchantmentType, BazaarGameShared.Domain.Cards.Enchantments.TEnchantment>());

    public void Reenchant(EEnchantmentType? enchantment)
    {
        if (Enchantment == enchantment) return;
        Enchantment = enchantment;

        BaseAttributes.Clear();
        foreach (var (key, value) in TierResolver.Resolve(Template, Tier, enchantment))
            BaseAttributes[key] = value;
        foreach (var (key, value) in _overrides) BaseAttributes[key] = value;

        BaseTags.Clear();
        foreach (var tag in Template.Tags) BaseTags.Add(tag);
        BaseHiddenTags.Clear();
        foreach (var tag in Template.HiddenTags) BaseHiddenTags.Add(tag);
        if (enchantment is { } e && Template is TCardItem { Enchantments: { } map }
            && map.TryGetValue(e, out var enchant))
        {
            foreach (var tag in enchant.Tags) BaseTags.Add(tag);
            foreach (var tag in enchant.HiddenTags) BaseHiddenTags.Add(tag);
        }
        ResetTagsToBase();
        ResyncAmmo();
    }

    /// <summary>Adds to whatever the card already has, rather than replacing it.</summary>
    public void Nudge(ECardAttributeType type, int delta)
    {
        if (delta == 0) return;
        Deltas[type] = Deltas.GetValueOrDefault(type) + delta;
        ResyncAmmo();
    }

    /// <summary>Ammo is snapshotted from AmmoMax, so it has to be re-read.</summary>
    private void ResyncAmmo()
    {
        HasAmmoAttribute = BaseAttributes.ContainsKey(ECardAttributeType.AmmoMax)
                           || Deltas.ContainsKey(ECardAttributeType.AmmoMax);
        Ammo = GetAttributeValue(ECardAttributeType.AmmoMax) ?? 0;
    }

    /// <summary>
    /// Whether an aura can write the attribute on this card. The server keeps some attributes on every card
    /// (crit, reductions, Heated, Multicast...) and the rest, the amounts, target counts and Custom_N, only
    /// where the card's own data, enchantment or completed quest has them. S20 pool, 73k cards on boards:
    /// an amount the card does not define is nonzero on 20 of 125k, a Custom_N or a target count on none, and
    /// all 409 boards' auras onto an undefined Custom_N of their own card show 0 (Neon Sign's, Puffer Jacket's
    /// text helpers), as does Violin Bow's +1 second of Haste on items that do not Haste.
    /// </summary>
    public bool Holds(ECardAttributeType type)
        => !OnlyWhereDefined.Contains(type) || BaseAttributes.ContainsKey(type) || Deltas.ContainsKey(type) || QuestRewardValue(type) is not null;

    private static readonly HashSet<ECardAttributeType> OnlyWhereDefined = Enum.GetValues<ECardAttributeType>()
        .Where(t => t.ToString() is var name && (name.EndsWith("Targets", StringComparison.Ordinal) || name.StartsWith("Custom_", StringComparison.Ordinal)
                                                 || name.EndsWith("Amount", StringComparison.Ordinal) || name == "AmmoMax")).ToHashSet();

    /// <summary>Every attribute this card carries, tuning included.</summary>
    public IEnumerable<ECardAttributeType> KnownAttributes
        => BaseAttributes.Keys.Concat(Deltas.Keys).Distinct();

    /// <summary>Tags from the template and enchantment, before any aura.</summary>
    public HashSet<ECardTag> BaseTags { get; }
    public HashSet<EHiddenTag> BaseHiddenTags { get; }

    /// <summary>
    /// Tag auras are transient like attribute auras, so the live sets are reset
    /// to the base sets at the start of every aura rebuild. Targeting filters on
    /// tags, so a stale entry here silently changes who gets hit.
    /// </summary>
    /// <summary>
    /// Tags granted by an action rather than an aura. Auras are recomputed from
    /// scratch every frame, so the reset below wipes the live sets; a tag an
    /// effect handed out is permanent and has to be re-applied afterwards.
    /// </summary>
    public HashSet<ECardTag> CombatTags { get; } = new();
    public HashSet<EHiddenTag> CombatHiddenTags { get; } = new();

    public void ResetTagsToBase()
    {
        Tags.Clear();
        foreach (var tag in BaseTags) Tags.Add(tag);
        foreach (var reward in CompletedQuestRewards())
            foreach (var tag in reward.Tags) Tags.Add(tag);
        foreach (var tag in CombatTags) Tags.Add(tag);
        HiddenTags.Clear();
        foreach (var tag in BaseHiddenTags) HiddenTags.Add(tag);
        foreach (var reward in CompletedQuestRewards())
            foreach (var tag in reward.HiddenTags) HiddenTags.Add(tag);
        foreach (var tag in CombatHiddenTags) HiddenTags.Add(tag);
    }

    // ---- ICard ----
    public Guid TemplateId => Template.Id;
    public HashSet<EHero> Heroes => Template.Heroes;
    public HashSet<EHiddenTag> HiddenTags { get; }
    public string Name => Template.InternalName;
    /// <summary>One size less while Tiny (Season 20: Sizeinator, Tiny packages...): the board takes a
    /// Tiny Medium card on one socket and a Tiny Large one on two (S20 pool: 1084 and 517 such cards,
    /// no other), and the shipped code reads a card's size only here (RightSocketId, the size
    /// conditions). Prices stay the printed size's (a Tiny Gold Large still sells for 12).</summary>
    public ECardSize Size => IsTiny && Template.Size > ECardSize.Small ? Template.Size - 1 : Template.Size;

    public bool IsTiny => BaseAttributes.GetValueOrDefault(ECardAttributeType.Tiny) + Deltas.GetValueOrDefault(ECardAttributeType.Tiny)
                          + CombatGains.GetValueOrDefault(ECardAttributeType.Tiny) > 0;
    public HashSet<ECardTag> Tags { get; }
    public ECardType Type => Template.Type;
    public IPlayer? Owner { get; set; }
    public EContainerSocketId? LeftSocketId { get; set; }
    public EInventorySection? Section { get; set; }
    public ECardState State { get; set; }

    public InstanceId GetInstanceId() => _instanceId;
    public ITCard GetTemplate() => Template;
    public EContainerSocketId? GetSocketId() => LeftSocketId;

    public ETier GetNextTier() => Tier == ETier.Legendary ? ETier.Legendary : Tier + 1;

    public int? GetAttributeValue(ECardAttributeType type)
    {
        FoldReads.Current?.Read(this, type);
        // Ammo is live state rather than a static attribute.
        if (type == ECardAttributeType.Ammo)
            return HasAmmoAttribute ? Ammo : null;

        // The game's CooldownMax is the cooldown the card runs on: its updates move
        // CooldownMax in the same frame as FlatCooldownReduction (Multitool 4000 ->
        // 3000 as the reduction goes 1000 -> 2000), and every condition and reference
        // reads that value. Hands of Time only picks a Tool whose CooldownMax is above
        // 1000, so live it never touches a 1-second Atomic Clock and stops taking
        // Multitool down at 1000; read printed, it ran Multitool to the 50ms floor.
        if (type == ECardAttributeType.CooldownMax)
            return PrintedCooldown is > 0 and var printed ? ReduceCooldown(printed) : PrintedCooldown;
        if (type == ECardAttributeType.TempoCost)
            return PrintedTempoCost is > 0 and var cost
                ? ReducedTempoCost(cost, Layered(ECardAttributeType.FlatTempoCostReduction) ?? 0,
                                   Layered(ECardAttributeType.PercentTempoCostReduction) ?? 0)
                : PrintedTempoCost;
        return Layered(type);
    }

    /// <summary>TempoCost before its reductions: the printed cost plus gains and auras (RunsTempo asks whether the card has one).</summary>
    public int? PrintedTempoCost => Layered(ECardAttributeType.TempoCost);

    /// <summary>
    /// The Tempo a card's ability costs with its FlatTempoCostReduction and PercentTempoCostReduction, flat first, then
    /// percent, as the cooldown's (ReducedCooldown) and the tempo clock's. Live the card's TempoCost is the reduced one
    /// (S20 pool, all 24 copies with a reduction): Disco Drone 8 at 50% is 4, Death Metal Drum Kit 4 at 50% is 2, Dragon's
    /// Breath Mints 5 less 3 is 2, Smokey 9 less 5 is 4, Shredder 3 less 2 is 1, Hover Pad 3 less 2 is 1. Read printed,
    /// a reduction was never paid less (and pool-gains wrote it as a negative TempoCost gain).
    /// </summary>
    public static int ReducedTempoCost(int printed, int flat, int percent)
    {
        var cost = printed - flat;
        if (percent != 0) cost = (int)(cost * (double)((100 - Math.Min(100, percent)) / 100f));
        return Math.Max(0, cost);
    }

    /// <summary>
    /// CooldownMax before flat and percent reduction: the printed value plus any
    /// override or nudge. The engine runs cards off this, not the game's reduced value.
    /// </summary>
    public int? PrintedCooldown => Layered(ECardAttributeType.CooldownMax);

    /// <summary>
    /// Reduction never takes a cooldown under a second. No card prints less, the live
    /// frames never show a CooldownMax under 1000 (five frames sit at exactly 1000), and
    /// reference worker holds stacked reductions there: Magic Carpet and Bandana (-1 s
    /// per crit) and Bagpipes and Spiked Wraps (-50% per Enrage) settle at about one use
    /// a second, where the sandbox ran them every frame (Magic Carpet 376 uses in 25 s
    /// against 20). Haste stops at the same once-a-second pace (CombatRules.MinHastedCycleMs).
    /// </summary>
    public const int MinCooldownMs = 1_000;

    /// <summary>
    /// Flat reduction (milliseconds) comes off before percent (0-100), the order the
    /// tempo-gain reduction is worded in the same data. Both can be NEGATIVE: Atomic
    /// Clock subtracts from FlatCooldownReduction to make an enemy item slower.
    /// </summary>
    private int ReduceCooldown(int printed)
        => ReducedCooldown(printed, GetAttributeValue(ECardAttributeType.FlatCooldownReduction) ?? 0,
                           GetAttributeValue(ECardAttributeType.PercentCooldownReduction) ?? 0);

    /// <summary>The cooldown a printed CooldownMax (above 0) runs on with these reductions: the one
    /// formula, also for the RL observation's cooldown gain (EnvServer.Encoder).</summary>
    public static int ReducedCooldown(int printed, int flat, int percent)
    {
        var cooldown = printed - flat;
        // The factor is a single-precision (100 - percent) / 100 and the product is cut: 18,153 of the S20 pool's
        // 18,166 percent-reduced cooldowns come out so (10% of 3000 off leaves 2699, 9% of 2000 leaves 1820, 16% of
        // 5000 leaves 4199; 1 - percent / 100 misses the last two by one).
        if (percent != 0) cooldown = (int)(cooldown * (double)((100 - Math.Min(100, percent)) / 100f));
        return Math.Max(Math.Min(printed, MinCooldownMs), cooldown);
    }

    private int? Layered(ECardAttributeType type)
    {
        FoldReads.Current?.Read(this, type);
        var hasAny = false;
        var total = 0;
        if (QuestRewardValue(type) is { } reward) { total += reward; hasAny = true; }
        else if (BaseAttributes.TryGetValue(type, out var b)) { total += b; hasAny = true; }
        if (Deltas.TryGetValue(type, out var d)) { total += d; hasAny = true; }
        if (CombatGains.TryGetValue(type, out var g)) { total += g; hasAny = true; }
        if (AuraAttributes.TryGetValue(type, out var a)) { total += a; hasAny = true; }
        // Every item the server sends has its one shot, printed or not (S20 pool: 73,454 of 73,454 board items), and
        // what is added comes on top: Tomb of the Ancients (no Multicast printed, +1 per Relic) shows 2 with one Relic.
        if (hasAny && type == ECardAttributeType.Multicast && ImpliedShot(type)) total += 1;
        // Runtime counters and statuses are zero-initialized by CombatSim even
        // when the opening snapshot omits their zero value. Treating them as
        // absent breaks conditions such as Flying == 0 (Thrusters) and
        // Custom_3 == 0 (first-use skills). AmmoMax stays presence-sensitive.
        return hasAny ? total : HasImplicitZero(type) ? 0 : null;
    }

    private bool ImpliedShot(ECardAttributeType type)
        => Template is TCardItem && !BaseAttributes.ContainsKey(type) && QuestRewardValue(type) is null;

    /// <summary>
    /// Besides the statuses and first-use counters, every card the live server sends carries
    /// these at 0 (crit, lifesteal, the reductions, Heated, Chilled...). Fire Fly Trap heats
    /// itself only while "Heated == 0", so with Heated absent it never heated anything and
    /// never burned (reference: 152 burn in 25 s against 0). A live board did not help: its 0
    /// equals the derived value read as 0, so real-fight never wrote it either.
    /// </summary>
    private static bool HasImplicitZero(ECardAttributeType type) => type is
        ECardAttributeType.DestroyImmunity or ECardAttributeType.Lifesteal or
        ECardAttributeType.CritChance or ECardAttributeType.DamageCrit or
        ECardAttributeType.HealCrit or ECardAttributeType.ShieldCrit or
        ECardAttributeType.BurnCrit or ECardAttributeType.PoisonCrit or
        ECardAttributeType.FlatCooldownReduction or ECardAttributeType.PercentCooldownReduction or
        ECardAttributeType.PercentChargeReduction or ECardAttributeType.PercentHasteReduction or
        ECardAttributeType.PercentSlowReduction or ECardAttributeType.PercentFreezeReduction or
        ECardAttributeType.Heated or ECardAttributeType.Chilled or ECardAttributeType.CooldownDisabled or
        ECardAttributeType.Tiny or  // Sizeinator and the packages ask "Tiny == 0" of plain cards
        ECardAttributeType.Haste or ECardAttributeType.Slow or
        ECardAttributeType.Freeze or ECardAttributeType.Flying or
        ECardAttributeType.Custom_0 or ECardAttributeType.Custom_1 or
        ECardAttributeType.Custom_2 or ECardAttributeType.Custom_3 or
        ECardAttributeType.Custom_4 or ECardAttributeType.Custom_5 or
        ECardAttributeType.Custom_6 or ECardAttributeType.Custom_7 or
        ECardAttributeType.Custom_8;

    /// <summary>Value before aura contributions; used by *Unscaled reference values.</summary>
    public int? GetUnscaledAttributeValue(ECardAttributeType type)
    {
        FoldReads.Current?.Read(this, type);
        if (type == ECardAttributeType.Ammo) return HasAmmoAttribute ? Ammo : null;
        var hasAny = false;
        var total = 0;
        if (BaseAttributes.TryGetValue(type, out var b)) { total += b; hasAny = true; }
        if (Deltas.TryGetValue(type, out var d)) { total += d; hasAny = true; }
        if (CombatGains.TryGetValue(type, out var g)) { total += g; hasAny = true; }
        return hasAny ? total : null;
    }

    public bool TryGetAttributeValue(ECardAttributeType type, out int? value)
    {
        value = GetAttributeValue(type);
        return value.HasValue;
    }

    public IEnumerable<TCardAbility> GetActiveAbilities()
    {
        if (!Tiered.Tiers.TryGetValue(Tier, out var tierData)) yield break;
        foreach (var id in tierData.AbilityIds)
            if (Template.Abilities.TryGetValue(id, out var ability))
                yield return ability;

        if (Enchantment is { } e && Template is TCardItem { Enchantments: { } map }
            && map.TryGetValue(e, out var enchant) && enchant.Abilities is { } extra)
            foreach (var ability in extra.Values) yield return ability;

        // Completed quest rewards are runtime definition overlays. Their
        // numeric attributes are already present in an opening snapshot, but
        // their q* ability definitions are not serialized on the card instance.
        // Eternal Torch Quest_1 is the replay proof: Quest_1=6 unlocks q1,
        // which must react to Burn in frame 46.
        foreach (var reward in CompletedQuestRewards())
            foreach (var ability in reward.Abilities.Values) yield return ability;
    }

    public IEnumerable<TCardAura> GetActiveAuras()
    {
        if (!Tiered.Tiers.TryGetValue(Tier, out var tierData)) yield break;
        foreach (var id in tierData.AuraIds)
            if (Template.Auras.TryGetValue(id, out var aura))
                yield return aura;

        if (Enchantment is { } e && Template is TCardItem { Enchantments: { } map }
            && map.TryGetValue(e, out var enchant) && enchant.Auras is { } extra)
            foreach (var aura in extra.Values) yield return aura;

        foreach (var reward in CompletedQuestRewards())
            foreach (var aura in reward.Auras.Values) yield return aura;
    }

    private IEnumerable<BazaarGameShared.Domain.Cards.Quests.TQuestReward>
        CompletedQuestRewards()
    {
        if (Template is not TCardItem { Quests: { } quests }) yield break;
        foreach (var group in quests)
            foreach (var entry in group.Entries)
                if (entry.IsComplete(this))
                    yield return entry.Reward;
    }

    /// <summary>A card with no cooldown never fires on its own; it is passive.</summary>
    public bool IsPassive => (PrintedCooldown ?? 0) <= 0;

    public override string ToString() => $"{Name}[{Tier}]";
}

/// <summary>
/// The card and hero attributes an aura fold read, in first-read order (CombatEngine.RebuildAuras
/// compares just these between folds). Set for the length of a fold on the folding thread only.
/// </summary>
internal sealed class FoldReads
{
    [ThreadStatic] internal static FoldReads? Current;

    private readonly HashSet<(CardInstance, ECardAttributeType)> _seenCards = new();
    private readonly HashSet<(Combatant, EPlayerAttributeType)> _seenHeroes = new();
    internal readonly List<(CardInstance Card, ECardAttributeType Type)> Cards = new();
    internal readonly List<(Combatant Side, EPlayerAttributeType Type)> Heroes = new();

    internal void Clear()
    {
        _seenCards.Clear();
        _seenHeroes.Clear();
        Cards.Clear();
        Heroes.Clear();
    }

    internal void Read(CardInstance card, ECardAttributeType type)
    {
        if (_seenCards.Add((card, type))) Cards.Add((card, type));
    }

    internal void Read(Combatant side, EPlayerAttributeType type)
    {
        if (_seenHeroes.Add((side, type))) Heroes.Add((side, type));
    }
}
