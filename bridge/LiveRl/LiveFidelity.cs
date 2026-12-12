using System.Reflection;
using BazaarSandbox.LiveRl;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// The fidelity check (tools/live_rl/check_fidelity.py): env-server as the frozen evaluation runs it (split eval,
/// --phi-feature, --pools, --targets; the same protocol, header and records, so tools/rl/bazaar_env.py drives it
/// with the champion policy), and at every decision the run's state is also written as a live snapshot
/// (ExportLive), read back by the bridge (FromLive, LiveDecide) and its record compared with env-server's, field
/// by field, into --report. Before each PvP the board is exported too, and the bridge's Phi (Strength() on the
/// snapshot, the same sparring boards) is compared with the run's. Nothing the bridge does reaches the run: it
/// works on its own RunSimulator and encoder, and the run's transform picker and the engine's instance counter
/// are put back after it.
///
///   live-fidelity --db D --ghosts G --sparring-copies C --encounter-tiers T [--envs 4] [--seed 900001] --report R
/// </summary>
public static class LiveFidelity
{
    private static readonly FieldInfo NextInstanceId = typeof(CardInstance).GetField("_nextId", BindingFlags.NonPublic | BindingFlags.Static)!;

    public static int Execute(LiveWorld world, string[] args, Stream protocol)
    {
        var envs = int.TryParse(Entry.Arg(args, "--envs"), out var n) ? n : 4;
        var baseSeed = int.TryParse(Entry.Arg(args, "--seed"), out var s) ? s : 1;
        using var report = new StreamWriter((Entry.Arg(args, "--report") ?? "fidelity_SEED.jsonl").Replace("SEED", baseSeed.ToString()));
        var gate = new object();
        void Report(JObject line)
        {
            lock (gate) report.WriteLine(line.ToString(Formatting.None));
        }
        var encoder = world.NewEncoder();
        var bridgeEncoder = world.NewEncoder();
        var checkEncoder = world.NewEncoder();
        // --no-check: env-server alone (the eval flags, this world's GameData and vocabulary), no bridge at the decisions.
        var check = !args.Contains("--no-check");
        var slots = Enumerable.Range(0, envs).Select(i => new Slot(world, baseSeed + i, envs, bridgeEncoder, checkEncoder, Report, check)).ToList();
        var header = JsonConvert.SerializeObject(new
        {
            EnvServer.G, EnvServer.E, EnvServer.F, EnvServer.O, P = 1, XE = EnvServer.Encoder.XE, XR = EnvServer.Encoder.RunState, XC = EnvServer.Encoder.CombatState, X = EnvServer.Encoder.XO, W = 1,
            PL = EncounterPools.PL, PK = EnvServer.Encoder.PoolCards, vocab = world.Vocab.Count + 1, envs,
            record_bytes = LiveWorld.RecordBytes, hero = world.Hero, split = world.Split, eval_from = world.EvalFrom,
            opponents = world.Opponents.Boards.Count, shaping = 0.0, placement = false, phi = true, targets = true, fates = true,
            sparring_reward = false, luck = false, crn = world.Crn, decision_kinds = EnvServer.DecisionKinds, option_kinds = EnvServer.OptionKinds,
            heroes = EnvServer.Heroes,
        });
        var output = new BinaryWriter(new BufferedStream(protocol, 1 << 16));
        output.Write(System.Text.Encoding.UTF8.GetBytes(header + "\n"));
        output.Flush();
        var input = new BinaryReader(Console.OpenStandardInput());
        foreach (var slot in slots) slot.Begin();
        foreach (var slot in slots) encoder.Write(output, slot.Observation!, slot.Pending, 0, false, placement: slot.Placement);
        output.Flush();
        while (true)
        {
            int[] actions;
            try
            {
                actions = Enumerable.Range(0, envs).Select(_ => input.ReadInt32()).ToArray();
            }
            catch (EndOfStreamException)
            {
                report.Flush();
                return 0;
            }
            for (var i = 0; i < envs; i++)
            {
                var slot = slots[i];
                var (winsBefore, potentialBefore) = (slot.Observation!.Wins, slot.Observation.Potential);
                slot.Step(EnvServer.FromRecordIndex(slot.Pending?.Options.Count ?? 0, actions[i]));
                // env-server's reward with the eval flags: the step's PvP wins, shaping 0, no sparring reward or luck.
                if (slot.Finished)
                {
                    var reward = (float)(slot.Observation!.Wins - winsBefore) - 0 + (float)(0.0 * (0 - potentialBefore));
                    var totals = slot.Totals;
                    slot.Step(0);
                    encoder.Write(output, slot.Observation!, slot.Pending, reward, true, totals, slot.Placement);
                }
                else
                {
                    var o = slot.Observation!;
                    var reward = (float)(o.Wins - winsBefore) - 0 + (float)(0.0 * (o.Potential - potentialBefore));
                    encoder.Write(output, o, slot.Pending, reward, false, placement: slot.Placement);
                }
            }
            output.Flush();
        }
    }

