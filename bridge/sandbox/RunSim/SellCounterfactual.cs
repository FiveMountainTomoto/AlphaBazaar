using BazaarGameShared.Domain.Core.Types;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Counterfactual sell-target evaluation (--sell-cf). Evaluates every candidate k of a pending
/// AskSellTarget decision via in-place state snapshot & restore (never replacing Held object
/// references, never setting _dry=true which skips Dispatch, and never touching _seedCounter,
/// _rng, _intuition, _today, or static self-check counters).
/// </summary>
public sealed partial class RunSimulator
{
    private sealed class CounterfactualGuardPolicy : IRunPolicy
    {
        public static readonly CounterfactualGuardPolicy Instance = new();
        public int Choose(RunSimulator run, Decision decision)
            => throw new InvalidOperationException($"Nested Ask({decision.Kind}) during PeekSellTargets");
    }

    private bool _counterfactual;
    private int _cfSeed;
    private Random? _cfRng;
    private Func<Decision>? _saleNextDecision;

    public sealed record SellCfSample(RunObservation Observation, List<(Held Held, int Socket)> Placement, Decision? Decision);

    public sealed record SellCfResult(
        int CandidateCount,
        int SamplesPerCandidate,
        float[] StrengthMean,
        float[] StrengthSeVs0,
        byte[] CandidateChanged,
        List<SellCfSample> Samples);

    private readonly struct HeldSnap
    {
        public readonly RunData.CardMeta Card;
        public readonly string Tier;
        public readonly string? Enchantment;
        public readonly Lasting TemporaryEnchantment;
        public readonly string? EnchantmentBefore;
        public readonly Dictionary<ECardAttributeType, int> Deltas;
        public readonly Dictionary<ECardAttributeType, int> DayDeltas;
        public readonly Dictionary<ECardAttributeType, int> HourDeltas;
        public readonly HashSet<ECardTag> Tags;

        public HeldSnap(Held h)
        {
            Card = h.Card;
            Tier = h.Tier;
            Enchantment = h.Enchantment;
            TemporaryEnchantment = h.TemporaryEnchantment;
            EnchantmentBefore = h.EnchantmentBefore;
            Deltas = new Dictionary<ECardAttributeType, int>(h.Deltas);
            DayDeltas = new Dictionary<ECardAttributeType, int>(h.DayDeltas);
            HourDeltas = new Dictionary<ECardAttributeType, int>(h.HourDeltas);
            Tags = new HashSet<ECardTag>(h.Tags);
        }

        public void RestoreInto(Held h)
        {
            h.Card = Card;
            h.Tier = Tier;
            h.Enchantment = Enchantment;
            h.TemporaryEnchantment = TemporaryEnchantment;
            h.EnchantmentBefore = EnchantmentBefore;
            h.Deltas.Clear();
            foreach (var kv in Deltas) h.Deltas[kv.Key] = kv.Value;
            h.DayDeltas.Clear();
            foreach (var kv in DayDeltas) h.DayDeltas[kv.Key] = kv.Value;
            h.HourDeltas.Clear();
            foreach (var kv in HourDeltas) h.HourDeltas[kv.Key] = kv.Value;
            h.Tags.Clear();
            h.Tags.UnionWith(Tags);
        }
    }

    private static string FullMark(Held h)
        => $"{h.Card.Id}|{h.Tier}|{h.Enchantment ?? ""}|{string.Join(",", h.Gains.OrderBy(g => (int)g.Key).Select(g => $"{(int)g.Key}={g.Value}"))}|{string.Join(",", h.Tags.OrderBy(t => (int)t).Select(t => (int)t))}";

    private bool IsStochasticSell(Held sold)
    {
        if (!_data.CardRows.TryGetValue(sold.Card.Id, out var row) || row["Abilities"] is not JObject abilities) return false;
        var ids = J.At(row, "Tiers", sold.Tier, "AbilityIds") as JArray;
        foreach (var p in abilities.Properties())
        {
            if (ids is not null && ids.Count > 0 && !ids.Any(i => (string?)i == p.Name)) continue;
            if (p.Value is not JObject ability || (string?)J.At(ability, "Trigger", "$type") != "TTriggerOnCardSold") continue;
            var actType = (string?)J.At(ability, "Action", "$type");
            if (actType is "TActionCardTransform" or "TActionCardEnchantRandom" or "TActionCardAddTagsRandom")
                return true;
        }
        return false;
    }

