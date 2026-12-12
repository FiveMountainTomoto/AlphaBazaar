using BazaarGameShared.Domain.Core.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Data for a placement model that reads the cards and answers with the whole layout at once
/// (tools/placement_model): random lineups placed by the calculator, and scores for a model's layouts.
///
///   place-data --ghosts PATH --samples N [--first 0] [--extra 4] [--random 0.3] [--drop 0.15] [--objective output|hybrid|versus] [--finalists 10] [--near 0.01 | --near-abs 0.03]
///              [--horizon 10000] [--search-vs 16] [--search-seeds 2] [--check-seeds 6] [--include-current] [--max-pieces 16] [--effect-share 0] [--dense-share 0]
///              [--budget 300] [--eval-from yyyy-MM-dd] [--shard 0 --shards 1] [--threads N] [--seed 1] [--search-seed N]
///              --out data.jsonl
///   place-score --data data.jsonl --pred pred.jsonl [--ghosts PATH --vs 16 --seeds 2] [--threads N] --out scores.jsonl
///   place-rank --data data.jsonl --candidates candidates.jsonl [--objective output|versus|strength] [--ghosts PATH --vs 16 --salt 0] [--seeds 2 (versus: 1)]
///              [--win-hp 0 --loss-damage 0.55 --loss-time 0.25 --time-ms 30000 (strength)] [--opp-day-shift 0] [--threads N] --out ranks.jsonl
///
/// A lineup starts from a real board recorded before --eval-from (either side): its hero, day,
/// level, health, skills and socket effects. Its candidate items are, with chance --random, 3 to 10
/// items drawn from that hero's same-day boards; otherwise the board's own items, each dropped
/// with chance --drop, plus up to --extra items from the hero's same-day boards (the stash's
/// candidates). At most 20 cells of candidates, shuffled, and no current layout: the calculator
/// picks what fights and where from scratch, and that is the label. Its other finalists (--finalists,
/// scored on the same check seeds) within --near of the label's score are written as alts: layouts
/// as good as the label, which the model may learn as well. Samples are i = --first .. --first + N - 1,
/// and sample i is the same lineup for any shard count.
///
/// place-score rebuilds each sample and scores layouts the way the calculator checks them (the
/// output score on its six check seeds): the label, the model's layout (pred.jsonl: {"i", "starts"}),
/// the one the simulator picks among the model's "candidates" (the best output score on two other
/// seeds, 16 short fights for 8 candidates), and a naive one (the candidates in the given order while they fit). With --ghosts it also
/// measures their win rates against --vs same-day train boards, --seeds fights each.
/// </summary>
public static class PlacementData
{
    public static int Generate(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int Int(string key, int fallback) => int.TryParse(Arg(key), out var v) ? v : fallback;
        double Real(string key, double fallback) => double.TryParse(Arg(key), out var v) ? v : fallback;
        var evalFrom = Arg("--eval-from");
        var (samples, extra, shard, shards, seed) = (Int("--samples", 1000), Int("--extra", 4), Int("--shard", 0), Int("--shards", 1), Int("--seed", 1));
        var searchSeed = Int("--search-seed", seed);  // another one places the same lineups again, to see how much the labels move
        var (randomShare, drop) = (Real("--random", 0.3), Real("--drop", 0.15));
        var objective = Arg("--objective") ?? "output";
        var options = new PlacementOptions { Budget = Int("--budget", 300), Finalists = Int("--finalists", 10) };
        if (Arg("--search-seeds") is not null) options = options with { SearchSeeds = Int("--search-seeds", 1) };
        if (Arg("--check-seeds") is not null) options = options with { CheckSeeds = Int("--check-seeds", 6) };
        var near = Real("--near", 0.01);
        // --near-abs W: alts within W of the label's score (for win rates, whose steps are 1/fights), instead of --near's share.
        var nearAbs = Arg("--near-abs") is null ? (double?)null : Real("--near-abs", 0.03);
        var (horizon, searchVs) = (Int("--horizon", 10_000), Int("--search-vs", 16));
        var includeCurrent = args.Contains("--include-current");
        var maxPieces = Int("--max-pieces", 16);
        // The 20-slot sampling (bazaar_placement20_slots_20261031): --effect-share of the lineups start from a board with
        // socket effects, --dense-share fill 17-20 cells mostly with small items. Off unless given (0: no draw at all).
        var (effectShare, denseShare) = (Real("--effect-share", 0), Real("--dense-share", 0));

        PlacementCheck.InstallTransforms(repo);
        var data = RunData.Load(repo.SourcePath);
        var train = GhostPool.Load(Arg("--boards") ?? Arg("--ghosts")!).Boards
            .Where(b => GhostPool.Trains(b, evalFrom) && b.Items.Count(c => repo.Items.ContainsKey(c.Id)) >= 2)
            .ToList();
        var pool = train.GroupBy(b => (b.Hero, b.Day, Held: Holdout(b.Key)))
            .ToDictionary(g => g.Key, g => g.SelectMany(b => b.Cards.Where(c => c.Type == "Item" && c.Zone is 0 or 2 && repo.Items.ContainsKey(c.Id))).ToList());
        // --boards LINEUPS --ghosts S20POOL (2026-12-05): lineups start from --boards (e.g. bazaardb_boards.py: players' own boards
        // before monster and PvP fights) while the opponents stay the --ghosts pool. With only one of them, both come from it.
        var opponents = Arg("--boards") is not null && Arg("--ghosts") is not null
            ? GhostPool.Load(Arg("--ghosts")!).Boards.Where(b => GhostPool.Trains(b, evalFrom) && b.Items.Count(c => repo.Items.ContainsKey(c.Id)) >= 2).ToList()
            : train;
        var byDay = opponents.GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        // A lineup past the opponents' last day fights the latest day they have.
        int OpponentDay(int day) => byDay.ContainsKey(day) ? day : byDay.Keys.Where(d => d <= day).DefaultIfEmpty(byDay.Keys.Min()).Max();
        var effectBoards = train.Where(b => b.SocketEffects.Any()).ToList();
        if (effectShare > 0 && effectBoards.Count == 0) throw new InvalidOperationException("no socket-effect boards for --effect-share");
        var mine = Enumerable.Range(Int("--first", 0), samples).Where(i => i % shards == shard).ToList();
        Console.WriteLine($"{train.Count} train boards; samples {mine.Count} of {samples} (shard {shard}/{shards}), objective {objective}, "
                          + $"horizon {horizon} ms, search vs {searchVs}, search seeds {options.SearchSeeds}, include current {includeCurrent}");

        // Lines go out as samples finish (in any order; each carries its i), so a long run can be read early.
        using var writer = new StreamWriter(Arg("--out") ?? "place_data.jsonl") { AutoFlush = true };
        var gate = new object();
        var done = 0;
        var started = DateTime.UtcNow;
        // Synthetic lineups (2026-12-05, opt-in; with --synth 0 nothing below draws and the output is unchanged): items from
        // EVERY hero's spawnable items plus Common, not just this hero's same-day boards; a random size mix (Dirichlet over
        // small/medium/large) filling a random number of cells; tiers up to what the day allows, random enchantments; with
        // chance --synth-theme the items lean to the tags of one anchor item, so lineups hold real interactions.
        // --synth-pair P: odd i becomes, with chance P, sample i-1 (if synthetic) with ONE edit (an item swapped for another of
        // its size, or a tier moved), on the same opponents and fight seeds. --holdout-cards H: a fixed share H of the items
        // (by hash) never appear in synthetic training lineups; --heldcard-share Q of synthetic lineups are built around one of
        // them and get split "heldcard" (a test of cards the model never saw). --heldcards-out writes those cards' ids.
        // "held_cards" counts them in every lineup: training must drop real lineups that hold one (data.py --holdout-cards).
        var synthShare = Real("--synth", 0);
        var (themeShare, pairShare, enchShare) = (Real("--synth-theme", 0.5), Real("--synth-pair", 0), Real("--synth-ench", 0.2));
        var (minCells, maxCells) = (Int("--synth-min-cells", 6), Int("--synth-max-cells", 20));
        var (holdCards, heldShare) = (Real("--holdout-cards", 0), Real("--heldcard-share", 0));
        // --synth-gains P (2026-12-05, opt-in; 0: nothing draws, output unchanged): with chance P a synthetic or bazaardb lineup gets
        // run gains (PlacementGains: only on attributes each card defines), extreme "carry" gains on 1-2 cards with chance
        // --synth-gains-extreme Q (0.3). Drawn from their own rng, so the lineup's cards are the same as without.
        // --synth-pair-gain R: a pair's edit is, with chance R, one extreme gain on one card (cards unchanged) instead of a swap/tier.
        var (gainShare, extremeShare, pairGainShare) = (Real("--synth-gains", 0), Real("--synth-gains-extreme", 0.3), Real("--synth-pair-gain", 0));
        var spawnable = data.Cards.Values
            .Where(c => c.Type == "Item" && repo.Items.ContainsKey(c.Id) && c.Tiers.Length > 0
                        && (c.Eligibility == "Always" || c.Eligibility == "GuidOnly" && args.Contains("--synth-guidonly")))
            .OrderBy(c => c.Id).ToList();
        // --holdout-max-uses N: only cards on at most N real boards can be held out (common cards are on so many boards that
        // holding one out would cost a large share of the real lineups, which must then leave training).
        var uses = opponents.SelectMany(b => b.Cards.Where(c => c.Type == "Item").Select(c => c.Id).Distinct()).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        var maxUses = Int("--holdout-max-uses", int.MaxValue);
        var heldCards = spawnable.Where(c => uses.GetValueOrDefault(c.Id) <= maxUses && HeldCard(c.Id, holdCards)).ToList();
        var heldIds = heldCards.Select(c => c.Id).ToHashSet();
        var universe = spawnable.Where(c => !heldIds.Contains(c.Id)).ToList();
        var bySize = Enumerable.Range(0, 4).Select(s => universe.Where(c => c.Cells == s).ToList()).ToArray();
        var byTag = universe.SelectMany(c => c.Tags.Concat(c.HiddenTags).Distinct().Select(t => (t, c)))
            .GroupBy(p => p.t).ToDictionary(g => g.Key, g => Enumerable.Range(0, 4).Select(s => g.Select(p => p.c).Where(c => c.Cells == s).ToList()).ToArray());
        if (synthShare > 0)
            Console.WriteLine($"synthetic {synthShare}: {universe.Count} items ({string.Join("/", bySize.Skip(1).Select(l => l.Count))} by size, "
                              + $"{universe.Select(c => c.Heroes.FirstOrDefault() ?? "?").Distinct().Count()} heroes), {heldCards.Count} held-out cards, {byTag.Count} tags");
        if (Arg("--heldcards-out") is { } heldOut)
            File.WriteAllLines(heldOut, heldCards.Select(c => $"{c.Id}\t{c.Name}\t{c.Size}\t{string.Join(",", c.Heroes)}"));
        if (heldShare > 0 && heldCards.Count == 0) throw new InvalidOperationException("--heldcard-share needs --holdout-cards > 0");

        int TierCap(int day) => day <= 3 ? 1 : day <= 7 ? 2 : day <= 11 ? 3 : 4;  // Silver, Gold, Diamond, Legendary
        GhostPool.Card Make(RunData.CardMeta meta, int day, Random r)
        {
            var allowed = meta.Tiers.Where(t => Array.IndexOf(RunData.TierOrder, t) <= TierCap(day)).ToArray();
            var tier = allowed.Length > 0 ? allowed[r.Next(allowed.Length)] : meta.Tiers[0];
            var ench = meta.Enchantments.Length > 0 && r.NextDouble() < enchShare ? meta.Enchantments[r.Next(meta.Enchantments.Length)] : "";
            return new GhostPool.Card(meta.Id, tier, ench, 0, 0, "Item");
        }
        List<(GhostPool.Card Card, int At)> Synth(Random r, GhostPool.Board board, bool heldTest)
        {
            var weights = Enumerable.Range(0, 3).Select(_ => -Math.Log(1 - r.NextDouble())).ToArray();  // Dirichlet(1,1,1)
            var target = r.Next(minCells, maxCells + 1);
            var anchor = heldTest ? heldCards[r.Next(heldCards.Count)] : universe[r.Next(universe.Count)];
            var themed = r.NextDouble() < themeShare;
            var tags = anchor.Tags.Concat(anchor.HiddenTags).Where(byTag.ContainsKey).Distinct().ToArray();
            var picked = new List<(GhostPool.Card, int)> { (Make(anchor, board.Day, r), -2) };
            var cells = anchor.Cells;
            for (var tries = 0; cells < target && picked.Count < maxPieces && tries < 100; tries++)
            {
                var room = Math.Min(3, target - cells);
                var total = weights.Take(room).Sum();
                var u = r.NextDouble() * total;
                var size = 1;
                while (size < room && u >= weights[size - 1]) u -= weights[size++ - 1];
                var list = themed && tags.Length > 0 && r.NextDouble() < 0.7 ? byTag[tags[r.Next(tags.Length)]][size] : bySize[size];
                if (list.Count == 0) list = bySize[size];
                if (list.Count == 0) continue;
                picked.Add((Make(list[r.Next(list.Count)], board.Day, r), -2));
                cells += size;
            }
            return picked;
        }
        // One edit for a pair: another tier for one item (when it has one the day allows), else that item swapped for another of
        // its size. A held-out card (the heldcard anchor) is never the one edited, so a pair stays on its side of the split.
        object Edit(List<(GhostPool.Card Card, int At)> lineup, int day, Random r)
        {
            var editable = Enumerable.Range(0, lineup.Count).Where(n => !heldIds.Contains(lineup[n].Card.Id)).ToList();
            if (editable.Count == 0) return new { kind = "none" };
            var n = editable[r.Next(editable.Count)];
            var old = lineup[n].Card;
            var meta = data.Cards[old.Id];
            var tiers = meta.Tiers.Where(t => t != old.Tier && Array.IndexOf(RunData.TierOrder, t) <= TierCap(day)).ToArray();
            if (tiers.Length > 0 && r.NextDouble() < 0.5)
            {
                lineup[n] = (old with { Tier = tiers[r.Next(tiers.Length)] }, -2);
                return new { kind = "tier", id = old.Id, from = old.Tier, to = lineup[n].Card.Tier };
            }
            var same = bySize[meta.Cells].Where(c => c.Id != old.Id).ToList();
            if (same.Count == 0) return new { kind = "none" };
            lineup[n] = (Make(same[r.Next(same.Count)], day, r), -2);
            return new { kind = "swap", id = old.Id, from = old.Tier, to_id = lineup[n].Card.Id, to = lineup[n].Card.Tier };
        }

        // The lineup of sample j: everything drawn from its own rng, so any shard (and a pair's twin) rebuilds it exactly.
        var gainsOf = new Dictionary<int, (string Mode, List<Guid> Carries)>();
        (Random Rng, GhostPool.Board Board, List<(GhostPool.Card Card, int At)> Candidates, string Mode, bool HeldTest) Lineup(int j)
        {
            var drawn = Drawn(j);
            if (gainShare > 0 && (drawn.Mode == "synth" || drawn.Board.Key.StartsWith("bdb:")))
            {
                var g = new Random(seed * 3_000_017 + j);
                if (g.NextDouble() < gainShare)
                {
                    var candidates = drawn.Candidates.ToList();
                    var (gm, carries) = PlacementGains.Inject(repo, candidates, drawn.Board.Day, extremeShare, g);
                    lock (gainsOf) gainsOf[j] = (gm, carries.Select(n => candidates[n].Card.Id).ToList());
                    return (drawn.Rng, drawn.Board, candidates, drawn.Mode, drawn.HeldTest);
                }
            }
            return drawn;
        }
        (Random Rng, GhostPool.Board Board, List<(GhostPool.Card Card, int At)> Candidates, string Mode, bool HeldTest) Drawn(int j)
        {
            var rng = new Random(seed * 1_000_003 + j);
            var source = effectShare > 0 && rng.NextDouble() < effectShare ? effectBoards : train;
            var board = source[rng.Next(source.Count)];
            var same = pool[(board.Hero, board.Day, Holdout(board.Key))];
            var random = rng.NextDouble() < randomShare;
            // Own: the board's own item (its socket now if on the board, else -1); drawn ones are -2.
            var candidates = random
                ? Enumerable.Range(0, rng.Next(3, 11)).Select(_ => (Card: same[rng.Next(same.Count)], At: -2)).ToList()
                : board.Cards.Where(c => c.Type == "Item" && c.Zone is 0 or 2 && repo.Items.ContainsKey(c.Id) && rng.NextDouble() >= drop)
                       .Select(c => (Card: c, At: c.Zone == 0 ? c.Position : -1))
                       .Concat(Enumerable.Range(0, rng.Next(extra + 1)).Select(_ => (Card: same[rng.Next(same.Count)], At: -2))).ToList();
            var dense = false;
            if (denseShare > 0)
            {
                var small = same.Where(c => c.Cells(repo) == 1).ToList();
                dense = small.Count > 0 && rng.NextDouble() < denseShare;
                if (dense)
                {
                    var target = rng.Next(17, 21);
                    var picked = Enumerable.Range(0, target).Select(_ => small[rng.Next(small.Count)]).ToList();
                    var footprint = target;
                    foreach (var index in Enumerable.Range(0, target).OrderBy(_ => rng.Next()))
                    {
                        var replacement = same[rng.Next(same.Count)];
                        var size = replacement.Cells(repo);
                        if (footprint + size - 1 <= 20) { picked[index] = replacement; footprint += size - 1; }
                    }
                    candidates = picked.Select(c => (Card: c, At: -2)).ToList();
                }
            }
            if (synthShare > 0 && rng.NextDouble() < synthShare)
            {
                var heldTest = heldShare > 0 && rng.NextDouble() < heldShare;
                return (rng, board, Synth(rng, board, heldTest), "synth", heldTest);
            }
            return (rng, board, candidates, dense ? "dense20" : random ? "random" : "real", false);
        }

        Parallel.For(0, mine.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", Environment.ProcessorCount) }, k =>
        {
            var i = mine[k];
            var (rng, board, candidates, mode, heldTest) = Lineup(i);
            var (random, dense) = (mode == "random", mode == "dense20");
            // A pair's twin: sample i-1's lineup and rng (so the same shuffle, opponents and fight seeds) with one edit.
            int? pairOf = null;
            object? edit = null;
            var searchI = i;
            if (pairShare > 0 && i % 2 == 1 && new Random(seed * 7_919 + i).NextDouble() < pairShare)
            {
                var b = Lineup(i - 1);
                if (b.Mode == "synth")
                {
                    (rng, board, candidates, mode, heldTest) = b;
                    if (pairGainShare > 0 && new Random(seed * 7_919 + i + 2).NextDouble() < pairGainShare)
                        edit = PlacementGains.Edit(repo, candidates, n => !heldIds.Contains(candidates[n].Card.Id), new Random(seed * 7_919 + i + 3));
                    edit ??= Edit(candidates, board.Day, new Random(seed * 7_919 + i + 1));
                    (pairOf, searchI) = (i - 1, i - 1);
                }
            }
            var pieces = new List<GhostPool.Card>();
            var at = new List<int>();
            var cells = 0;
            foreach (var (c, socket) in candidates.OrderBy(_ => rng.Next()))
                if (pieces.Count < maxPieces && cells + c.Cells(repo) <= 20)
                {
                    pieces.Add(c with { Position = 0, Zone = 0, Type = "Item" });
                    at.Add(socket);
                    cells += c.Cells(repo);
                }
            var (low, high) = SocketBoard.UnlockedRange(board.Attributes.GetValueOrDefault("Level", 1));
            var problem = PlacementCheck.Problem(repo, board, pieces, low, high, null);
            PlacementCheck.Enter(board);
            var skip = new HashSet<string> { board.Key };
            List<GhostPool.Board> Draw(int count)
            {
                var picks = byDay[OpponentDay(board.Day)].Where(o => !skip.Contains(o.Key))
                    .OrderBy(_ => rng.Next()).Take(count).ToList();
                foreach (var p in picks) skip.Add(p.Key);
                return picks;
            }
            // The player's own layout of what is left of the board (a real lineup; with --drop 0 all of it): the board's items
            // on their sockets, its stash and the drawn extras off the board. Checked with the finalists on equal footing.
            var own = at.Select(a => Math.Max(a, -1)).ToArray();
            var current = !random && !dense && own.Any(a => a >= 0) && PlacementCheck.Valid(problem, own) ? own : null;
            var result = PlacementCheck.Solve(objective, problem, repo,
                options with { Seed = searchSeed + searchI, Include = includeCurrent && current is not null ? new[] { current } : Array.Empty<int[]>() },
                horizon, 1, searchVs, Draw);
            var currentScore = current is null ? (double?)null
                : result.Finalists.Where(f => problem.Key(f.Starts) == problem.Key(current)).Select(f => (double?)Math.Round(f.Score, 4)).FirstOrDefault();
            var row = new
            {
                i, split = heldTest ? "heldcard" : Holdout(board.Key) ? "held" : "train", mode, objective, key = board.Key, hero = board.Hero, day = board.Day,
                level = board.Attributes.GetValueOrDefault("Level", 1), health = board.HealthMax, attrs = board.Attributes, low, high,
                pieces = pieces.Select((c, n) => new { id = c.Id, tier = c.Tier, ench = c.Enchantment, cells = problem.Pieces[n].Cells, name = problem.Pieces[n].Name, gains = c.Gains ?? new Dictionary<string, int>(), run = problem.Pieces[n].Run }),
                skills = board.Skills.Select(c => new { id = c.Id, tier = c.Tier, gains = c.Gains ?? new Dictionary<string, int>(), run = BattleFeatures.Of(c, data) }),
                effects = board.SocketEffects.Select(c => new { id = c.Id, tier = c.Tier, socket = c.Position, gains = c.Gains ?? new Dictionary<string, int>() }),
                label = result.Starts, score = Math.Round(result.Checked, objective == "output" ? 2 : 4), evaluated = result.Evaluated, exhaustive = result.Exhaustive,
                alts = result.Finalists.Where(f => (nearAbs is { } w ? f.Score >= result.Checked - w - 1e-9 : f.Score >= (1 - near) * result.Checked)
                                                   && problem.Key(f.Starts) != problem.Key(result.Starts))
                    .Select(f => new { starts = f.Starts, score = Math.Round(f.Score, objective == "output" ? 2 : 4) }),
                // The player's own layout (null for drawn lineups) and its check score when --include-current checked it.
                current, current_score = currentScore, current_won = current is not null && problem.Key(current) == problem.Key(result.Starts),
            };
            // Fields of the synthetic options only when one is on, so default runs write exactly what they wrote before.
            string line;
            if (synthShare > 0 || holdCards > 0 || gainShare > 0)
            {
                var json = JObject.FromObject(row);
                json["pair_of"] = pairOf is { } p ? p : JValue.CreateNull();
                json["edit"] = edit is null ? JValue.CreateNull() : JObject.FromObject(edit);
                json["held_cards"] = pieces.Count(c => heldIds.Contains(c.Id));
                json["source"] = board.Key.StartsWith("bdb:") ? "bazaardb" : "s20pool";
                if (gainShare > 0)
                {
                    (string Mode, List<Guid> Carries)? g;
                    lock (gainsOf) g = gainsOf.TryGetValue(searchI, out var hit) ? hit : null;
                    json["synth_gains"] = g is { } gg ? gg.Mode : JValue.CreateNull();
                    json["carries"] = g is { } gc ? JArray.FromObject(gc.Carries) : new JArray();
                }
                line = json.ToString(Formatting.None);
            }
            else line = JsonConvert.SerializeObject(row);
            lock (gate) writer.WriteLine(line);
            if (Interlocked.Increment(ref done) % 100 == 0)
                Console.WriteLine($"  {done}/{mine.Count} samples, {(DateTime.UtcNow - started).TotalMinutes:F1} min");
        });
        Console.WriteLine($"{mine.Count} samples in {(DateTime.UtcNow - started).TotalMinutes:F1} min");
        return 0;
    }

