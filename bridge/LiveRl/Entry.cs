using BazaarSandbox.RunSim;

namespace BazaarSandbox.LiveRl;

/// <summary>
/// Entry point of the live build (tools/live_rl/build.sh compiles server main's sandbox with this file as
/// its StartupObject): the live bridge's commands, everything else straight to Program.Main, so the same
/// binary still runs env-server, play, real-fight... exactly as main's own build does.
///
///   live-bridge   --db GameData.db --ghosts ghost_pool.jsonl --sparring-copies opponent_copies.tsv --encounter-tiers T.json
///   live-fidelity --db ... (the same) --envs 4 --seed 900001 --report fidelity.jsonl
/// </summary>
public static class Entry
{
    public static int Main(string[] args)
    {
        var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "help";
        if (command is not ("live-bridge" or "live-fidelity")) return Program.Main(args);
        var dbPath = Arg(args, "--db") ?? throw new ArgumentException("--db GameData.db (the trial's 19.2 data)");
        if (Arg(args, "--vocab-db") is { } vocabDb) EnvServer.VocabDb = vocabDb;
        var protocol = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);  // nothing but the protocol on stdout
        var gains = Arg(args, "--ghost-gains");
        if (gains != "none" && (gains ?? Program.CacheFile(Program.GhostGainsData, "gains.json")) is { } path)
            GhostPool.GainsTable = GhostGains.Load(path);
        var repo = CardRepository.Load(dbPath);
        using var world = new LiveWorld(repo, dbPath, args);
        return command == "live-bridge" ? LiveServer.Execute(world, protocol) : LiveFidelity.Execute(world, args, protocol);
    }

    internal static string? Arg(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
