namespace BazaarSandbox.RunSim;

/// <summary>
/// G1 placement by the policy (env-server --placement). Before each fight of the run, instead of
/// Rebalance + Arrange, the policy lays the board out left to right: a cursor starts at the first
/// unlocked socket and each "place" decision offers
///   place (Card, Tier, Price = cursor): put that board or stash item at the cursor,
///   skip  (Price = cursor): leave the cursor's cell empty,
///   pass: done, everything not placed waits in the stash.
/// Items not placed go to the stash (what does not fit there is sold, as Rebalance does). A
/// decision with a single legal option is taken without asking. While deciding, the items placed
/// so far are the board (with their sockets, Placement()), the rest are the stash. The layout
/// holds for later fights and strength checks until the board changes.
/// Off by default: without it, and for the sparring bot, nothing here runs.
/// </summary>
public sealed partial class RunSimulator
{
    /// <summary>Ask the policy for the layout before each fight (needs Policy).</summary>
    public bool PolicyPlacement { get; set; }

    /// <summary>With PolicyPlacement: the rule (Rebalance) still picks which items fight and the
    /// policy only lays those out, all of them (env-server --placement order).</summary>
    public bool PlacementOrderOnly { get; set; }

    /// <summary>The policy's layout; Arrange() uses it while it still matches the board.</summary>
    private List<(Held Held, int Socket)>? _placed;

    private List<(Held Held, int Socket)>? PlacedLayout()
    {
        if (_placed is null || _placed.Count != _board.Count) return null;
        var (low, high) = SocketBoard.UnlockedRange(_level);
        foreach (var (held, socket) in _placed)
            if (!_board.Contains(held) || socket < low || socket + held.Cells - 1 > high) return null;
        return _placed;
    }

    private void BeforeFight(bool pvp = false)
    {
        if (PlacementProvider is not null) PlaceByProvider();
        else if (PolicyPlacement && Policy is not null) PlaceByPolicy();
        else Rebalance();
        FightProbe?.Invoke(this, PlacementProblem(), pvp);
    }

    private void PlaceByPolicy()
    {
        var (low, high) = SocketBoard.UnlockedRange(_level);
        var kept = new List<Held>();
        if (PlacementOrderOnly)
        {
            Rebalance();
            kept = _stash.ToList();
        }
        var pool = _board.Concat(_stash).Except(kept).ToList();
        var others = pool.Where(h => !_repo.Items.ContainsKey(h.Card.Id)).ToList();
        var left = pool.Except(others).ToList();
        var placed = new List<(Held Held, int Socket)>();
        _board.Clear();
        _stash.Clear();
        _stash.AddRange(left.Concat(others).Concat(kept));
        _placed = placed;
        var cursor = low;
        while (true)
        {
            var room = high - cursor + 1;
            var fits = left.Where(h => h.Cells <= room).ToList();
            if (fits.Count == 0) break;
            var options = fits.Select(h => new DecisionOption("place", Card: h.Card.Id, Tier: h.Tier, Price: cursor)).ToList();
            if (PlacementOrderOnly ? left.Sum(h => h.Cells) <= room - 1 : fits.Any(h => h.Cells <= room - 1))
                options.Add(new DecisionOption("skip", Price: cursor));
            if (!PlacementOrderOnly && left.Sum(h => h.Cells) + others.Sum(h => h.Cells) <= StashCells)
                options.Add(new DecisionOption("pass"));
            var index = options.Count == 1 ? 0 : Ask(new Decision("place", options));
            var option = options[index];
            if (option.Kind == "pass") break;
            if (option.Kind == "skip")
            {
                cursor++;
                continue;
            }
            var held = fits[index];
            left.Remove(held);
            _stash.Remove(held);
            _board.Add(held);
            placed.Add((held, cursor));
            cursor += held.Cells;
        }
        // What is left waits in the stash; past its cells it is sold, as in Rebalance.
        _stash.Clear();
        var stashCells = 0;
        foreach (var held in kept.Concat(others).Concat(left))
        {
            if (stashCells + held.Cells <= StashCells)
            {
                _stash.Add(held);
                stashCells += held.Cells;
            }
            else
            {
                AddGold(SellValue(held));
                Note("sold", $"{held.Card.Name}@{held.Tier}");
            }
        }
    }
}