    // --holdout-cards: a card is held out by a fixed hash of its id (FNV-1a over the lowercase "D" form), the same in every run.
    private static bool HeldCard(Guid id, double share)
    {
        if (share <= 0) return false;
        uint hash = 2166136261;
        foreach (var c in id.ToString("D")) { hash ^= c; hash *= 16777619; }
        return hash % 1000 < share * 1000;
    }

    // Every day of one simulated run stays on the same side of the split.
    private static bool Holdout(string key)
    {
        // bazaardb boards ("bdb:<player>:<run>:<snap>"): every run of one player on the same side.
        var group = key.StartsWith("sim:") || key.StartsWith("bdb:") ? string.Join(":", key.Split(':').Take(2)) : key;
        uint hash = 2166136261;
        foreach (var c in group) { hash ^= c; hash *= 16777619; }
        return hash % 20 == 0;
    }
    private static IReadOnlyDictionary<string, int> Gains(JToken c) => (c["gains"] as JObject)?.ToObject<Dictionary<string, int>>() ?? new();

    /// <summary>A sample of place-data as its problem, with the board that gives its hero and day.</summary>
    public static (PlacementProblem Problem, GhostPool.Board Side) Rebuild(CardRepository repo, JObject sample)
    {
        var cards = ((JArray)sample["skills"]!).Select(c => new GhostPool.Card(Guid.Parse((string)c["id"]!), (string)c["tier"]!, "", 100, 1, "Skill") { Gains = Gains(c) })
            .Concat(((JArray)sample["effects"]!).Select(c => new GhostPool.Card(Guid.Parse((string)c["id"]!), (string)c["tier"]!, "",
                (int)c["socket"]!, 3, "SocketEffect") { Gains = Gains(c) })).ToList();
        var side = new GhostPool.Board((string)sample["hero"]!, (int)sample["day"]!, "player",
            ((JObject?)sample["attrs"])?.ToObject<Dictionary<string, int>>() ?? new Dictionary<string, int> { ["HealthMax"] = (int)sample["health"]!, ["Level"] = (int)sample["level"]! }, cards, (string)sample["key"]!);
        var pieces = ((JArray)sample["pieces"]!).Select(c => new GhostPool.Card(Guid.Parse((string)c["id"]!), (string)c["tier"]!,
            (string?)c["ench"] ?? "", 0, 0, "Item") { Gains = Gains(c) }).ToList();
        return (PlacementCheck.Problem(repo, side, pieces, (int)sample["low"]!, (int)sample["high"]!, null), side);
    }