    /// <summary>One run on its own thread, paused at every decision (EnvServer.Slot), checked at each.</summary>
    private sealed class Slot : IRunPolicy
    {
        private readonly LiveWorld _world;
        private readonly EnvServer.Encoder _bridgeEncoder, _checkEncoder;
        private readonly Action<JObject> _report;
        private readonly SemaphoreSlim _toRun = new(0), _toServer = new(0);
        private readonly int _firstSeed, _stride;
        private int _action, _episode, _seed, _kept, _exportedKept;
        private RunSimulator? _sim;
        private LiveExportContext _ctx = new();
        private (JObject State, LiveMemory Memory, int Day, List<string> Board)? _prePvp;

        public Decision? Pending;
        public RunObservation? Observation;
        public List<(Held Held, int Socket)>? Placement;
        public bool Finished;
        public (int Wins, int Losses, int Days) Totals;

        private readonly bool _check;

        public Slot(LiveWorld world, int firstSeed, int stride, EnvServer.Encoder bridgeEncoder, EnvServer.Encoder checkEncoder, Action<JObject> report, bool check)
            => (_world, _firstSeed, _stride, _bridgeEncoder, _checkEncoder, _report, _check) = (world, firstSeed, stride, bridgeEncoder, checkEncoder, report, check);

        public int Choose(RunSimulator run, Decision decision)
        {
            Pending = decision;
            Observation = run.Observe();
            Placement = run.Placement();
            if (_check)
            {
                Isolated(run, () => CheckPhi(run));
                Isolated(run, () => Check(run, decision));
            }
            _toServer.Release();
            _toRun.Wait();
            Learn(run, decision, _action);
            return _action;
        }

        public void Begin()
        {
            new Thread(Loop) { IsBackground = true, Name = $"fidelity-{_firstSeed}" }.Start();
            _toServer.Wait();
        }

        public void Step(int action)
        {
            _action = action;
            _sim?.InstallTransforms();
            _toRun.Release();
            _toServer.Wait();
        }

        private void Loop()
        {
            while (true)
            {
                Finished = false;
                _seed = _firstSeed + _episode * _stride;
                _sim = _world.NewRun(_seed);
                _sim.Policy = this;
                _ctx = new LiveExportContext();
                _prePvp = null;
                var sim = _sim;
                if (_check)
                    _sim.FightProbe = (run, _, pvp) =>
                    {
                        if (pvp) Isolated(run, () => PrePvp(run));
                    };
                var result = _sim.Run(_seed);
                if (_check) Isolated(sim, () => CheckPhi(sim));
                _episode++;
                Observation = _sim.Observe();
                Placement = _sim.Placement();
                Totals = ((int)result["wins"]!, (int)result["losses"]!, (int)result["lastDay"]!);
                Pending = null;
                Finished = true;
                _toServer.Release();
                _toRun.Wait();
            }
        }

        /// <summary>Runs bridge work so the run cannot tell: the engine's instance counter and the run's transform picker are restored.</summary>
        private static void Isolated(RunSimulator run, Action work)
        {
            var counter = (int)NextInstanceId.GetValue(null)!;
            try { work(); }
            finally
            {
                NextInstanceId.SetValue(null, counter);
                run.InstallTransforms();
            }
        }

        /// <summary>The encounter context, as the live driver keeps it, from what the run chose.</summary>
        private void Learn(RunSimulator run, Decision decision, int index)
        {
            var option = index >= 0 && index < decision.Options.Count ? decision.Options[index] : decision.Options[^1];
            if (decision.Kind != "shop") _ctx.ShopOpen = false;
            switch (decision.Kind)
            {
                case "encounter" when option.Kind is "merchant" or "event" or "pedestal":
                    Reset(option.Encounter);
                    if (option.Kind == "pedestal") _ctx.Pedestal = option.Encounter;
                    break;
                case "monster":
                    Reset(null);
                    _ctx.Monster = option.Encounter;
                    break;
                case "event_step":
                    _ctx.Steps.Add(option.Encounter!.Value);
                    break;
                case "levelup":
                    Reset(null);
                    _ctx.LevelUp = option.Encounter;
                    if (option.Encounter is { } id && _world.Data.EncounterRows.TryGetValue(id, out var row) && (string?)row["$type"] == "TCardEncounterPedestal")
                        _ctx.Pedestal = id;
                    break;
                case "shop" when option.Kind == "reroll":
                    _ctx.RerollsDone++;
                    break;
            }
        }

