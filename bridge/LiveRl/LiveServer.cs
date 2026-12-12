using BazaarSandbox.RunSim;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.LiveRl;

/// <summary>
/// The bridge for tools/live_rl/drive.py: one JSON request per stdin line, one JSON answer per stdout line (after a
/// first line with env-server's header). Stateless: every request carries the live snapshot and the run memory, and
/// every answer the memory updated.
///
///   {"op": "decide", "state": S, "memory": M}             -> kind, record (base64 env record), options, commands, derived
///   {"op": "choose", "state": S, "memory": M, "index": i}  -> commands for option i (automatic moves included)
///   {"op": "prefight", "state": S, "memory": M, "pvp": b}  -> commands (Rebalance + Arrange), Phi into the memory for a PvP
///   {"op": "layout", "state": S, "memory": M}              -> move commands to Arrange's layout
/// </summary>
public static class LiveServer
{
    public static int Execute(LiveWorld world, Stream protocol)
    {
        var output = new StreamWriter(protocol) { AutoFlush = true };
        var encoder = world.NewEncoder();
        output.WriteLine(JsonConvert.SerializeObject(Header(world)));
        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JObject reply;
            try { reply = Handle(world, encoder, JObject.Parse(line)); }
            catch (Exception e) { reply = new JObject { ["ok"] = false, ["error"] = e.ToString() }; }
            output.WriteLine(reply.ToString(Formatting.None));
        }
        return 0;
    }

    /// <summary>env-server's header for the frozen evaluation's flags (what Policy(header) is built from).</summary>
    public static JObject Header(LiveWorld world)
    {
        var h = JObject.FromObject(new
        {
            EnvServer.G, EnvServer.E, EnvServer.F, EnvServer.O, P = 1, XE = EnvServer.Encoder.XE, XR = EnvServer.Encoder.RunState, XC = EnvServer.Encoder.CombatState, X = EnvServer.Encoder.XO, W = 1,
            PL = EncounterPools.PL, PK = EnvServer.Encoder.PoolCards, vocab = world.Vocab.Count + 1, envs = 1,
            record_bytes = world.RecordBytesWithExtras, hero = world.Hero, split = world.Split, eval_from = world.EvalFrom,
            opponents = world.Opponents.Boards.Count, shaping = 0.0, placement = false, phi = true, targets = true, fates = true,
            sparring_reward = false, luck = false, crn = world.Crn, decision_kinds = EnvServer.DecisionKinds, option_kinds = EnvServer.OptionKinds,
            heroes = EnvServer.Heroes,
        });
        if (world.SellTargets) h["S"] = 1;
        if (world.OptEnt) h["OE"] = 1;
        return h;
    }

    private static JObject Handle(LiveWorld world, EnvServer.Encoder encoder, JObject request)
    {
        var op = (string?)request["op"] ?? "";
        if (op == "ping") return new JObject { ["ok"] = true };
        var snapshot = new LiveSnapshot((JObject)request["state"]!);
        var memory = LiveMemory.Parse(request["memory"]);
        var sim = RunSimulator.FromLive(world, snapshot, memory);
        var reply = new JObject { ["ok"] = true };
        switch (op)
        {
            case "decide":
            {
                var decision = sim.LiveDecide(snapshot, memory);
                reply["kind"] = decision.Kind;
                reply["reason"] = decision.Reason;
                reply["commands"] = new JArray(decision.Commands);
                if (decision.Decision is { } d)
                {
                    reply["record"] = Convert.ToBase64String(sim.LiveRecord(encoder, d, world.SellTargets, world.OptEnt));
                    reply["options"] = new JArray(d.Options.Select((o, i) => new JObject
                    {
                        ["label"] = decision.Choices[i].Label, ["op"] = decision.Choices[i].Op, ["kind"] = o.Kind,
                        ["card"] = o.Card?.ToString(), ["encounter"] = o.Encounter?.ToString(), ["tier"] = o.Tier, ["price"] = o.Price,
                        ["enchantment"] = o.Enchantment,
                        ["id"] = decision.Choices[i].Card?.Id ?? (decision.Choices[i].Held is { } h ? sim.LiveCards[h].Id : null),
                        ["record_index"] = EnvServer.ToRecordIndex(d.Options.Count, i),
                    }));
                }
                reply["derived"] = sim.LiveDerived();
                break;
            }
            case "sell-target-decide":
            {
                var soldId = (string?)request["id"] ?? throw new ArgumentException("sell-target-decide requires id");
                var decision = sim.LiveSellTargetDecide(soldId);
                if (decision is null || decision.Decision is null)
                {
                    reply["kind"] = "none";
                    reply["commands"] = new JArray(new JObject { ["op"] = "sell", ["id"] = soldId });
                }
                else
                {
                    var d = decision.Decision;
                    reply["kind"] = decision.Kind;
                    reply["record"] = Convert.ToBase64String(sim.LiveRecord(encoder, d, world.SellTargets, world.OptEnt));
                    reply["options"] = new JArray(d.Options.Select((o, i) => new JObject
                    {
                        ["label"] = decision.Choices[i].Label, ["op"] = decision.Choices[i].Op, ["kind"] = o.Kind,
                        ["card"] = o.Card?.ToString(), ["tier"] = o.Tier,
                        ["id"] = decision.Choices[i].Held is { } h ? sim.LiveCards[h].Id : null,
                        ["record_index"] = EnvServer.ToRecordIndex(d.Options.Count, i),
                    }));
                }
                break;
            }
            case "sell-target-choose":
            {
                var soldId = (string?)request["id"] ?? throw new ArgumentException("sell-target-choose requires id");
                var index = (int?)request["index"] ?? 0;
                reply["commands"] = new JArray(sim.LiveSellTargetChoose(memory, soldId, index));
                break;
            }
            case "choose":
            {
                var decision = sim.LiveDecide(snapshot, memory);
                var index = (int?)request["index"] ?? -1;
                if (decision.Decision is null || index < 0 || index >= decision.Choices.Count)
                    throw new ArgumentException($"no option {index} in a {decision.Kind} decision");
                reply["commands"] = new JArray(sim.LiveChoose(snapshot, memory, decision, index));
                break;
            }
            case "teacher-advance":
                // Remember only the observed, server-accepted human action. Never run Acquire/Arrange or
                // fabricate their automatic sales/moves while importing a demonstration.
                sim.LiveRemember(snapshot, memory, (string)request["action_op"]!,
                    (string?)request["id"], new LiveSnapshot((JObject)request["after"]!));
                break;
            case "prefight":
                reply["commands"] = new JArray(sim.LivePrefight(memory, (bool?)request["pvp"] ?? false));
                reply["phi"] = memory.Potential;
                break;
            case "fold":
            {
                // Debugging: the snapshot's cards with these Deltas (by card id) and the auras folded, as the solve sees them.
                reply["cards"] = sim.LiveFold((JObject?)request["deltas"] ?? new JObject());
                break;
            }
            case "layout":
                reply["commands"] = new JArray(sim.LiveLayout());
                break;
            default:
                throw new ArgumentException($"unknown op {op}");
        }
        reply["memory"] = memory.ToJson();
        reply["notes"] = new JArray(sim.LiveNotes.Distinct());
        return reply;
    }
}