    /// <summary>place-rank: the score of every candidate layout of every sample, for a model to learn from
    /// (candidates.jsonl: {"i", "candidates": [[starts...], ...]}; out: {"i", "scores"}, null for an invalid layout).
    /// --objective output (default): the output score averaged over --seeds engine seeds (2). --objective versus:
    /// the win rate against --vs same-day boards of --ghosts (16; recorded before --eval-from if given, else all of
    /// them, never the sample's own board), --seeds fights each (1). The boards and fight seeds depend only on the
    /// sample's i and day, so every candidate of a sample fights the very same fights (common random numbers);
    /// candidates alike up to swapping pieces of one kind fight once. Versus lines also carry "wins" and "fights".</summary>
    public static int Rank(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var objective = Arg("--objective") ?? "output";
        if (objective is not ("output" or "versus" or "strength")) throw new ArgumentException($"--objective {objective}: output, versus or strength");
        // strength (2026-12-05): the very fights of versus, each scored by PlacementScore.Strength (a win 1 by default, a loss
        // its damage and survival share, below any win), averaged; the lines carry wins and fights as versus's do.
        var strength = objective == "strength";
        var versus = objective is "versus" or "strength";
        var weights = !strength ? null : StrengthWeights.From(k => Arg(k switch
            { "wh" => "--win-hp", "ld" => "--loss-damage", "lt" => "--loss-time", _ => "--time-ms" }));
        // --opp-day-shift K (0): opponents from day + K (diagnostics: a weak lineup against earlier, weaker boards).
        var dayShift = int.TryParse(Arg("--opp-day-shift"), out var ds) ? ds : 0;
        var seeds = Enumerable.Range(1, int.TryParse(Arg("--seeds"), out var n) ? n : versus ? 1 : 2).ToArray();
        var vs = int.TryParse(Arg("--vs"), out var v) ? v : 16;
        // --salt N (0): another independent draw of boards and fight seeds, e.g. to pick on one and measure on another.
        var salt = int.TryParse(Arg("--salt"), out var z) ? z : 0;
        PlacementCheck.InstallTransforms(repo);
        var samples = File.ReadLines(Arg("--data")!).Where(l => l.Length > 0).Select(JObject.Parse).ToDictionary(s => (int)s["i"]!);
        var rows = File.ReadLines(Arg("--candidates")!).Where(l => l.Length > 0).Select(JObject.Parse)
            .Where(r => samples.ContainsKey((int)r["i"]!)).ToList();
        var byDay = !versus ? null
            : GhostPool.Load(Arg("--ghosts") ?? throw new ArgumentException("--objective versus needs --ghosts PATH")).Boards
                .Where(b => GhostPool.Trains(b, Arg("--eval-from"))).GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList());
        var lines = new string[rows.Count];
        var done = 0;
        var started = DateTime.UtcNow;
        Parallel.For(0, rows.Count, new ParallelOptions { MaxDegreeOfParallelism = int.TryParse(Arg("--threads"), out var t) ? t : Environment.ProcessorCount }, k =>
        {
            var i = (int)rows[k]["i"]!;
            var (problem, side) = Rebuild(repo, samples[i]);
            PlacementCheck.Enter(side);
            var layouts = ((JArray)rows[k]["candidates"]!).Select(c => ((JArray)c).Select(x => (int)x).ToArray())
                .Select(c => c.Length == problem.Pieces.Count && PlacementCheck.Valid(problem, c) ? c : null).ToList();
            if (!versus)
            {
                var output = PlacementScore.Output(problem);
                var scores = layouts.Select(c => c is null ? (double?)null : Math.Round(seeds.Average(seed => output(c, seed)), 2)).ToList();
                lines[k] = JsonConvert.SerializeObject(new { i, scores });
            }
            else
            {
                // Opponents and seeds from (i, day) alone: the same for every candidate, every round and every caller.
                var rng = new Random(i * 1_000_003 + problem.Day * 7919 + 12_345 + salt * 104_729);
                var opponents = (byDay!.GetValueOrDefault(problem.Day + dayShift) ?? new()).Where(o => o.Key != side.Key)
                    .OrderBy(o => o.Key, StringComparer.Ordinal).OrderBy(_ => rng.Next()).Take(vs).ToList();
                var fights = opponents.Count * seeds.Length;
                var memo = new Dictionary<string, (int Won, double Strength)>();
                // --parts (diagnostics, strength only): per candidate [wins, sum of health share on wins, sum of damage share and of
                // time share (of --time-ms) on losses], so any weights can be scored afterwards from the one set of fights.
                var parts = strength && args.Contains("--parts") ? new Dictionary<string, double[]>() : null;
                (int Won, double Strength) Wins(int[] starts)
                {
                    var key = problem.Key(starts);
                    if (memo.TryGetValue(key, out var hit)) return hit;
                    var (won, sum) = (0, 0.0);
                    var part = new double[4];
                    for (var o = 0; o < opponents.Count; o++)
                        foreach (var seed in seeds)
                        {
                            var fight = PlacementScore.FightDetail(problem, starts, GhostPool.Build(repo, opponents[o], ECombatantId.Opponent, "ghost"), 60_000 + salt * 7_777 + o * 101 + seed);
                            if (fight.Won) won++;
                            if (strength) sum += PlacementScore.Strength(fight, weights!);
                            if (parts is null) continue;
                            if (fight.Won) { part[0]++; part[1] += fight.PlayerHpShare; }
                            else { part[2] += fight.Damage; part[3] += Math.Clamp(fight.ElapsedMs / (double)weights!.TimeMs, 0, 1); }
                        }
                    if (parts is not null) parts[key] = part.Select(x => Math.Round(x, 4)).ToArray();
                    return memo[key] = (won, sum);
                }
                var results = layouts.Select(c => c is null ? ((int Won, double Strength)?)null : Wins(c)).ToList();
                var wins = results.Select(r => r?.Won).ToList();
                lines[k] = parts is not null ? JsonConvert.SerializeObject(new
                {
                    i, scores = results.Select(r => r is not { } w ? (double?)null : fights == 0 ? 0 : Math.Round(w.Strength / fights, 5)),
                    wins, fights, distinct = memo.Count, parts = layouts.Select(c => c is null ? null : parts[problem.Key(c)]),
                }) : JsonConvert.SerializeObject(new
                {
                    i, scores = results.Select(r => r is not { } w ? (double?)null : fights == 0 ? 0
                        : Math.Round((strength ? w.Strength : w.Won) / fights, strength ? 5 : 4)),
                    wins, fights, distinct = memo.Count,
                });
            }
            if (Interlocked.Increment(ref done) % 1000 == 0)
                Console.WriteLine($"  {done}/{rows.Count} samples, {(DateTime.UtcNow - started).TotalMinutes:F1} min");
        });
        File.WriteAllLines(Arg("--out") ?? "place_rank.jsonl", lines);
        Console.WriteLine($"{rows.Count} samples ranked ({objective}) in {(DateTime.UtcNow - started).TotalMinutes:F1} min");
        return 0;
    }

    public static int Score(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        int Int(string key, int fallback) => int.TryParse(Arg(key), out var v) ? v : fallback;
        var (vs, seeds) = (Int("--vs", 16), Int("--seeds", 2));
        PlacementCheck.InstallTransforms(repo);
        var samples = File.ReadLines(Arg("--data")!).Where(l => l.Length > 0).Select(JObject.Parse).ToDictionary(s => (int)s["i"]!);
        var preds = File.ReadLines(Arg("--pred")!).Where(l => l.Length > 0).Select(JObject.Parse)
            .Where(p => samples.ContainsKey((int)p["i"]!)).ToList();
        var ghosts = Arg("--ghosts") is { } path
            ? GhostPool.Load(path).Boards.Where(b => GhostPool.Trains(b, Arg("--eval-from")))
                .GroupBy(b => b.Day).ToDictionary(g => g.Key, g => g.ToList())
            : null;
        var checkSeeds = Enumerable.Range(1001, 6).ToArray();

        var rows = new (double Label, double Pred, double Naive, double LabelWin, double PredWin, double NaiveWin, bool Valid, bool Same,
                        double Pick, double PickWin)[preds.Count];
        Parallel.For(0, preds.Count, new ParallelOptions { MaxDegreeOfParallelism = Int("--threads", Environment.ProcessorCount) }, k =>
        {
            var sample = samples[(int)preds[k]["i"]!];
            var (problem, side) = Rebuild(repo, sample);
            PlacementCheck.Enter(side);
            var label = ((JArray)sample["label"]!).Select(v => (int)v).ToArray();
            var pred = ((JArray)preds[k]["starts"]!).Select(v => (int)v).ToArray();
            var valid = pred.Length == problem.Pieces.Count && PlacementCheck.Valid(problem, pred);
            var naive = Enumerable.Repeat(-1, problem.Pieces.Count).ToArray();
            for (int n = 0, at = problem.Low; n < naive.Length; n++)
                if (at + problem.Pieces[n].Cells - 1 <= problem.High)
                {
                    naive[n] = at;
                    at += problem.Pieces[n].Cells;
                }
            var output = PlacementScore.Output(problem);
            double Out(int[] starts) => checkSeeds.Average(s => output(starts, s));
            var rng = new Random((int)sample["i"]! * 7 + 1);
            var opponents = ghosts is null ? new List<GhostPool.Board>()
                : (ghosts.GetValueOrDefault(problem.Day) ?? new()).Where(o => o.Key != side.Key).OrderBy(_ => rng.Next()).Take(vs).ToList();
            double Win(int[] starts) => opponents.Count == 0 ? double.NaN : opponents.SelectMany((o, n) => Enumerable.Range(0, seeds).Select(s =>
                PlacementScore.Fight(problem, starts, GhostPool.Build(repo, o, ECombatantId.Opponent, "ghost"), 50_000 + n * 101 + s).Won ? 1.0 : 0)).Average();
            var shown = valid ? pred : naive;
            // The model's candidates, if it gave several: the simulator picks one on two search seeds.
            var candidates = ((JArray?)preds[k]["candidates"] ?? new JArray()).Select(c => ((JArray)c).Select(v => (int)v).ToArray())
                .Where(c => c.Length == problem.Pieces.Count && PlacementCheck.Valid(problem, c)).ToList();
            var pick = candidates.Count == 0 ? shown : candidates.MaxBy(c => output(c, 1) + output(c, 2))!;
            var answers = ((JArray?)sample["alts"] ?? new JArray()).Select(a => problem.Key(((JArray)a["starts"]!).Select(v => (int)v).ToArray()))
                .Append(problem.Key(label)).ToHashSet();
            rows[k] = (Out(label), Out(shown), Out(naive), Win(label), Win(shown), Win(naive), valid, answers.Contains(problem.Key(shown)),
                       Out(pick), Win(pick));
        });

        using (var writer = new StreamWriter(Arg("--out") ?? "place_scores.jsonl"))
            for (var k = 0; k < preds.Count; k++)
                writer.WriteLine(JsonConvert.SerializeObject(new
                {
                    i = (int)preds[k]["i"]!, label = Math.Round(rows[k].Label, 1), pred = Math.Round(rows[k].Pred, 1), naive = Math.Round(rows[k].Naive, 1),
                    label_win = rows[k].LabelWin, pred_win = rows[k].PredWin, naive_win = rows[k].NaiveWin, valid = rows[k].Valid, same = rows[k].Same,
                    pick = Math.Round(rows[k].Pick, 1), pick_win = rows[k].PickWin,
                }));
        Console.WriteLine($"{rows.Length} layouts: valid {rows.Count(r => r.Valid) * 100.0 / rows.Length:F1}%, "
                          + $"same as the label or an alt {rows.Count(r => r.Same) * 100.0 / rows.Length:F1}%");
        Console.WriteLine($"  output score / label's: model {rows.Average(r => r.Label > 0 ? r.Pred / r.Label : 1):F3}, "
                          + $"model + simulator pick {rows.Average(r => r.Label > 0 ? r.Pick / r.Label : 1):F3}, "
                          + $"naive {rows.Average(r => r.Label > 0 ? r.Naive / r.Label : 1):F3}; "
                          + $"model at least 99% of the label's on {rows.Count(r => r.Pred >= 0.99 * r.Label) * 100.0 / rows.Length:F1}%");
        if (ghosts is not null)
            Console.WriteLine($"  win rate vs {vs} same-day train boards x {seeds}: label {rows.Average(r => r.LabelWin):F3}, "
                              + $"model {rows.Average(r => r.PredWin):F3}, model + simulator pick {rows.Average(r => r.PickWin):F3}, "
                              + $"naive {rows.Average(r => r.NaiveWin):F3}");
        return 0;
    }
}