        private void Reset(Guid? encounter)
        {
            _ctx.Encounter = encounter;
            _ctx.LevelUp = _ctx.Monster = _ctx.Pedestal = null;
            _ctx.Steps.Clear();
        }

        /// <summary>Fates deals Futura after a lost PvP; the run notes it in today's choices.</summary>
        private void NoteFates(RunSimulator run)
        {
            var choices = (JArray?)run.ExportToday["choices"];
            if (choices is null) return;
            if (_ctx.ChoicesDay != run.ExportDay) (_ctx.ChoicesDay, _ctx.ChoicesSeen) = (run.ExportDay, 0);
            for (var i = Math.Max(0, _ctx.ChoicesSeen); i < choices.Count; i++)
                if (((string?)choices[i] ?? "").StartsWith("fates:")) Reset(_world.Data.FatesEncounter);
            _ctx.ChoicesSeen = choices.Count;
        }

        private void Check(RunSimulator run, Decision decision)
        {
            NoteFates(run);
            if (decision.Kind == "shop")
            {
                if (!_ctx.ShopOpen || _ctx.ShopSource != decision.Source) _ctx.RerollsDone = 0;
                (_ctx.ShopOpen, _ctx.ShopSource) = (true, decision.Source);
            }
            var line = new JObject
            {
                ["seed"] = _seed, ["day"] = Observation!.Day, ["hour"] = Observation.Hour, ["kind"] = decision.Kind,
                ["options"] = decision.Options.Count,
            };
            var expected = run.LiveRecordWith(_checkEncoder, Observation, decision, Placement);
            var (exported, skip) = run.ExportLive(decision, _ctx);
            if (exported is null)
            {
                line["skip"] = skip;
                _report(line);
                return;
            }
            var memory = run.ExportMemory(_ctx);
            var snapshot = new LiveSnapshot(JObject.Parse(exported.ToString(Formatting.None)));
            var bridge = RunSimulator.FromLive(_world, snapshot, LiveMemory.Parse(memory.ToJson()));
            var live = bridge.LiveDecide(snapshot, LiveMemory.Parse(memory.ToJson()));
            line["bridge_kind"] = live.Kind;
            if (run.DeltaDiff(bridge, exported) is { Count: > 0 } deltaDiff)
            {
                line["delta_diff"] = deltaDiff;
                if (_exportedKept++ < 3)
                {
                    line["exported"] = exported;
                    line["memory"] = memory.ToJson();
                }
            }
            if (bridge.LiveNotes.Count > 0) line["notes"] = new JArray(bridge.LiveNotes);
            if (live.Decision is null)
            {
                line["mismatch"] = "no decision";
                line["reason"] = live.Reason;
                _report(line);
                return;
            }
            var got = bridge.LiveRecord(_bridgeEncoder, live.Decision);
            RecordDiff.Compare(expected, got, line);
            // Both records of a decision that is not byte-identical, for scoring the policy on each (capped).
            if (!(bool)line["exact"]! && _kept++ < 400)
            {
                line["want"] = Convert.ToBase64String(expected);
                line["got"] = Convert.ToBase64String(got);
            }
            line["bridge_options"] = live.Decision.Options.Count;
            _report(line);
        }

        private void PrePvp(RunSimulator run)
        {
            NoteFates(run);
            var (state, _) = run.ExportLive(new Decision("pvp", new List<DecisionOption> { new("fight") }), _ctx);
            _prePvp = (state!, run.ExportMemory(_ctx), run.ExportDay, run.ExportBoard.Select(h => h.Card.Id.ToString()).OrderBy(x => x).ToList());
        }

