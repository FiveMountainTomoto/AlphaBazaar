using System.Reflection;
using BazaarSandbox.RunSim;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.LiveRl;

/// <summary>
/// What the frozen evaluation's env-server holds for a run, built by env-server's own code: RunData, the eval
/// split's opponents, the prior (train boards), the run config with the live-measured encounter tiers, the
/// vocabulary, and Phi's sparring pool (train boards weighted by the trial's opponent_copies.tsv). EnvServer.World
/// and EnvServer.Weighted are private; they are called by reflection rather than copied, so the bridge cannot
/// drift from them.
/// </summary>
public sealed class LiveWorld : IDisposable
{
    public readonly CardRepository Repo;
    public readonly RunData Data;
    public readonly GhostPool Opponents;
    public readonly Prior Prior;
    public readonly RunConfig Config;
    public readonly Dictionary<Guid, int> Vocab;
    /// <summary>The GameData the vocabulary is numbered from (--vocab-db; default --db).</summary>
    public readonly string VocabDb;
    public readonly GhostPool Sparring;
    public readonly string Hero, Split, DbPath, GhostsPath, SparringPath, TiersPath;
    public readonly string? EvalFrom;
    public readonly bool Crn;
    public readonly bool SellTargets;
    public readonly bool OptEnt;
    public readonly IPlacementProvider? PlacementProvider;
    private readonly IDisposable? _placementDisposable;
    /// <summary>Every encounter a level's reward query can deal (to tell a level-up page from its reward's).</summary>
    public readonly HashSet<Guid> LevelUpIds = new();
    /// <summary>Items' and skills' GameData rows (their auras, enchantments' auras included).</summary>
    public static readonly Dictionary<Guid, JObject> CardRows = new();

    public LiveWorld(CardRepository repo, string dbPath, string[] args)
    {
        string Need(string key) => Entry.Arg(args, key) ?? throw new ArgumentException($"{key} PATH");
        Repo = repo;
        DbPath = dbPath;
        Hero = Entry.Arg(args, "--hero") ?? "Vanessa";
        Split = Entry.Arg(args, "--split") ?? "eval";
        var rawEvalFrom = Entry.Arg(args, "--eval-from");
        EvalFrom = rawEvalFrom is "none" or "" ? null : rawEvalFrom ?? "2026-10-13";
        Crn = args.Contains("--crn");
        SellTargets = args.Contains("--sell-targets");
        OptEnt = args.Contains("--opt-ent") || SellTargets;
        GhostsPath = Need("--ghosts");
        SparringPath = Need("--sparring-copies");
        TiersPath = Need("--encounter-tiers");
        if (!File.Exists(TiersPath)) throw new FileNotFoundException(TiersPath);
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        var world = typeof(EnvServer).GetMethod("World", any)!
            .Invoke(null, new object?[] { dbPath, GhostsPath, Hero, Split, EvalFrom, TiersPath })!;
        (Data, Opponents, Prior, Config, Vocab) = ((RunData, GhostPool, Prior, RunConfig, Dictionary<Guid, int>))world;
        // The policy's vocabulary is the one it was trained with: ids numbered from that GameData. A newer GameData (the
        // live client's) can add ids, and one added id renumbers every id sorted after it; ids it does not know are 0,
        // as env-server writes any unknown id.
        VocabDb = Entry.Arg(args, "--vocab-db") ?? dbPath;
        if (VocabDb != dbPath) Vocab = EnvServer.Vocabulary(VocabDb);
        Sparring = (GhostPool)typeof(EnvServer).GetMethod("Weighted", any)!.Invoke(null, new object?[] { GhostsPath, SparringPath, EvalFrom })!;
        // Live only: how many pool boards Phi (Strength) fights each day. Training keeps RunSimulator's default (3);
        // live can afford more, which makes the policy's Phi input a steadier estimate.
        if (Entry.Arg(args, "--sparring-partners") is { } partners) RunSimulator.SparringPartners = int.Parse(partners);
        var providerName = Entry.Arg(args, "--placement-provider");
        if (providerName is "model" or "model-pick")
        {
            var pickPool = Entry.Arg(args, "--pick-objective") == "versus"
                ? GhostPool.Load(GhostsPath).Where(b => GhostPool.Trains(b, EvalFrom))
                : null;
            var model = ModelPlacement.FromArgs(Need("--placement-model"), providerName == "model-pick", k => Entry.Arg(args, k), repo, pickPool);
            PlacementProvider = model;
            _placementDisposable = model;
        }
        else if (providerName == "calculator")
        {
            PlacementProvider = new CalculatorPlacement();
        }
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Data FROM cards";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (JObject.Parse(reader.GetString(0)) is var row && (string?)row["$type"] is "TCardItem" or "TCardSkill"
                    && Guid.TryParse((string?)row["Id"], out var id))
                    CardRows[id] = row;
        }
        foreach (var query in Data.LevelUpRewards.Values)
            foreach (var id in query.SelectTokens("Groups[*].Filters[*].Ids[*]").Select(t => (string?)t))
                if (Guid.TryParse(id, out var g)) LevelUpIds.Add(g);
    }

    /// <summary>A run as env-server makes one in the frozen evaluation (--phi-feature --pools --targets, split eval).</summary>
    public RunSimulator NewRun(int seed)
    {
        var sim = new RunSimulator(Data, Repo, Opponents, Prior, Config, seed)
            { TrackPotential = true, SparringPool = Sparring, PolicyTargets = true, PlacementProvider = PlacementProvider, Crn = Crn };
        if (SellTargets && typeof(RunSimulator).GetProperty("PolicySellTargets") is { } prop)
            prop.SetValue(sim, true);
        return sim;
    }

    public void Dispose() => _placementDisposable?.Dispose();

    /// <summary>env-server's encoder with the eval flags: positions, Phi, extras, Fates, pools.</summary>
    internal EnvServer.Encoder NewEncoder()
    {
        var encoder = new EnvServer.Encoder(Vocab, Hero, Data) { Positions = true, Phi = true, Extras = true, Fates = true };
        encoder.Pools = new EncounterPools(Data, Hero, encoder.Features);
        return encoder;
    }

    /// <summary>env-server's record size with the eval flags (header record_bytes).</summary>
    public static int RecordBytes => EnvServer.Record.Bytes + EnvServer.E * 4 + (EnvServer.E * EnvServer.Encoder.XE + EnvServer.O * EnvServer.Encoder.XO) * 4
                                     + EnvServer.O * EncounterPools.PL * 4 + EnvServer.O * EnvServer.Encoder.PoolCards * 12;

    /// <summary>Record size including optional --sell-targets (S=1: E+1 bytes) and --opt-ent (OE=1: O bytes) trailers.</summary>
    public int RecordBytesWithExtras => RecordBytes + (SellTargets ? EnvServer.E + 1 : 0) + (OptEnt ? EnvServer.O : 0);
}