    /// <summary>Runs counterfactual Sell(sold) for each candidate k in the currently paused AskSellTarget decision.
    /// Restores every single field and Held object in-place before returning.</summary>
    public SellCfResult PeekSellTargets(Held sold, bool computeStrength, bool captureObs, int stochasticSamples = 4)
    {
        InstallTransforms();
        var candidates = _sellCandidates ?? throw new InvalidOperationException("PeekSellTargets called outside AskSellTarget");
        var n = Math.Min(EnvServer.O, candidates.Count);
        var m = IsStochasticSell(sold) ? Math.Max(1, stochasticSamples) : 1;

        // Snapshot all mutable collections and Held objects IN-PLACE (preserve exact object identity!).
        var boardSnap = _board.ToList();
        var stashSnap = _stash.ToList();
        var skillsSnap = _skills.ToList();
        var heldSnaps = new Dictionary<Held, HeldSnap>(ReferenceEqualityComparer.Instance);
        foreach (var h in boardSnap.Concat(stashSnap).Concat(skillsSnap))
            heldSnaps.TryAdd(h, new HeldSnap(h));
        if (!heldSnaps.ContainsKey(sold)) heldSnaps[sold] = new HeldSnap(sold);

        var socketsSnap = _sockets.Clone();
        var placedSnap = _placed?.ToList();
        var boughtSnap = new HashSet<Held>(_boughtThisVisit);
        var excludedSnap = new HashSet<Guid>(_excluded);
        var visitsSnap = new Queue<Option>(_visits);
        var levelUpsSnap = new Queue<int>(_levelUpsDue);
        var windowSnap = _window?.ToList();
        var countersSnap = (int[])_counters.Clone();
        var (goldSnap, xpSnap, levelSnap, healthSnap, incomeSnap, prestigeSnap, regenSnap) =
            (_gold, _xp, _level, _healthMax, _income, _prestige, _regen);
        var (healthTodaySnap, healthHourSnap) = (_healthMaxToday, _healthMaxThisHour);
        var (rerollSnap, lastAcqSnap, seedCounterSnap) = (_rerollEncounters, _lastAcquired, _seedCounter);
        var (leftmostSnap, saleLayoutSnap, saleBoardSnap, sellCandsSnap) =
            (_leftmostOverride, _saleLayout?.ToList(), _saleBoard?.ToList(), _sellCandidates?.ToList());
        var strengthWinsSnap = _strengthWins;
        var policySnap = Policy;

        void RestoreAll()
        {
            foreach (var (h, snap) in heldSnaps) snap.RestoreInto(h);
            _board.Clear(); _board.AddRange(boardSnap);
            _stash.Clear(); _stash.AddRange(stashSnap);
            _skills.Clear(); _skills.AddRange(skillsSnap);
            _sockets = socketsSnap.Clone();
            _placed = placedSnap?.ToList();
            _boughtThisVisit.Clear(); _boughtThisVisit.UnionWith(boughtSnap);
            _excluded.Clear(); _excluded.UnionWith(excludedSnap);
            _visits.Clear(); foreach (var v in visitsSnap) _visits.Enqueue(v);
            _levelUpsDue.Clear(); foreach (var l in levelUpsSnap) _levelUpsDue.Enqueue(l);
            _window = windowSnap?.ToList();
            countersSnap.CopyTo(_counters, 0);
            (_gold, _xp, _level, _healthMax, _income, _prestige, _regen) =
                (goldSnap, xpSnap, levelSnap, healthSnap, incomeSnap, prestigeSnap, regenSnap);
            (_healthMaxToday, _healthMaxThisHour) = (healthTodaySnap, healthHourSnap);
            (_rerollEncounters, _lastAcquired, _seedCounter) = (rerollSnap, lastAcqSnap, seedCounterSnap);
            _leftmostOverride = leftmostSnap;
            _saleLayout = saleLayoutSnap?.ToList();
            _saleBoard = saleBoardSnap?.ToList();
            _sellCandidates = sellCandsSnap?.ToList();
            _strengthWins = strengthWinsSnap;
        }

        // Dedicated deterministic sparring roster for this (runSeed, day) — NEVER touches _intuition or _sparring!
        List<GhostPool.Board>? cfRoster = null;
        if (computeStrength)
        {
            var rosterRng = new Random(Seeds.Of(_runSeed ^ (_day * 31337), Seeds.Stream.Intuition, 991));
            var pool = SparringPool ?? _ghosts;
            cfRoster = Enumerable.Range(0, SparringPartners).Select(_ => pool.Pick(_day, rosterRng)).ToList();
        }

        var strengthMean = new float[n];
        var strengthSe = new float[n];
        var candChanged = new byte[n];
        var samples = new List<SellCfSample>(captureObs ? n * m : 0);
        // Per-candidate, per-partner mean score across m samples (for exact paired SE vs candidate 0).
        var perPartner = computeStrength && cfRoster is not null ? new double[n, cfRoster.Count] : null;

        // Precompute clean marks & state fingerprint BEFORE running any counterfactual mutations.
        var marksBefore = new string[n];
        for (var k = 0; k < n; k++) marksBefore[k] = FullMark(candidates[k]);
        string Fingerprint() => string.Join(";",
            _gold, _xp, _level, _healthMax, _income, _prestige, _regen, _seedCounter,
            _board.Count, _stash.Count, _skills.Count, _window?.Count ?? -1,
            string.Join(",", _counters),
            string.Join("|", _board.Concat(_stash).Concat(_skills).Select(FullMark)));
        var fpBefore = Fingerprint();

        // Deterministic base seed independent of real _seedCounter (so stochastic sells never peek future RNG).
        var cfBase = unchecked(_seedCounter * 131 + _day * 17 + _hour * 7 + 1000003);

        try
        {
            _counterfactual = true;
            // Keep Policy non-null so ShopOptions' Fits(...) check matches real policy mode, while blocking any nested Ask().
            Policy = CounterfactualGuardPolicy.Instance;
            for (var k = 0; k < n; k++)
            {
                var cand = candidates[k];
                var markBefore = marksBefore[k];
                var isSelf = ReferenceEquals(cand, sold);
                var anyChanged = false;
                double sSum = 0;

                for (var s = 0; s < m; s++)
                {
                    RestoreAll();
                    // Same seed sequence across all candidates k for sample s (CRN across candidates).
                    _cfSeed = cfBase + s * 1009;
                    _cfRng = new Random(Seeds.Of(_runSeed, Seeds.Stream.RunPhase, _cfSeed + 500009));
                    _leftmostOverride = k == 0 ? null : cand;

                    Sell(sold);
                    _leftmostOverride = null;
                    _saleLayout = null;

                    if (!isSelf && (FullMark(cand) != markBefore || (!_board.Contains(cand) && !_stash.Contains(cand))))
                        anyChanged = true;

                    if (captureObs)
                    {
                        Decision? decAfter = _saleNextDecision is not null ? _saleNextDecision() : null;
                        // Observe() clones _board/_stash/_skills/_window lists, but Held objects are restored in-place
                        // on the next iteration, so clone the Held instances inside the captured observation!
                        var obsAfter = CloneObservation(Observe(), Placement(), out var placedAfter);
                        samples.Add(new SellCfSample(obsAfter, placedAfter, decAfter));
                    }

                    if (computeStrength && cfRoster is not null)
                    {
                        double total = 0;
                        for (var p = 0; p < cfRoster.Count; p++)
                        {
                            var res = Fight(GhostPool.Build(_repo, cfRoster[p], ECombatantId.Opponent, "ghost"), _day * 1000 + p);
                            var score = res.Won ? 1.0 : res.Damage * 0.8;
                            total += score;
                            perPartner![k, p] += score / m;
                        }
                        sSum += cfRoster.Count == 0 ? 0.0 : total / cfRoster.Count;
                    }
                }

                candChanged[k] = (byte)(anyChanged ? 1 : 0);
                if (computeStrength) strengthMean[k] = (float)(sSum / m);
            }

            if (computeStrength && cfRoster is not null && cfRoster.Count > 1 && perPartner is not null)
            {
                var P = cfRoster.Count;
                for (var k = 1; k < n; k++)
                {
                    double sum = 0, sumSq = 0;
                    for (var p = 0; p < P; p++)
                    {
                        var d = perPartner[k, p] - perPartner[0, p];
                        sum += d;
                        sumSq += d * d;
                    }
                    var mean = sum / P;
                    var varD = Math.Max(0.0, (sumSq - P * mean * mean) / (P - 1));
                    strengthSe[k] = (float)Math.Sqrt(varD / P);
                }
            }
        }
        finally
        {
            _counterfactual = false;
            _cfRng = null;
            Policy = policySnap;
            RestoreAll();
            var fpAfter = Fingerprint();
            if (fpAfter != fpBefore)
                throw new InvalidOperationException($"PeekSellTargets state leak detected!\nBefore: {fpBefore}\nAfter:  {fpAfter}");
        }

        return new SellCfResult(n, m, strengthMean, strengthSe, candChanged, samples);
    }

    private static RunObservation CloneObservation(RunObservation o, List<(Held Held, int Socket)> placement,
                                                   out List<(Held Held, int Socket)> clonedPlacement)
    {
        var map = new Dictionary<Held, Held>(ReferenceEqualityComparer.Instance);
        Held Copy(Held h) => map.TryGetValue(h, out var c) ? c : map[h] = h.Clone();
        var board = o.Board.Select(Copy).ToList();
        var stash = o.Stash.Select(Copy).ToList();
        var skills = o.Skills.Select(Copy).ToList();
        clonedPlacement = placement.Select(p => (Copy(p.Held), p.Socket)).ToList();
        var sellVals = new Dictionary<Held, int>(ReferenceEqualityComparer.Instance);
        foreach (var kv in o.SellValues) sellVals[Copy(kv.Key)] = kv.Value;
        var bought = new HashSet<Held>(ReferenceEqualityComparer.Instance);
        foreach (var h in o.BoughtThisVisit) bought.Add(Copy(h));
        return o with
        {
            Board = board,
            Stash = stash,
            Skills = skills,
            SellValues = sellVals,
            BoughtThisVisit = bought,
        };
    }
}
