using System.Collections.Concurrent;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Durations;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Events;
using BazaarGameShared.Domain.EventSystems.Events;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// The run between fights: the stash, selling, and the out-of-combat triggers. Start of day,
/// start of hour, fight ended, sold, purchased and encounter selected run through the combat
/// engine's own listeners, targeting, values and actions (CombatRules.RunPhase) on a board built
/// from the run, and what they change is written back: attribute gains, enchantments, tags,
/// transforms and destructions, gold, income, experience, max health and prestige, and the
/// upgrades and card spawns the engine hands back. 90% of real boards hold at least one card
/// that does something here (Supply Cache, Assembly Line, Signet Ring, Pawn Shop...). What an
/// action gives only "for the rest of the day" or "for the hour" (the drinks, Crypto, Relax) is
/// written back into the card's or the player's day or hour layer, which the start of the next
/// day or hour takes off (EndDay, EndHour); everything reads the layers summed (Held.Gains).
/// </summary>
public sealed partial class RunSimulator
{
    /// <summary>The stash holds ten cells, like the board's full width (live: Socket_0..9).</summary>
    public const int StashCells = 10;

    private readonly List<Held> _stash = new();
    private Held? _lastAcquired;

    private int BoardFree => _config.BoardCellsAt(_level) - _board.Sum(h => h.Cells);
    private int StashFree => StashCells - _stash.Sum(h => h.Cells);

    internal enum RunTrigger
    {
        DayStarted, HourStarted, FightEnded, CardSold, CardPurchased, EncounterSelected,
        CardUpgraded, PlayerAttributeChanged, CardSelected, EncounterCardsDealt,
        EncounterEntered, EncounterExited,
    }

    /// <summary>One out-of-combat event: the trigger and what it carries.</summary>
    internal sealed record RunMoment(RunTrigger Trigger)
    {
        /// <summary>The card bought, sold or upgraded.</summary>
        public CardInstance? Subject { get; init; }
        public CombatEngine.EncounterInfo? Encounter { get; init; }
        public bool Pve { get; init; }
        public bool Won { get; init; }
        /// <summary>CardUpgraded: by merging a copy.</summary>
        public bool Fusion { get; init; }
        /// <summary>PlayerAttributeChanged: which attribute, from what to what.</summary>
        public EPlayerAttributeType Attribute { get; init; }
        public int Before { get; init; }
        public int After { get; init; }
        /// <summary>EncounterCardsDealt: the merchant's shelf, as cards.</summary>
        public IReadOnlyList<CardInstance>? Shelf { get; init; }
        /// <summary>The encounter whose page is open, for TRunConditionalCurrentEncounter.</summary>
        public ICard? Current { get; init; }
        /// <summary>The hour of the day (Compass rerolls only up to hour 5).</summary>
        public int Hour { get; init; } = 1;
    }

    private static readonly Dictionary<RunTrigger, Type> TriggerTypes = new()
    {
        [RunTrigger.DayStarted] = typeof(TTriggerOnDayStarted),
        [RunTrigger.HourStarted] = typeof(TTriggerOnHourStarted),
        [RunTrigger.FightEnded] = typeof(TTriggerOnFightEnded),
        [RunTrigger.CardSold] = typeof(TTriggerOnCardSold),
        [RunTrigger.CardPurchased] = typeof(TTriggerOnCardPurchased),
        [RunTrigger.EncounterSelected] = typeof(TTriggerOnEncounterSelected),
        [RunTrigger.CardUpgraded] = typeof(TTriggerOnCardUpgraded),
        [RunTrigger.PlayerAttributeChanged] = typeof(TTriggerOnPlayerAttributeChanged),
        [RunTrigger.CardSelected] = typeof(TTriggerOnCardSelected),
        [RunTrigger.EncounterCardsDealt] = typeof(TTriggerOnEncounterCardsDealt),
        [RunTrigger.EncounterEntered] = typeof(TTriggerOnEncounterEntered),
        [RunTrigger.EncounterExited] = typeof(TTriggerOnEncounterExited),
    };

