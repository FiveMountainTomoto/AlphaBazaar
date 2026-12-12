namespace BazaarSandbox.Engine;

/// <summary>
/// Records every construct the evaluator met but does not implement.
///
/// This exists because a silently-skipped action produces a plausible-looking
/// number that is simply wrong. Any result carrying a non-empty coverage report
/// must be read as a lower bound, not a measurement.
/// </summary>
public sealed class Coverage
{
    private readonly Dictionary<string, int> _unsupported = new();
    private readonly Dictionary<string, int> _executed = new();

    public void Executed(string kind) => Bump(_executed, kind);
    /// <param name="card">The card that met it, for the per-card lists (pool-check, rules-coverage).</param>
    public void Unsupported(string kind, string? card = null)
    {
        UnsupportedCalls++;
        Bump(_unsupported, kind);
        if (card is not null) _unsupportedCards[(kind, card)] = _unsupportedCards.GetValueOrDefault((kind, card)) + 1;
    }

    private readonly Dictionary<(string Kind, string Card), int> _unsupportedCards = new();
    public IReadOnlyDictionary<(string Kind, string Card), int> UnsupportedCards => _unsupportedCards;

    /// <summary>Calls to Unsupported so far (the engine checks an aura fold made none).</summary>
    internal long UnsupportedCalls { get; private set; }

    private static void Bump(Dictionary<string, int> map, string key)
        => map[key] = map.GetValueOrDefault(key) + 1;

    public bool IsClean => _unsupported.Count == 0;
    public int UnsupportedTotal => _unsupported.Values.Sum();
    public IReadOnlyDictionary<string, int> Unsupported_ => _unsupported;

    public string Report()
    {
        if (_unsupported.Count == 0) return "coverage: complete";
        var lines = _unsupported.OrderByDescending(k => k.Value)
            .Select(k => $"    {k.Key} x{k.Value}");
        return $"coverage: {UnsupportedTotal} unsupported executions\n"
               + string.Join("\n", lines);
    }

    public void MergeFrom(Coverage other)
    {
        foreach (var (k, v) in other._unsupported) _unsupported[k] = _unsupported.GetValueOrDefault(k) + v;
        foreach (var (k, v) in other._unsupportedCards) _unsupportedCards[k] = _unsupportedCards.GetValueOrDefault(k) + v;
        foreach (var (k, v) in other._executed) _executed[k] = _executed.GetValueOrDefault(k) + v;
    }
}
