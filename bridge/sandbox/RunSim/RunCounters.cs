using BazaarGameShared.Domain.Core.Types;
using BazaarSandbox.Runtime;

namespace BazaarSandbox.RunSim;

/// <summary>
/// The run's hidden player counters Custom_3..Custom_10: the game data's [PlayerAttributes] player
/// effects every run carries. Gold Gained (3, every gold gain), Weapons Bought (4) and Aquatic Bought
/// (10, an item taken: live, merchant buys, loot and level-up picks all raise them), Fights Won (5),
/// Fights Lost (6), Monster Fights Lost (7), Player Fights Lost (8), Reagents Transformed (9).
/// Cards read them: Orange Julian deals twice the gold gained, Iron Sharpens Iron counts weapons
/// bought, Dabora's Heroic Encounters gives 2 Prestige a lost PvP, Sell the Rights gold a fight won,
/// Monster Sightings experience a monster fight lost. The simulator read 0 for all of them before.
/// Live (92 plugin recordings, 67,208 states): Custom_8 equals the run's losses in 67,159 (the rest
/// mid-update), Custom_6 = Custom_7 + Custom_8 in all; Heroic Encounters at 5 losses took Prestige
/// 5 -> 15. Custom_0..2 are Bex's game (Custom_0 Bex's score, Custom_1 the other team's, Custom_2 the
/// bet): its steps change them (ModifyCounter) and its 3rd Quarter deals the result by them.
/// </summary>
public sealed partial class RunSimulator
{
    /// <summary>Custom_N by N (0..2: Bex's game; 12: a sold Thieves Guild Medallion's access; 13: set by the
    /// Partner Portal and, while in the Tiny World, by its first step (Depleted Device reads it)).</summary>
    private readonly int[] _counters = new int[16];

    private static readonly EPlayerAttributeType[] CounterTypes = Enumerable.Range(0, 16)
        .Select(n => Enum.TryParse<EPlayerAttributeType>($"Custom_{n}", out var type) ? type : (EPlayerAttributeType)(-1))
        .ToArray();

    private void CountGold(int gained)
    {
        if (gained > 0) _counters[3] += gained;
    }

    private void CountTaken(RunData.CardMeta card)
    {
        if (card.Type != "Item") return;
        if (HasTag(card, "Weapon")) _counters[4]++;
        if (HasTag(card, "Aquatic")) _counters[10]++;
    }

    private void CountFight(bool pve, bool won)
    {
        if (won)
        {
            _counters[5]++;
            return;
        }
        _counters[6]++;
        _counters[pve ? 7 : 8]++;
    }

    private void CountTransformed(RunData.CardMeta before)
    {
        if (HasTag(before, "Reagent")) _counters[9]++;
    }

    private static bool HasTag(RunData.CardMeta card, string tag)
        => card.Tags.Contains(tag) || card.HiddenTags.Contains(tag);

    /// <summary>A Custom_N player attribute for the run's card rules; 0 for any other name.</summary>
    private int Counter(string name)
        => name.StartsWith("Custom_", StringComparison.Ordinal) && int.TryParse(name.AsSpan(7), out var n)
           && n >= 0 && n < _counters.Length ? _counters[n] : 0;

    /// <summary>An event step's change to a Custom_N player attribute (Bex: +0..10 a quarter, the bet,
    /// the reset after the result). False for any other attribute.</summary>
    private bool ModifyCounter(string name, int amount)
    {
        if (!name.StartsWith("Custom_", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(7), out var n)
            || n < 0 || n >= _counters.Length) return false;
        _counters[n] = Math.Max(0, _counters[n] + amount);
        return true;
    }

    /// <summary>The counters as the side's player attributes, for fights and run-phase triggers.</summary>
    private void SetCounters(Combatant side)
    {
        for (var n = 3; n < _counters.Length; n++)
            if ((int)CounterTypes[n] >= 0) side.Extra[CounterTypes[n]] = _counters[n];
    }
}