    /// <summary>What a card's abilities listen for, any tier: the trigger type's name, and for a
    /// player attribute change also "name:attribute" (a cheap pre-check, so a dispatch nobody
    /// hears costs nothing; a quarter of boards watch Health in fights, few watch Gold).</summary>
    private static readonly ConcurrentDictionary<Guid, HashSet<string>> ListensFor = new();

    private static string ListenKey(RunMoment e) => e.Trigger == RunTrigger.PlayerAttributeChanged
        ? $"{nameof(TTriggerOnPlayerAttributeChanged)}:{e.Attribute}"
        : TriggerTypes[e.Trigger].Name;

    private TCardBase? Template(RunData.CardMeta card)
        => _repo.Items.TryGetValue(card.Id, out var item) ? item
            : _repo.Skills.TryGetValue(card.Id, out var skill) ? skill : null;

    private HashSet<string> TriggersOf(RunData.CardMeta card) => ListensFor.GetOrAdd(card.Id, _ =>
    {
        var types = new HashSet<string>();
        void Add(TTriggerBase? trigger)
        {
            if (trigger is TTriggerOr or_) foreach (var inner in or_.Triggers) Add(inner);
            else if (trigger is TTriggerOnPlayerAttributeChanged changed)
                types.Add($"{nameof(TTriggerOnPlayerAttributeChanged)}:{changed.AttributeType}");
            else if (trigger is not null) types.Add(trigger.GetType().Name);
        }
        if (Template(card) is { } template)
            foreach (var ability in template.Abilities.Values) Add(ability.Trigger);
        // Quests count on their own triggers, and a completed one's reward abilities listen too.
        if (Template(card) is TCardItem { Quests: { } quests })
            foreach (var entry in quests.SelectMany(group => group.Entries))
            {
                Add(entry.Trigger);
                foreach (var ability in entry.Reward?.Abilities?.Values ?? Enumerable.Empty<TCardAbility>()) Add(ability.Trigger);
            }
        return types;
    });

    /// <summary>A run card as an engine card in a socket of a section, with its run gains and tags.</summary>
    private CardInstance? Instance(Held held, int socket, Combatant owner, EInventorySection section)
    {
        if (Template(held.Card) is not { } template) return null;
        EEnchantmentType? enchantment = held.Enchantment is not null
            && Enum.TryParse<EEnchantmentType>(held.Enchantment, out var e) ? e : null;
        var card = new CardInstance(template, RunData.ToTier(held.Tier), enchantment, (EContainerSocketId)socket)
            { Owner = owner, Section = section };
        foreach (var (type, delta) in held.Gains) card.Nudge(type, delta);
        foreach (var tag in held.Tags) card.BaseTags.Add(tag);
        // Its live types are the base ones until a fold resets them: a taught type is the card's from the start (GhostPool.Grow).
        if (held.Tags.Count > 0) card.ResetTagsToBase();
        return card;
    }

