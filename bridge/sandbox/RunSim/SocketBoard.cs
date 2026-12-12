namespace BazaarSandbox.RunSim;

/// <summary>
/// The simulated player's board-socket effects: Jules' Cooler and Stove, The Dragons' A-G Notes.
/// Each sits on one board socket and acts on whatever item covers it (see the sandbox README,
/// 插槽效果), so where it lands matters. Placement follows the shipped SocketedContainer
/// (BazaarGameShared, decompiled):
///
/// - a spawned effect takes a random free unlocked socket (GetRandomSocketsForItem);
/// - with TSpawnBehaviorAvoidAdjacentSocketEffect ([EncounterStep] Add Cooler / Add Stove,
///   Inspired by Jules) a free socket with no effect on either side (GetIsolatedSocket);
/// - a Note goes where the keyboard puts it (GatherCandidateSockets): once any Note is down,
///   note n belongs on the sockets congruent to anchor socket + (n - anchor note) mod 7, a free
///   one first, else one holding a Cooler or Stove, which it replaces. Without a Note down, any
///   free socket. TRunConditionalMusicNoteHasValidSocket is "some candidate exists".
///
/// Sockets unlock with the board (live UnlockedSlots 120 at level 1, then Socket_2/7 at level 2
/// and Socket_1/8 at level 3), which is why both Jules runs opened with the Cooler on socket 3 and
/// the Dragons' opening Notes sat on 5 and 6 (ghost pool day 1: 43 boards, all on 3-6).
/// </summary>
public sealed class SocketBoard
{
    public sealed record Effect(RunData.CardMeta Card, string Tier, int? Note);

    public const int Count = 10;
    public readonly Effect?[] Sockets = new Effect?[Count];

    /// <summary>Unlocked sockets at a level: 3-6, then one more on each side per level.</summary>
    public static bool Unlocked(int socket, int level) => socket >= 4 - level && socket <= 5 + level;

    public static (int Low, int High) UnlockedRange(int level)
        => (Math.Max(0, 4 - level), Math.Min(Count - 1, 5 + level));

    public SocketBoard Clone()
    {
        var copy = new SocketBoard();
        Array.Copy(Sockets, copy.Sockets, Count);
        return copy;
    }

    public IEnumerable<(int Socket, Effect Effect)> All
        => Sockets.Select((e, i) => (i, e)).Where(p => p.e is not null).Select(p => (p.i, p.e!));

    public IEnumerable<string> Describe() => All.Select(p => $"{Short(p.Effect.Card.Name)}@{p.Socket}");

    /// <summary>"[Cooler] Socket Effect" -> "Cooler", "[A Note] Socket Effect" -> "A Note".</summary>
    public static string Short(string name)
        => name.StartsWith('[') && name.IndexOf(']') is var end && end > 0 ? name[1..end] : name;

    private bool Free(int socket, int level) => Sockets[socket] is null && Unlocked(socket, level);

    private int? Pick(List<int> candidates, Random rng)
        => candidates.Count == 0 ? null : candidates[rng.Next(candidates.Count)];

    /// <summary>GatherCandidateSockets: free keyboard sockets for the note, else overwritable ones.</summary>
    public List<int> NoteCandidates(int note, int level)
    {
        int start = 0, step = 1;
        var anchor = Array.FindIndex(Sockets, e => e?.Note is not null);
        if (anchor >= 0)
        {
            start = ((anchor + note - Sockets[anchor]!.Note!.Value) % 7 + 7) % 7;
            step = 7;
        }
        var free = new List<int>();
        for (var i = start; i < Count; i += step)
            if (Free(i, level)) free.Add(i);
        if (free.Count > 0) return free;
        var overwritable = new List<int>();
        for (var i = start; i < Count; i += step)
            if (Sockets[i] is { Note: null } && Unlocked(i, level)) overwritable.Add(i);
        return overwritable;
    }

    public bool CanPlaceNote(int note, int level) => NoteCandidates(note, level).Count > 0;

    /// <summary>Places a spawned effect; returns its socket, or null when there is no room.</summary>
    public int? Add(RunData.CardMeta card, string tier, int? note, bool avoidAdjacent, int level, Random rng)
    {
        int? socket;
        if (note is not null)
        {
            socket = Pick(NoteCandidates(note.Value, level), rng);
        }
        else
        {
            var free = Enumerable.Range(0, Count).Where(i => Free(i, level)).ToList();
            // "Avoid" adjacent effects; when every free socket touches one, any free socket
            // (assumption: the live runs never ran out of isolated sockets).
            var isolated = free.Where(i => (i == 0 || Sockets[i - 1] is null) && (i == Count - 1 || Sockets[i + 1] is null)).ToList();
            socket = Pick(avoidAdjacent && isolated.Count > 0 ? isolated : free, rng);
        }
        if (socket is null) return null;
        Sockets[socket.Value] = new Effect(card, tier, note);
        return socket;
    }
}
