namespace BazaarSandbox.RunSim;

/// <summary>One option of a decision. Kind says what taking it does:
///   encounter: merchant | event | pedestal      (Encounter = the encounter card)
///   shop:      buy (Card, Tier, Price) | reroll (Price) | pass
///   event_step: step (Encounter = the step card, Price)
///   event_offer, loot: take (Card, Tier, Price) | pass
///   levelup:   levelup (Encounter = the reward encounter)
///   monster:   monster (Encounter = the combat encounter, Tier, Price = its gold)
///   target:    target (Card, Tier: a board item an upgrade or enchantment would go to; F3, --targets)
/// Enchantment: the enchantment an offered card (buy, take) comes with, for the observation only.</summary>
public sealed record DecisionOption(string Kind, Guid? Card = null, string? Tier = null, int Price = 0, Guid? Encounter = null,
                                    string? Enchantment = null);

/// <summary>A choice the run puts to a policy: which encounter to take, what to buy, which branch
/// of an event, which level-up reward, which monster, which loot. Source: the merchant of a policy's
/// shop decision (B5, observation only: what its rerolls could deal).</summary>
public sealed record Decision(string Kind, List<DecisionOption> Options, Guid? Source = null)
{
    /// <summary>Whose options the run lists again when the policy answers RunSimulator.Reask (a shop, an offer, a target
    /// choice: what fits and what is a target follow the board, which a person can lay out again while it is asked).</summary>
    public bool Refreshable { get; init; }

    /// <summary>A sell-target decision (--sell-targets): the card being sold. The env-server marks its entity (ent_sold).</summary>
    public Held? Sold { get; init; }

    /// <summary>Explicit Held references backing target options (AskSellTarget / PickTargets), for env-server --opt-ent.</summary>
    public IReadOnlyList<Held>? Targets { get; init; }
}

/// <summary>Makes the run's decisions in place of the built-in sparring bot when set as
/// RunSimulator.Policy. Placement on the board and what to sell for room stay automatic.
/// Returns the index of the chosen option.</summary>
public interface IRunPolicy
{
    int Choose(RunSimulator run, Decision decision);
}

/// <summary>What a policy sees of the run between decisions.</summary>
public sealed record RunObservation(
    int Day, int Hour, int Gold, int Level, int Xp, int Income, int HealthMax, int Prestige,
    int Wins, int Losses, string Hero, bool Over, double Potential,
    IReadOnlyList<Held> Board, IReadOnlyList<Held> Stash, IReadOnlyList<Held> Skills, IReadOnlyList<(int Socket, RunData.CardMeta Card, string Tier)> Sockets,
    IReadOnlyList<Offer>? Window = null, bool FatesUsed = false)
{
    /// <summary>What selling each board and stash card pays now (RunSimulator.SellValue: a merchant's
    /// premium included while its page is open). Cards not listed read their listed price and gains.</summary>
    public IReadOnlyDictionary<Held, int> SellValues { get; init; } = new Dictionary<Held, int>();
    /// <summary>Cards bought in this shop visit (I-164: buying and selling the same card mostly
    /// happens with the board full); empty outside a merchant.</summary>
    public IReadOnlySet<Held> BoughtThisVisit { get; init; } = new HashSet<Held>();
}
