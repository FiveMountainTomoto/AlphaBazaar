using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

public sealed partial class RunSimulator
{
    /// <summary>Resolve the current player's refresh discount without firing triggers or
    /// advancing run RNG. Keep the merchant's increasing base price separate from the aura.</summary>
    private int RerollPrice(int baseCost)
    {
        // Most states have no refresh modifier. Avoid constructing an engine side for them.
        if (!_board.Concat(_stash).Concat(_skills).Any(held =>
                _data.CardRows.TryGetValue(held.Card.Id, out var row)
                && (row["Auras"] as JObject)?.Properties().Any(a =>
                    (string?)a.Value["Action"]?["AttributeType"] == "RerollCostModifier") == true))
            return Math.Max(0, baseCost);

        var (side, _) = RunSide();
        var opponent = new Combatant
            { CombatantId = ECombatantId.Opponent, Label = "nobody", HealthMax = 1, Health = 1 };
        var context = new RunContext
        {
            Day = (uint)Math.Max(1, _day), Hour = (uint)Math.Max(0, _hour),
            Player = side, Opponent = opponent,
        };
        var engine = new CombatEngine(context, _rules with { RunPhase = true }, seed: 0);
        engine.FoldAurasForInspection();
        return Math.Max(0, baseCost - (side.GetAttributeValue(EPlayerAttributeType.RerollCostModifier) ?? 0));
    }
}
