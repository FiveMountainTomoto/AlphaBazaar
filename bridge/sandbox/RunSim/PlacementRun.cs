using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

public sealed partial class RunSimulator
{
    /// <summary>
    /// The coming fight's placement as a PlacementSearch problem: the board's and the stash's items
    /// with their run gains, the unlocked sockets, and the side's skills and socket effects. Current
    /// is where Arrange puts them now. Read-only: the run plays on exactly as before.
    /// </summary>
    public PlacementProblem PlacementProblem()
    {
        var (low, high) = SocketBoard.UnlockedRange(_level);
        var arranged = Arrange().ToDictionary(p => p.Held, p => p.Socket);
        var held = _board.Concat(_stash).Where(h => _repo.Items.ContainsKey(h.Card.Id)).ToList();
        return new PlacementProblem
        {
            Hero = _config.Hero,
            Day = _day,
            Low = low,
            High = high,
            Pieces = held.Select(h => new PlacementPiece(h.Card.Name, Kind(h), h.Cells,
                (side, socket) => Instance(h, socket, side, EInventorySection.Hand))
                { Card = h.Card.Id, Tier = h.Tier, Enchantment = h.Enchantment ?? "", Gains = h.Gains.ToDictionary(p => p.Key.ToString(), p => p.Value), Run = BattleFeatures.Of(h) }).ToList(),
            NewSide = SideWithoutItems,
            EffectSockets = _sockets.All.Select(p => p.Socket).ToList(),
            Current = held.Select(h => arranged.TryGetValue(h, out var socket) ? socket : -1).ToArray(),
            Level = _level,
            HealthMax = HealthMaxNow,
            SkillRun = _skills.Select(BattleFeatures.Of).ToList(),
            Skills = _skills.Select(h => (h.Card.Id, h.Tier)).ToList(),
            Effects = _sockets.All.Select(p => (p.Effect.Card.Id, p.Effect.Tier, p.Socket)).ToList(),
        };
    }

    private static string Kind(Held held)
        => $"{held.Card.Id}|{held.Tier}|{held.Enchantment}|"
           + string.Join(",", held.Gains.OrderBy(d => d.Key).Select(d => $"{d.Key}={d.Value}")) + "|"
           + string.Join(",", held.Tags.OrderBy(t => t));

    /// <summary>PlayerCombatant without the board items.</summary>
    private Combatant SideWithoutItems()
    {
        var combatant = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "player",
            Hero = Enum.TryParse<EHero>(_config.Hero, out var hero) ? hero : EHero.Common,
            HealthMax = HealthMaxNow,
            Health = HealthMaxNow,
            Regen = _regen,
        };
        SetCounters(combatant);
        SetPurse(combatant);
        foreach (var (socket, effect) in _sockets.All)
            if (_repo.SocketEffects.TryGetValue(effect.Card.Id, out var template))
                combatant.AddSocketEffect(new CardInstance(template, RunData.ToTier(effect.Tier), null, (EContainerSocketId)socket),
                                          (EContainerSocketId)socket);
        var slot = 0;
        foreach (var held in _skills)
            if (Instance(held, Math.Min(slot++, 9), combatant, EInventorySection.Hand) is { } card)
                combatant.Skills.Add(card);
        return combatant;
    }
}