        /// <summary>After a PvP: the bridge's Phi from the exported pre-fight board and the same sparring boards against the run's.</summary>
        private void CheckPhi(RunSimulator run)
        {
            if (_prePvp is not { } pre) return;
            _prePvp = null;
            var indices = run.SparringIndices(pre.Day);
            var line = new JObject { ["seed"] = _seed, ["day"] = pre.Day, ["kind"] = "phi", ["sim"] = run.Potential,
                ["board"] = new JArray(run.ExportBoard.Select(h => h.Card.Name).OrderBy(x => x)) };
            if (indices is null || indices.Any(i => i < 0))
            {
                line["skip"] = "sparring boards not found";
                _report(line);
                return;
            }
            var memory = LiveMemory.Parse(pre.Memory.ToJson());
            memory.Sparring = indices;
            var snapshot = new LiveSnapshot(JObject.Parse(pre.State.ToString(Formatting.None)));
            var bridge = RunSimulator.FromLive(_world, snapshot, memory);
            bridge.LivePrefight(memory, pvp: true, rebalance: false);
            line["bridge"] = memory.Potential;
            line["equal"] = memory.Potential.Equals(run.Potential);
            // The bridge's own Rebalance on that board: does it field the same cards (ties in Score break by order)?
            var again = RunSimulator.FromLive(_world, snapshot, LiveMemory.Parse(pre.Memory.ToJson()));
            var commands = again.LivePrefight(LiveMemory.Parse(pre.Memory.ToJson()), pvp: false);
            line["rebalance_same"] = again.ExportBoard.Select(h => h.Card.Id.ToString()).OrderBy(x => x).SequenceEqual(pre.Board);
            line["rebalance_commands"] = commands.Count;
            _report(line);
        }
    }
}

/// <summary>Field-by-field comparison of two env records (the eval header's layout).</summary>
internal static class RecordDiff
{
    private const int G = EnvServer.G, E = EnvServer.E, F = EnvServer.F, O = EnvServer.O;
    private static readonly int XE = EnvServer.Encoder.XE, XO = EnvServer.Encoder.XO, PL = EncounterPools.PL, PK = EnvServer.Encoder.PoolCards;

    /// <summary>Field name, offset, element size, elements per entity (or option), and whether it is per entity,
    /// per option or global. reward, done and the run totals are not model inputs and are left out.</summary>
    private static readonly List<(string Name, int Offset, int Size, int Per, char Axis)> Fields = Layout();

    private static List<(string, int, int, int, char)> Layout()
    {
        var fields = new List<(string, int, int, int, char)>();
        var at = 0;
        void Add(string name, int size, int count, int per, char axis)
        {
            fields.Add((name, at, size, per, axis));
            at += size * count;
        }
        Add("global", 4, G, G, 'g');
        Add("ent_card", 4, E, 1, 'e'); Add("ent_tier", 4, E, 1, 'e'); Add("ent_type", 4, E, 1, 'e'); Add("ent_feat", 4, E * F, F, 'e');
        Add("opt_kind", 4, O, 1, 'o'); Add("opt_card", 4, O, 1, 'o'); Add("opt_enc", 4, O, 1, 'o'); Add("opt_tier", 4, O, 1, 'o');
        Add("opt_price", 4, O, 1, 'o'); Add("opt_feat", 4, O * F, F, 'o'); Add("mask", 1, O, 1, 'o');
        Add("reward", 4, 1, 1, 'x'); Add("done", 1, 1, 1, 'x'); Add("ep_wins", 4, 1, 1, 'x'); Add("ep_losses", 4, 1, 1, 'x'); Add("ep_days", 4, 1, 1, 'x');
        Add("ent_pos", 4, E, 1, 'e'); Add("ent_x", 4, E * XE, XE, 'e'); Add("opt_x", 4, O * XO, XO, 'o');
        Add("opt_pool", 4, O * PL, PL, 'o'); Add("opt_pool_card", 4, O * PK, PK, 'o'); Add("opt_pool_tier", 4, O * PK, PK, 'o'); Add("opt_pool_w", 4, O * PK, PK, 'o');
        return fields;
    }

    private static string Slice(byte[] r, (string Name, int Offset, int Size, int Per, char Axis) f, int i)
        => Convert.ToHexString(r, f.Offset + i * f.Size * f.Per, f.Size * f.Per);

    private static int Count(byte[] r, string name)
    {
        var f = Fields.First(x => x.Name == name);
        var n = 0;
        for (var i = 0; i < (f.Axis == 'e' ? E : O); i++)
            if (name == "mask" ? r[f.Offset + i] != 0 : BitConverter.ToInt32(r, f.Offset + 4 * i) != 0) n++;
        return n;
    }

