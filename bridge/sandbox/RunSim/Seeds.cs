namespace BazaarSandbox.RunSim;

/// <summary>
/// Seeds for System.Random that are independent of each other. new Random(seed) (the seeded,
/// .NET Framework-compatible generator) is linear in its seed: for seeds s and s + d every draw
/// of the second stream is the first one's plus a constant that depends only on d and the draw's
/// position, modulo 1, at every position (20,000 seed pairs, draws 0-199: lag-1 correlation up to
/// 0.99 for d = 1, 1000, 1009 or 7919; the offsets' circular concentration 1.000). So the
/// run phase's consecutive dispatch seeds made Crypto's hourly value cycle 4, 1, 4, 1... and runs
/// seeded base + i dealt their shops in lockstep. A seed taken through SplitMix64 from the parts
/// that identify the stream (run seed, purpose, counter) breaks that (lag-1 correlation 0.02, the
/// sampling noise; concentration 0.004) and stays deterministic for a given run seed.
/// </summary>
public static class Seeds
{
    /// <summary>The purposes a run draws seeds for, so two streams of one run never share one. Pvp, PvpFight, Shop and
    /// MonsterFight are drawn only with RunSimulator.Crn (common random numbers): each keyed by where in the run it is, not
    /// by how many draws came before, so sibling runs that part at one decision meet the same opponents, fights and shelves.</summary>
    public enum Stream
    {
        Run = 1, Intuition = 2, RunPhase = 3, MidgameStart = 4, OwnStarts = 5, Arena = 6, GhostGains = 7,
        Pvp = 8, PvpFight = 9, Shop = 10, MonsterFight = 11, Withhold = 12, BadStarts = 13, HumanStarts = 14, PivotStarts = 15, Collapse = 16, StashSeed = 17,
    }

    /// <summary>A non-negative int seed from the parts, each folded in through SplitMix64.</summary>
    public static int Of(long a, Stream stream, long counter = 0)
    {
        var h = Mix((ulong)a);
        h = Mix(h ^ (ulong)stream);
        h = Mix(h ^ (ulong)counter);
        return (int)(h & 0x7fffffff);
    }

    /// <summary>SplitMix64's finaliser (Steele, Lea and Flood 2014).</summary>
    public static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }
}