    /// <summary>The player's side between fights: board where Arrange puts it, stash packed from
    /// socket 0, skills, socket effects, and the run's gold, income, experience and prestige.</summary>
    private (Combatant Side, List<(CardInstance Card, Held Held)> Cards) RunSide()
    {
        var side = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "player",
            Hero = Enum.TryParse<EHero>(_config.Hero, out var hero) ? hero : EHero.Common,
            HealthMax = HealthMaxNow,
            Health = HealthMaxNow,
            Regen = _regen,
        };
        side.Extra[EPlayerAttributeType.Gold] = _gold;
        side.Extra[EPlayerAttributeType.Income] = _income;
        side.Extra[EPlayerAttributeType.Experience] = _xp;
        side.Extra[EPlayerAttributeType.Level] = _level;
        side.Extra[EPlayerAttributeType.Prestige] = _prestige;
        SetCounters(side);
        var cards = new List<(CardInstance, Held)>();
        foreach (var (held, socket) in ArrangeForSale())
            if (Instance(held, socket, side, EInventorySection.Hand) is { } card)
            {
                side.HandInventory.AddItem(card, (EContainerSocketId)socket, true);
                cards.Add((card, held));
            }
        var next = 0;
        foreach (var held in _stash)
        {
            if (next + held.Cells > StashCells) break;  // never expected; a full stash keeps the rest out
            if (Instance(held, next, side, EInventorySection.Stash) is { } card)
            {
                side.StashInventory.AddItem(card, (EContainerSocketId)next, true);
                cards.Add((card, held));
            }
            next += held.Cells;
        }
        foreach (var (socket, effect) in _sockets.All)
            if (_repo.SocketEffects.TryGetValue(effect.Card.Id, out var template))
                side.AddSocketEffect(new CardInstance(template, RunData.ToTier(effect.Tier), null, (EContainerSocketId)socket),
                                     (EContainerSocketId)socket);
        var slot = 0;
        foreach (var held in _skills)
            if (Instance(held, Math.Min(slot++, 9), side, EInventorySection.Hand) is { } card)
            {
                side.Skills.Add(card);
                cards.Add((card, held));
            }
        return (side, cards);
    }

    /// <summary>Runs one out-of-combat trigger for the player's cards and writes back what it did.</summary>
    private void Dispatch(RunTrigger trigger, Held? subject = null, CombatEngine.EncounterInfo? encounter = null,
                          bool pve = false, bool won = false, bool fusion = false)
        => Dispatch(new RunMoment(trigger) { Encounter = encounter, Pve = pve, Won = won, Fusion = fusion }, subject);

    /// <summary>A player attribute the run moved (gold spent or earned, a level gained): cards that
    /// watch it hear it. Moves made by cards in the run phase are announced by the engine itself.</summary>
    private void Announce(EPlayerAttributeType attribute, int before, int after)
    {
        if (before != after)
            Dispatch(new RunMoment(RunTrigger.PlayerAttributeChanged) { Attribute = attribute, Before = before, After = after }, null);
    }

    /// <summary>Gold the run gains or spends. Cards that watch gold hear it: Bootstraps counts what
    /// is spent and upgrades an item every 50, Healthy Tip turns gold gained into Max Health.</summary>
    private void AddGold(int delta)
    {
        var before = _gold;
        _gold = Math.Max(0, _gold + delta);
        CountGold(_gold - before);
        Announce(EPlayerAttributeType.Gold, before, _gold);
    }

    private void Dispatch(RunMoment e, Held? subject)
    {
        if (_dry) return;  // the bot's what-if sparring does not need the run's side effects
        var key = ListenKey(e);
        if (!_board.Concat(_stash).Concat(_skills).Any(h => TriggersOf(h.Card).Contains(key))) return;

        var (side, cards) = RunSide();
        var extraBefore = new Dictionary<EPlayerAttributeType, int>(side.Extra);
        var (healthBefore, regenBefore) = (side.HealthMax, side.Regen);
        var subjectCard = subject is null ? null : cards.FirstOrDefault(p => ReferenceEquals(p.Held, subject)).Card;
        var engine = Fire(_rules, RunPhaseSeed(), _day, side, e with { Subject = subjectCard, Hour = _hour, Current = _openEncounter });
        WriteBack(engine, side, cards, extraBefore, healthBefore, regenBefore);
    }

    /// <summary>
    /// A merchant deals its shelf: Lucky Clover may lift some offers a tier, Merchant Club takes
    /// gold off one. The offers go to the engine as the run's selection set, and what it did to
    /// them comes back as tier and price.
    /// </summary>
    /// <param name="engineSeed">Crn: the deal's own seed for the engine (RunSimulator.Deal); null takes RunPhaseSeed().</param>
    private List<Offer> Dealt(RunData.Merchant merchant, List<Offer> offers, int? engineSeed = null)
    {
        if (_dry || offers.Count == 0) return offers;
        const string key = nameof(TTriggerOnEncounterCardsDealt);
        if (!_board.Concat(_stash).Concat(_skills).Any(h => TriggersOf(h.Card).Contains(key))) return offers;
        var shelf = offers.Select((offer, i) => Template(offer.Card) is { } template
            ? new CardInstance(template, RunData.ToTier(offer.Tier), null, (EContainerSocketId)Math.Min(i, 9))
                { Section = EInventorySection.Hand }
            : null).ToList();
        foreach (var (card, offer) in shelf.Zip(offers))
            if (card is not null) card.Override(ECardAttributeType.BuyPrice, offer.Price);
        var (side, cards) = RunSide();
        var extraBefore = new Dictionary<EPlayerAttributeType, int>(side.Extra);
        var (healthBefore, regenBefore) = (side.HealthMax, side.Regen);
        var engine = Fire(_rules, engineSeed ?? RunPhaseSeed(), _day, side, new RunMoment(RunTrigger.EncounterCardsDealt)
        {
            Encounter = EncounterOf(merchant.Id, null, true, null, merchant.StartingTier),
            Shelf = shelf.OfType<CardInstance>().ToList(),
            Current = _openEncounter,
            Hour = _hour,
        });
        var result = new List<Offer>();
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (shelf[i] is { } card)
            {
                if (engine.RunRequests.Any(r => r.Action is TActionCardUpgrade && r.Targets.Contains(card))
                    && Array.IndexOf(RunData.TierOrder, offer.Tier) + 1 is var next && next < RunData.TierOrder.Length - 1
                    && offer.Card.HasTier(RunData.TierOrder[next]))
                {
                    var tier = RunData.TierOrder[next];
                    offer = offer with { Tier = tier, Price = _data.BuyPrice(offer.Card, tier) };
                    Note("gained", $"shelf upgrade {offer.Card.Name}->{tier}");
                }
                offer = offer with { Price = Math.Max(0, offer.Price + card.CombatGains.GetValueOrDefault(ECardAttributeType.BuyPrice)) };
            }
            result.Add(offer);
        }
        engine.RunRequests.RemoveAll(r => r.Targets.Any(t => shelf.Contains(t)));
        WriteBack(engine, side, cards, extraBefore, healthBefore, regenBefore);
        return result;
    }

    /// <summary>
    /// The seed of a run-phase engine: the next of the run's count, mixed with the run seed (Seeds).
    /// The count itself used to be the seed, so one dispatch's draws were the previous one's plus a
    /// fixed offset: Crypto's hourly value went 4, 1, 4, 1... (Bronze, 0-5) and 28, 9, 30, 11... (Diamond),
    /// creeping up a little each day, and every random target, roll and enchantment between fights
    /// followed the one before it. The count still advances by one, so fights keep their seeds.
    /// </summary>
    private int RunPhaseSeed() => _counterfactual
        ? Seeds.Of(_runSeed, Seeds.Stream.RunPhase, _cfSeed++)
        : Seeds.Of(_runSeed, Seeds.Stream.RunPhase, _seedCounter++);

    /// <summary>The run-phase engine for one trigger on a side, settled (also `run-trigger`).</summary>
    internal static CombatEngine Fire(CombatRules rules, int seed, int day, Combatant side, RunMoment e,
                                      Action<CombatEngine>? folded = null)
    {
        var opponent = new Combatant
            { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = 1, Health = 1, IsMonsterBoard = e.Pve };
        var run = new RunContext
        {
            Day = (uint)Math.Max(1, day), Hour = (uint)Math.Max(0, e.Hour), Player = side, Opponent = opponent,
            State = e.Shelf is null && e.Current is null ? null
                : new SelectionState((e.Shelf ?? Array.Empty<CardInstance>()).Cast<ICard>().ToList(), e.Current),
        };
        var engine = new CombatEngine(run, rules with { RunPhase = true }, seed);
        engine.FoldAurasForInspection();
        folded?.Invoke(engine);
        var scope = new CombatEngine.TriggerScope
        {
            Audience = side,
            SubjectCard = e.Subject,
            Encounter = e.Encounter,
            Fusion = e.Fusion,
            Outcome = e.Trigger == RunTrigger.FightEnded ? (e.Won ? EVictoryCondition.Win : EVictoryCondition.Lose) : null,
        };
        switch (e.Trigger)
        {
            case RunTrigger.DayStarted: engine.Notify<TTriggerOnDayStarted>(scope, delayed: false); break;
            case RunTrigger.HourStarted: engine.Notify<TTriggerOnHourStarted>(scope, delayed: false); break;
            case RunTrigger.FightEnded: engine.Notify<TTriggerOnFightEnded>(scope, delayed: false); break;
            case RunTrigger.CardSold: engine.Notify<TTriggerOnCardSold>(scope, delayed: false); break;
            case RunTrigger.CardPurchased: engine.Notify<TTriggerOnCardPurchased>(scope, delayed: false); break;
            case RunTrigger.EncounterSelected: engine.Notify<TTriggerOnEncounterSelected>(scope, delayed: false); break;
            case RunTrigger.CardUpgraded: engine.Notify<TTriggerOnCardUpgraded>(scope, delayed: false); break;
            case RunTrigger.CardSelected: engine.Notify<TTriggerOnCardSelected>(scope, delayed: false); break;
            case RunTrigger.EncounterCardsDealt: engine.Notify<TTriggerOnEncounterCardsDealt>(scope, delayed: false); break;
            case RunTrigger.EncounterEntered: engine.Notify<TTriggerOnEncounterEntered>(scope, delayed: false); break;
            case RunTrigger.EncounterExited: engine.Notify<TTriggerOnEncounterExited>(scope, delayed: false); break;
            case RunTrigger.PlayerAttributeChanged:
                scope.SubjectPlayer = side;
                scope.Event = new EventPlayerAttributeChanged(side, e.Attribute, e.Before, e.After, null!, side);
                engine.Notify<TTriggerOnPlayerAttributeChanged>(scope, delayed: false);
                break;
        }
        engine.SettleRunPhase();
        return engine;
    }

    private void WriteBack(CombatEngine engine, Combatant side, List<(CardInstance Card, Held Held)> cards,
                           Dictionary<EPlayerAttributeType, int> extraBefore, int healthBefore, int regenBefore)
    {
        var present = side.HandInventory.Cards.Concat(side.StashInventory.Cards).Concat(side.Skills).ToHashSet();
        var known = cards.Select(p => p.Card).ToHashSet();
        foreach (var (card, held) in cards)
        {
            if (card.State != ECardState.Alive || !present.Contains(card))
            {
                // Transformed: a new card sits where it was. Otherwise it was destroyed.
                var replacement = present.FirstOrDefault(c => !known.Contains(c)
                                                              && c.LeftSocketId == card.LeftSocketId && c.Section == card.Section);
                if (replacement is not null && _data.Cards.TryGetValue(replacement.TemplateId, out var meta))
                {
                    Note("gained", $"transform {held.Card.Name}->{meta.Name}@{replacement.Tier}");
                    if (!_dry) CountTransformed(held.Card);
                    held.Card = meta;
                    held.Tier = replacement.Tier.ToString();
                    held.Enchantment = replacement.Enchantment?.ToString();
                    held.Forget();
                    known.Add(replacement);
                }
                else
                {
                    _board.Remove(held);
                    _stash.Remove(held);
                }
                continue;
            }
            foreach (var (type, gain) in card.CombatGains)
            {
                if (gain == 0) continue;
                var (day, hour) = Lapsing(engine.RunTemporaries.OfType<CombatEngine.TemporaryCardGain>()
                    .Where(t => ReferenceEquals(t.Card, card) && t.Attribute == type).Select(t => (t.Delta, t.Until)));
                held.Add(type, gain - day - hour);
                held.Add(type, day, Lasting.Day);
                held.Add(type, hour, Lasting.Hour);
            }
            // The card ends the trigger with its last enchantment. When that is a temporary one it
            // goes back, at the end of the day (or hour), to what it had before the first of them.
            var enchantment = card.Enchantment?.ToString();
            var temporary = engine.RunTemporaries.OfType<CombatEngine.TemporaryEnchantment>()
                .Where(t => ReferenceEquals(t.Card, card)).ToList();
            if (temporary.Count > 0 && temporary[^1].After == card.Enchantment)
            {
                held.Enchantment = temporary[0].Before?.ToString();
                held.Enchant(enchantment, temporary.Any(t => t.Until == EDeterminantDurationType.UntilEndOfDay) ? Lasting.Day : Lasting.Hour);
            }
            else if (enchantment != held.Enchantment)
                held.Enchant(enchantment);
            held.Tags.UnionWith(card.CombatTags);
        }

        int Moved(EPlayerAttributeType type) => side.Extra.GetValueOrDefault(type) - extraBefore.GetValueOrDefault(type);
        // Gold a card hands out between fights (ATM, Money Tree, Piggy Bank...) is gold gained like any (Custom_3, CountGold).
        var goldBefore = _gold;
        _gold = Math.Max(0, _gold + Moved(EPlayerAttributeType.Gold));
        CountGold(_gold - goldBefore);
        _income += Moved(EPlayerAttributeType.Income);
        _prestige = Math.Min(_data.PrestigeInitial, _prestige + Moved(EPlayerAttributeType.Prestige));
        // Regeneration a card gives for good (The Tome of Yyahan), and its changes to the hidden counters
        // (a Medallion sold: Custom_12).
        _regen = Math.Max(0, _regen + side.Regen - regenBefore);
        for (var n = 3; n < _counters.Length; n++)
            if ((int)CounterTypes[n] >= 0) _counters[n] += Moved(CounterTypes[n]);
        // Max Health for the day (Wishful Drinking) goes into its own layer; the rest is the run's.
        var (healthDay, healthHour) = Lapsing(engine.RunTemporaries.OfType<CombatEngine.TemporaryPlayerGain>()
            .Where(t => ReferenceEquals(t.Player, side) && t.Attribute == EPlayerAttributeType.HealthMax).Select(t => (t.Delta, t.Until)));
        _healthMax = Math.Max(1, _healthMax + side.HealthMax - healthBefore - healthDay - healthHour);
        _healthMaxToday += healthDay;
        _healthMaxThisHour += healthHour;

        var byCard = cards.ToDictionary(p => p.Card, p => p.Held);
        foreach (var request in engine.RunRequests)
        {
            switch (request.Action)
            {
                case TActionCardUpgrade upgrade:
                    foreach (var target in request.Targets)
                        if (byCard.TryGetValue(target, out var held))
                            Upgrade(held, upgrade.UpgradeToTier?.ToString());
                    break;
                case TActionGameReroll:
                    _rerollEncounters = true;
                    break;
                case TActionGameDealCards when AbilitiesOf(request.Host).FirstOrDefault(a => ReferenceEquals(a.Value.Action, request.Action)) is { Key: { } dealId }
                                               && _repo.DealContexts.TryGetValue((request.Host.TemplateId, dealId), out var dealt):
                    if (GlobeEncounter(dealt) is { } visit) _visits.Enqueue(visit);
                    break;
                case TActionGameAddToExclusionSet add:
                    _excluded.UnionWith(add.Ids);
                    break;
                case TActionGameRemoveFromExclusionSet remove:
                    _excluded.ExceptWith(remove.Ids);
                    break;
                case TActionGameSpawnCards when SpawnContext(request) is ({ } spawn, var attributes):
                    // InheritTier deals at the tier of the card that spawns (310 of the 320 card spawns in
                    // S20 data say so): Catalytic Converter's Catalysts, Gingerbread House's men, Pasta Maker's
                    // Pasta... come at their host's tier (S20 pool, day 8 on: Bronze hosts with Bronze cards on
                    // days whose table has no Bronze). InheritEnchantment: with its enchantment, if it takes it.
                    var inherits = J.At(spawn, "Behaviors") is JArray behaviors && behaviors.OfType<JObject>()
                        .Any(b => (string?)b["$type"] == "TSpawnBehaviorInheritEnchantment" && ((bool?)b["Inherits"] ?? false));
                    foreach (var offer in SpawnedBy(request.Host, Resolved(spawn, request.Host, request.Limit)))
                        if (Acquire(offer.Card, offer.Tier, spawned: true,
                                    enchantment: inherits && request.Host.Enchantment?.ToString() is { } own && offer.Card.Enchantments.Contains(own)
                                        ? own : offer.Enchantment,
                                    tiny: ((int?)J.At(attributes, "Tiny", "Value") ?? 0) > 0))
                            Note("gained", $"{offer.Card.Name}@{offer.Tier}");
                    break;
            }
        }
        // Experience last: a level-up asks for its reward, which may itself change the run.
        if (Moved(EPlayerAttributeType.Experience) is var xp and > 0) AddXp(xp);
    }

    /// <summary>A trigger's temporary changes to one attribute, summed by the day and the hour.</summary>
    private static (int Day, int Hour) Lapsing(IEnumerable<(int Delta, EDeterminantDurationType? Until)> changes)
    {
        var (day, hour) = (0, 0);
        foreach (var (delta, until) in changes)
            if (until == EDeterminantDurationType.UntilEndOfHour) hour += delta;
            else day += delta;
        return (day, hour);
    }

    /// <summary>The start of a day: what lasted "for the rest of the day" (and the last hour's) is
    /// gone before anything of the new day happens (income, DayStarted). Live, the drink's +Damage and
    /// Relax's Max Health are off the next morning and Mystery Flavor's item is back to unenchanted.</summary>
    private void EndDay()
    {
        foreach (var held in _board.Concat(_stash).Concat(_skills)) held.EndDay();
        _healthMaxToday = 0;
        _healthMaxThisHour = 0;
    }

    /// <summary>The start of an hour, before HourStarted fires: what lasted the hour is gone, so the
    /// value Crypto rolls at this hour's start is the one that stands, not one more on top.</summary>
    private void EndHour()
    {
        foreach (var held in _board.Concat(_stash).Concat(_skills)) held.EndHour();
        _healthMaxThisHour = 0;
    }

    /// <summary>The cards a card spawns: dealt as if by it (InheritTier).</summary>
    private List<Offer> SpawnedBy(CardInstance host, JObject spawn)
    {
        var outer = _dealerTier;
        _dealerTier = host.Tier.ToString();
        try { return Stock(spawn, new HashSet<Guid>(), spawn: _counterfactual ? new SpawnQuery(_data, _cfRng!) : null); }
        finally { _dealerTier = outer; }
    }

    /// <summary>The raw SpawnContext of the ability whose action asked for a spawn, and the attributes
    /// the spawned cards come with.</summary>
    private (JObject? Spawn, JObject? Attributes) SpawnContext(CombatEngine.RunRequest request)
    {
        foreach (var (id, ability) in AbilitiesOf(request.Host))
            if (Contains(ability.Action, request.Action)
                && _repo.SpawnContexts.TryGetValue((request.Host.TemplateId, id), out var spawn))
                return (spawn, _repo.SpawnAttributes.GetValueOrDefault((request.Host.TemplateId, id)));
        return (null, null);

        static bool Contains(ITAction? outer, ITAction wanted)
            => ReferenceEquals(outer, wanted)
               || (outer is TActionAnd and && and.Actions.Any(inner => Contains(inner, wanted)));
    }

    /// <summary>A spawn whose count is one of its card's attributes (Pitchfork makes Custom_1
    /// Pitchforks, which it raises day by day), with that count written in as a fixed value: the one the
    /// engine read when the action ran (RunRequest.Limit), else the card's now.</summary>
    internal static JObject Resolved(JObject spawn, CardInstance host, int? count = null)
    {
        if (spawn["Limit"] is not JObject { } limit || (string?)limit["$type"] != "TReferenceValueCardAttribute"
            || (string?)J.At(limit, "Target", "$type") != "TTargetCardSelf"
            || !Enum.TryParse<ECardAttributeType>((string?)limit["AttributeType"], out var attribute))
            return spawn;
        var copy = (JObject)spawn.DeepClone();
        copy["Limit"] = new JObject { ["$type"] = "TFixedValue", ["Value"] = count ?? host.GetAttributeValue(attribute) ?? 0 };
        return copy;
    }

    /// <summary>How many cards a spawn asks for: its fixed Limit, one when it names none.</summary>
    internal static int SpawnCount(JObject spawn)
        => spawn["Limit"] is JObject { } limit && (string?)limit["$type"] == "TFixedValue"
            ? (int)Math.Round((double)limit["Value"]!) : 1;

    /// <summary>A card's abilities by id: its own, then its quests' rewards and completion effects.</summary>
    internal static IEnumerable<KeyValuePair<string, TCardAbility>> AbilitiesOf(CardInstance card)
        => card.Template.Abilities
            .Concat(card.QuestEntries.SelectMany(entry => entry.Reward?.Abilities ?? new Dictionary<string, TCardAbility>()))
            .Concat(card.QuestEntries.SelectMany(entry => entry.CompletionEffects ?? new Dictionary<string, TCardAbility>()));

    /// <summary>A sold Compass asked for the hour's encounters to be dealt again.</summary>
    private bool _rerollEncounters;

    /// <summary>The merchant whose page is open (VisitMerchant), null anywhere else.</summary>
    private RunData.Merchant? _merchantPage;

    /// <summary>What selling a card pays: its listed price plus what the run added (Pawn Shop), and
    /// this hour's roll for Crypto, plus the premium of the merchant whose page is open (Quixel: Large
    /// items +3), on the board and in the stash. Live, the card's SellPrice shows the premium only on
    /// that page, and a sale there pays it. The shop's sell options carry this price.</summary>
    private int SellValue(Held held)
        => Math.Max(0, _data.SellPrice(held.Card, held.Tier) + held.Gain(ECardAttributeType.SellPrice) + MerchantPremium(held));

    private int MerchantPremium(Held held)
    {
        if (_merchantPage is not { SellPremiums.Count: > 0 } merchant) return 0;
        var premium = 0;
        foreach (var p in merchant.SellPremiums)
            if (p.Accepts(held.Card, held.Size, held.Tags.Select(t => t.ToString())))
                premium += p.Amount;
        return premium;
    }

    /// <summary>Sells a board or stash card. Its "when sold" effects (its own and its neighbours')
    /// fire while it is still there.</summary>
    private void Sell(Held held)
    {
        Dispatch(RunTrigger.CardSold, subject: held);
        if (!_board.Remove(held) && !_stash.Remove(held)) return;
        AddGold(SellValue(held));
        Note("sold", $"{held.Card.Name}@{held.Tier}");
        SoldAtEncounter(held);
    }

    /// <summary>Cards Rebalance had to sell for want of room, all runs of the process (printed by `run`).</summary>
    internal static int RebalanceSales;

    /// <summary>Before a fight (and after a level opens cells): the strongest cards that fit go on
    /// the board, the rest wait in the stash.</summary>
    private void Rebalance()
    {
        var all = _board.Concat(_stash).OrderByDescending(Score).ToList();
        var capacity = _config.BoardCellsAt(_level);
        var board = new List<Held>();
        var cells = 0;
        foreach (var held in all)
            if (cells + held.Cells <= capacity && _repo.Items.ContainsKey(held.Card.Id) && !KeptTicket(held))
            {
                board.Add(held);
                cells += held.Cells;
            }
        // An expedition ticket waits in the stash for its day (players' boards: 937 of 956 in the stash).
        var rest = all.Where(h => !board.Contains(h)).OrderByDescending(KeptTicket).ToList();
        _board.Clear();
        _board.AddRange(board);
        _stash.Clear();
        var stashCells = 0;
        foreach (var held in rest)
        {
            // The board's order left cells there that the stash is short of: small stash cards move up.
            while (stashCells + held.Cells > StashCells
                   && _stash.Where(h => _repo.Items.ContainsKey(h.Card.Id) && !KeptTicket(h) && cells + h.Cells <= capacity)
                            .OrderBy(h => h.Cells).FirstOrDefault() is { } up)
            {
                _stash.Remove(up);
                _board.Add(up);
                stashCells -= up.Cells;
                cells += up.Cells;
            }
            if (stashCells + held.Cells <= StashCells)
            {
                _stash.Add(held);
                stashCells += held.Cells;
            }
            else if (cells + held.Cells <= capacity && _repo.Items.ContainsKey(held.Card.Id))
            {
                _board.Add(held);
                cells += held.Cells;
            }
            else
            {
                // No room anywhere: what cannot be kept is sold. Live nothing is lost before a fight,
                // and with takes limited to the room there is (Fits) this should not happen.
                AddGold(SellValue(held));
                Note("sold", $"{held.Card.Name}@{held.Tier}");
                if (!_counterfactual) Interlocked.Increment(ref RebalanceSales);
            }
        }
    }

    /// <summary>A chosen encounter as encounter conditions read it. Merchants are event
    /// encounters tagged Merchant; pedestals are their own type.</summary>
    private static CombatEngine.EncounterInfo EncounterOf(Guid id, JObject? row, bool merchant, string? type, string? tier)
    {
        var tags = new HashSet<string>(((row?["Tags"] as JArray) ?? new JArray()).Select(t => (string)t!));
        if (merchant) tags.Add("Merchant");
        return new CombatEngine.EncounterInfo(tags, id, type == "Pedestal" ? "PedestalEncounter" : "EventEncounter", tier);
    }
}