    /// <summary>Exact bytes (inputs only), then order-free: entities and options as multisets of their rows (the
    /// policy is equivariant in both), and per field which rows differ once matched on identity.</summary>
    public static void Compare(byte[] want, byte[] got, JObject line)
    {
        line["exact"] = Fields.Where(f => f.Axis != 'x').All(f => Same(want, got, f));
        var globals = new JArray();
        var g = Fields[0];
        for (var i = 0; i < G; i++)
            if (BitConverter.ToSingle(want, g.Offset + 4 * i) != BitConverter.ToSingle(got, g.Offset + 4 * i))
                globals.Add(new JArray(i, BitConverter.ToSingle(want, g.Offset + 4 * i), BitConverter.ToSingle(got, g.Offset + 4 * i)));
        if (globals.Count > 0) line["global_diff"] = globals;
        foreach (var axis in new[] { 'e', 'o' })
        {
            var fields = Fields.Where(f => f.Axis == axis).ToList();
            var (nw, ng) = axis == 'e' ? (Count(want, "ent_type"), Count(got, "ent_type")) : (Count(want, "mask"), Count(got, "mask"));
            List<string[]> Rows(byte[] r, int count) => Enumerable.Range(0, count).Select(i => fields.Select(f => Slice(r, f, i)).ToArray()).ToList();
            var a = Rows(want, nw);
            var b = Rows(got, ng);
            var name = axis == 'e' ? "entities" : "options";
            line[name] = nw;
            if (nw != ng) line[name + "_count"] = new JArray(nw, ng);
            var sameSet = a.Select(r => string.Join("|", r)).OrderBy(x => x).SequenceEqual(b.Select(r => string.Join("|", r)).OrderBy(x => x));
            line[name + "_same"] = sameSet;
            if (sameSet) continue;
            // Match rows on identity (entities: type, card, tier; options: kind, card, encounter, tier), then count fields.
            var key = axis == 'e' ? new[] { "ent_type", "ent_card", "ent_tier" } : new[] { "opt_kind", "opt_card", "opt_enc", "opt_tier" };
            var keyAt = key.Select(k => fields.FindIndex(f => f.Name == k)).ToArray();
            string Key(string[] row) => string.Join("|", keyAt.Select(k => row[k]));
            var left = b.ToList();
            var diff = new JObject();
            var unmatched = 0;
            foreach (var row in a)
            {
                var match = left.Where(r => Key(r) == Key(row)).OrderBy(r => fields.Select((_, k) => r[k] == row[k] ? 0 : 1).Sum()).FirstOrDefault();
                if (match is null)
                {
                    unmatched++;
                    continue;
                }
                left.Remove(match);
                for (var k = 0; k < fields.Count; k++)
                    if (row[k] != match[k]) diff[fields[k].Name] = ((int?)diff[fields[k].Name] ?? 0) + 1;
            }
            if (unmatched > 0 || left.Count > 0) diff["unmatched"] = new JArray(unmatched, left.Count);
            line[name + "_diff"] = diff;
        }
    }

    private static bool Same(byte[] a, byte[] b, (string Name, int Offset, int Size, int Per, char Axis) f)
    {
        var count = f.Axis == 'g' ? 1 : f.Axis == 'e' ? E : O;
        return a.AsSpan(f.Offset, f.Size * f.Per * count).SequenceEqual(b.AsSpan(f.Offset, f.Size * f.Per * count));
    }
}

public sealed partial class RunSimulator
{
    /// <summary>Held cards whose Deltas the bridge solved differently from the run's own (matched by the export's ids).</summary>
    internal JArray DeltaDiff(RunSimulator bridge, JObject exported)
    {
        var diff = new JArray();
        var byId = bridge.LiveCards.ToDictionary(p => p.Value.Id, p => p.Key);
        foreach (var h in _board.Concat(_stash).Concat(_skills))
        {
            var id = ExportId(h, _skills.Contains(h) ? "skl" : "itm");
            if (!byId.TryGetValue(id, out var other)) continue;
            JObject D(Held x) => new(x.Deltas.Where(p => p.Value != 0).OrderBy(p => (int)p.Key).Select(p => new JProperty(p.Key.ToString(), p.Value)));
            var (a, b) = (D(h), D(other));
            if (JToken.DeepEquals(a, b)) continue;
            var card = ((JArray)exported["cards"]!).OfType<JObject>().FirstOrDefault(c => (string?)c["id"] == id);
            diff.Add(new JObject { ["name"] = h.Card.Name, ["tier"] = h.Tier, ["sim"] = a, ["bridge"] = b, ["live"] = card?["attributes"],
                                   ["section"] = card?["section"], ["socket"] = card?["socket"] });
        }
        return diff;
    }

    /// <summary>env-server's record of a decision from the observation it took at Choose (reward 0, not done).</summary>
    internal byte[] LiveRecordWith(EnvServer.Encoder encoder, RunObservation o, Decision decision, List<(Held Held, int Socket)>? placement)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
            encoder.Write(writer, o, decision, 0, false, placement: placement);
        return buffer.ToArray();
    }
}
