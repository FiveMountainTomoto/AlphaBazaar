using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Targeting;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// What neither GameData nor the decompiled code pins down. Each value is an
/// assumption, printed with every report and calibrated against the ghost pool's
/// real per-day state.
/// </summary>
public sealed class RunConfig
{
    public string Hero = "Vanessa";
    /// <summary>Gold before day 1's income. Played 2026-10-18: day 1 opens with 15 in hand.</summary>
    public int StartingGold = 10;
    /// <summary>Experience at the start of a run. Played: 2 before the first encounter.</summary>
    public int StartingXp = 2;
    /// <summary>Paid at the start of every day (old server: GainIncome on the day change).</summary>
    public int Income = 5;
    /// <summary>Level-1 health; real level-2 boards have 400 after the +100 level-up.</summary>
    public int StartingHealth = 300;
    /// <summary>Last hour is always PvP (old server: Hour % HoursInADay queues Pvp). The
    /// fixed monster hour is the user's description of the current game.</summary>
    public string[] HourPlan = { "encounter", "encounter", "pve", "encounter", "encounter", "pvp" };
    /// <summary>Whether the monster hour also pays the per-hour XP. Played: it does not
    /// (4 XP after two encounters, 7 after the monster's 3).</summary>
    public bool MonsterHourXp = false;
    /// <summary>Same id, same tier, below Diamond: buying upgrades the held copy (old server, code).</summary>
    public bool MergeDuplicates = true;
    /// <summary>A lost PvP costs this many prestige per day number (user: the loss is the day).</summary>
    public int PvpLossPerDay = 1;
    /// <summary>A won monster offers this many cards from its board. Played: one.</summary>
    public int LootChoices = 1;
    public int MaxDays = 25;
    /// <summary>Checks only (run --win-fights): the run's own fights all count as won, so what a run meets on its
    /// later days can be set against real runs of players who win most of theirs.</summary>
    public bool WinFights = false;
    /// <summary>Checks only (run --xp-log): each experience gain with its source in the run's days.</summary>
    public bool XpLog = false;
    /// <summary>Encounter tier counts by day measured in live play (tools/run_sim/encounter_tiers_by_day.json,
    /// written by tools/bazaar_plugin/encounter_tiers.py). The live game's encounter tiers climb with
    /// the day, which GameData's flat EncounterSpawnTierPercentages cannot express. Days past the
    /// measured ones use the last measured day.</summary>
    public JObject? EncounterTiersByDay;

    public JObject? EncounterTiersFor(int day, string slot)
    {
        var tiers = EncounterTiersByDay?.SelectToken($"slots.{slot}") as JObject ?? EncounterTiersByDay?["tiers"] as JObject;
        if (tiers is null || !tiers.HasValues) return null;
        var measured = tiers.Properties().Select(p => int.Parse(p.Name)).Where(d => d <= day).DefaultIfEmpty(-1).Max();
        return measured < 0 ? null : tiers[measured.ToString()] as JObject;
    }

    /// <summary>The special slot's candidates on a day. The server deals that slot from its own
    /// per-day list (EncounterByHeroByHourByDay.json), which is not in GameData: of the 151 GuidOnly
    /// encounters Vanessa could get, live play showed 58, and the rest (debug and start-of-run
    /// encounters, Fates, expedition and chest steps reached from other cards, families' other tier
    /// variants) never came. So a special is a candidate on the days live play saw it on (OnDayList),
    /// like an ordinary event. This was a 2-day window around each sighting, which put Rest (live:
    /// days 3-9) and Armory (Silver) (days 2-6) on day 1, the Bronze location variants (days 1-2) on
    /// day 3 and The Travel Agent (days 2-5, Legendary items) on day 6; leaving one recording out, the
    /// window explained its special slots worse (log-likelihood -7560 against -6913). A special named
    /// for some days also comes on them when another variant of its family was seen ("Candy Stash
    /// (Day 10)" after "Candy Stash (Day 7-9)"); InDays keeps it to them. Without the live file every
    /// GuidOnly special is a candidate. GuidOnly merchants are on the same list.</summary>
    public bool HasSpecialList => EncounterTiersByDay?["special_seen"] is JObject;

    /// <summary>The levels of a monster hour's three monsters, drawn from the combinations live
    /// offered that day (monster_levels: "1,1,2" -> count), or null where the day has fewer than
    /// 20 recorded (the day, day+1, day+2 rule then). Live, day 1 offered only levels 1 and 2
    /// (1,1,2 41 times, 1,2,2 29), and from day 4 the third monster sometimes skips a level.</summary>
    /// <summary>Whether a monster is on this day's roster: live, every monster of days 1-9 was
    /// offered on one day only (monster_days; Coconut Crab, level 2, only on day 2, never with day
    /// 1's Viper, Happy Camper, Haunted Kimono). A monster never seen is allowed only after the
    /// well-measured days, where the rosters are not fully seen.</summary>
    public bool MonsterOnDay(string name, int day)
    {
        if (EncounterTiersByDay?["monster_days"] is not JObject days) return true;
        if (days[name] is JArray seen && seen.Count > 0) return seen.Values<int>().Contains(day);
        return day > WellMeasuredDay;
    }

    /// <summary>The day's three monster positions (left, middle, right), each the names live offered
    /// there (monster_slots), or null where the day has fewer than 20 monster hours recorded. Live, a
    /// day deals one monster from each position's own list: day 2's left is Coconut Crab, Rogue
    /// Scrapper or The Baron Boys and never two of them; day 1's left is level 1, its right level 2
    /// and its middle any of the seven (1,1,2 41 times, 1,2,2 29, never 1,1,1).</summary>
    public List<List<string>>? MonsterSlotsFor(int day)
    {
        if (EncounterTiersByDay?["monster_slots"]?[day.ToString()] is not JArray slots || slots.Count != 3) return null;
        var lists = slots.OfType<JObject>().Select(o => o.Properties().Select(p => p.Name).ToList()).ToList();
        var hours = slots.OfType<JObject>().FirstOrDefault()?.Properties().Sum(p => (int)p.Value) ?? 0;
        return lists.Count == 3 && hours >= 20 && lists.All(l => l.Count > 0) ? lists : null;
    }

    public int[]? MonsterLevelsFor(int day, Random rng)
    {
        if (EncounterTiersByDay?["monster_levels"]?[day.ToString()] is not JObject seen) return null;
        var options = seen.Properties().Select(p => (Levels: p.Name, Count: (int)p.Value)).Where(o => o.Count > 0).ToList();
        var total = options.Sum(o => o.Count);
        if (total < 20) return null;
        var roll = rng.Next(total);
        foreach (var (levels, count) in options)
        {
            if ((roll -= count) >= 0) continue;
            return levels.Split(',').Select(int.Parse).ToArray();
        }
        return null;
    }

    /// <summary>Season 20 encounters no recording lists (the calibration is from 19.2 and 10-23 runs), with
    /// the days they can come on. Nothing in GameData or the DLL gives an encounter's days; a new encounter
    /// not named here stays off the hour lists as any never-seen one does (Sprout, Grand Opening: no source
    /// for their days). To be replaced by the new recordings' day lists.
    ///   Partner Portal: days 1-5, from the patch notes as given with the port (2026-11-24), not checked live.
    ///   Forja pedestals, Burning Library: no source for days; the exclusion set is their only gate.</summary>
    public Dictionary<string, (int From, int To)> NewEncounterDays = new()
    {
        ["Partner Portal"] = (1, 5),
        ["Partner Portal - Forja (Vanessa)"] = (1, 99),
        ["Partner Portal - Forja (Pygmalien)"] = (1, 99),
        ["Partner Portal - Forja (Dooley)"] = (1, 99),
        ["Partner Portal - Forja (Mak)"] = (1, 99),
        ["Partner Portal - Forja (Jules)"] = (1, 99),
        ["Partner Portal - Forja (Stelle)"] = (1, 99),
        ["Partner Portal - Forja (Karnok)"] = (1, 99),
        ["Partner Portal - Forja (Dragons)"] = (1, 99),
        ["Burning Library"] = (1, 99),
    };

    /// <summary>The weight of each of NewEncounterDays' encounters in the event place, whose fitted weights add up
    /// to 1 (0.02: about what one Gold event of the late days has). Not measured: no recorded run of the
    /// fitted patch has them.</summary>
    public double NewEncounterWeight = 0.02;

    private bool? NewEncounterOn(string name, int day)
        => NewEncounterDays.TryGetValue(name, out var days) ? day >= days.From && day <= days.To : null;

    private HashSet<Guid>? _fittedListIds;

    /// <summary>Whether an encounter ID is already present anywhere in the fitted encounter_tiers lists
    /// (e.g., 2026-12-02 fitted lists already include Partner Portal and Burning Library, so the pre-S20
    /// NewEncounterDays fallback must not double-count or inject them on unmeasured days).</summary>
    public bool IsInFittedLists(Guid id)
    {
        if (_fittedListIds is null)
        {
            var set = new HashSet<Guid>();
            if (EncounterTiersByDay?["lists"] is JObject lists)
                foreach (var slot in lists.Properties())
                    if (slot.Value is JObject byDay)
                        foreach (var day in byDay.Properties())
                            if (day.Value is JObject weights)
                                foreach (var item in weights.Properties())
                                    if (Guid.TryParse(item.Name, out var g)) set.Add(g);
            _fittedListIds = set;
        }
        return _fittedListIds.Contains(id);
    }

    public bool OnSpecialList(string name, int day)
    {
        if (NewEncounterOn(name, day) is { } listed) return listed;
        if (EncounterTiersByDay?["special_seen"] is not JObject seen) return true;
        if (OnDayList(seen[name], day) && !AbsentOn("special_days", name, day)) return true;
        var family = DayFamily(name);
        return family != name && seen.Properties().Any(p => p.Name != name && DayFamily(p.Name) == family);
    }

    private static string DayFamily(string name)
        => System.Text.RegularExpressions.Regex.Replace(name, @"\s*\(Day [^)]*\)$", "");

    /// <summary>The event slot's candidates on a day. Ordinary (Always) events come from the server's
    /// day list too, not from all of GameData: live, each came on a run of days, e.g. Gunpowder Cache
    /// (Silver) days 1-5, (Gold) 5-9, (Diamond) never; Apothecary and Library from day 3; Bex 2-5.
    /// Of the 18 Gold events Vanessa could get, only Finn's Big Bite and Wishing Fountain came on day 1,
    /// so drawing among all of them dealt a Gold Gunpowder on day 1, where live dealt no Gold event item
    /// before day 5 (0 of 684 on days 1-4). An event is a candidate from the first to the last day live play
    /// offered it (event_seen), open-ended when it still came on the last well-measured day, except on
    /// days live play's not offering it cannot be chance (AbsentOn). Without event_seen every event is a
    /// candidate, as before.</summary>
    public bool OnEventList(string name, int day)
        => NewEncounterOn(name, day)
           ?? (EncounterTiersByDay?["event_seen"] is not JObject seen
               || (OnDayList(seen[name], day) && !AbsentOn("event_days", name, day)));

    /// <summary>The merchant slot's ordinary merchants on a day, from how often live play offered each
    /// on each day (merchant_days): live, Tok's Clocks and Orion came from day 4 (0 of 840 encounter
    /// hours on days 1-3), Quixel, Curio and Midsworth from day 2, Pol and the Gold and Diamond merchants
    /// from day 6. A merchant is a candidate from its first day on; it stops after its last day only
    /// when live play would have met it again had it kept coming: at its rate, 3 or more offers expected
    /// on the well-measured days after (Curio, days 2-5, and Silvia, 3-5: about 23 each, none seen).
    /// Freiya, seen twice on day 6, stays open. Without merchant_days every merchant is a candidate.</summary>
    public bool OnMerchantList(string name, int day)
    {
        if (EncounterTiersByDay?["merchant_days"] is not JObject seen) return true;
        if (seen[name] is not JObject counts || !counts.HasValues) return false;
        var days = counts.Properties().Select(p => int.Parse(p.Name)).ToList();
        var (first, last) = (days.Min(), days.Max());
        if (day < first) return false;
        if (day <= last || last >= WellMeasuredDay) return !AbsentOn("merchant_days", name, day);
        double Hours(int d) => (double?)EncounterTiersByDay?["hours"]?[d.ToString()] ?? 0;
        var during = Enumerable.Range(first, last - first + 1).Sum(Hours);
        var after = Enumerable.Range(last + 1, WellMeasuredDay - last).Sum(Hours);
        var expected = during > 0 ? counts.Properties().Sum(p => (int)p.Value) / during * after : 0;
        return expected < 3;
    }

    /// <summary>Whether live play's sightings of an encounter (days) put it on a day's list: from the first
    /// day it came to the last, open-ended when it still came on the last well-measured day.</summary>
    private bool OnDayList(JToken? days, int day)
    {
        if (days is not JArray { Count: > 0 } list) return false;
        var (first, last) = (list.Values<int>().Min(), list.Values<int>().Max());
        return first <= day && (day <= last || last >= WellMeasuredDay);
    }

    /// <summary>Whether live play's not offering an encounter on a day cannot be chance, though the day
    /// is inside its window (OnDayList) or after an open-ended one. The day is unseen, and all the
    /// encounter's live offers (countsKey: event_days, merchant_days or special_days, day -> count)
    /// landing on the days it was seen had less than AbsenceOdds chance, given its exposure (the hours
    /// its slot dealt its tier to a hero it is for) on those days and on the unseen stretch around the
    /// day: between two sightings, or from the last one to the last recorded day. The windows ran
    /// through such gaps and stayed open past the well-measured days: B1&B2 came 19 times on day 3 and
    /// 8 on day 5 but in none of day 4's 206 Silver event hours; The Docks and Mountain Pass, 147 and
    /// 133 offers on days 4-7, in none of the 84 of days 8-15. A rare encounter's gap stays open
    /// (Cinder Chase (Gold): 6 offers on days 5, 7 and 8). Without the counts nothing is ruled out.</summary>
    private bool AbsentOn(string countsKey, string name, int day)
    {
        if (EncounterTiersByDay?[countsKey]?[name] is not JObject { HasValues: true } counts
            || EncounterTiersByDay?["exposure"]?[name] is not JObject exposure) return false;
        var seen = counts.Properties().ToDictionary(p => int.Parse(p.Name), p => (int)p.Value);
        if (seen.ContainsKey(day) || day < seen.Keys.Min()) return false;
        double Hours(int d) => (double?)exposure[d.ToString()] ?? 0;
        var from = day;
        while (!seen.ContainsKey(from - 1)) from--;
        var to = day;
        if (day < seen.Keys.Max()) while (!seen.ContainsKey(to + 1)) to++;
        else to = Math.Max(day, LastRecordedDay);
        var during = seen.Keys.Sum(Hours);
        var unseen = Enumerable.Range(from, to - from + 1).Sum(Hours);
        return during > 0 && unseen > 0 && Math.Pow(during / (during + unseen), seen.Values.Sum()) < AbsenceOdds;
    }

    /// <summary>An ordinary event's weight in the event slot's pick within its tier: its live share of
    /// the hours its slot dealt its tier to a hero it is for (event_days over exposure, all its days),
    /// smoothed toward an even share among the tier's candidates (EventShareSmoothing offers' worth).
    /// Live, Gunpowder Cache (Silver) took 14 of 249 such hours (6%), The Lost Crate 173 of 619 (28%),
    /// Likit 138 of 569 (24%); the even pick gave Gunpowder a third of Vanessa's day-2 Silver hours.
    /// Merchants and specials keep an even pick: weighting them explained held-out recordings worse.</summary>
    public double EventShare(string name, int candidates)
    {
        if (EncounterTiersByDay?["event_days"]?[name] is not JObject counts
            || EncounterTiersByDay?["exposure"]?[name] is not JObject exposure) return 1.0 / candidates;
        var offers = counts.Properties().Sum(p => (double)p.Value);
        var hours = counts.Properties().Sum(p => (double?)exposure[p.Name] ?? 0);
        return (offers + EventShareSmoothing) / (hours + EventShareSmoothing * candidates);
    }

    public double EventShareSmoothing = 5;
    public bool HasEventShares => EncounterTiersByDay?["event_days"] is JObject && EncounterTiersByDay?["exposure"] is JObject;

    /// <summary>How unlikely live play's missing an encounter must be before AbsentOn rules a day out.
    /// Leaving one recording out, 0.01 explained the held-out offers best; 0.05 also ruled out 8 offers
    /// the held-out recordings did get (Tinker on days 4 and 6, Tok's Clocks and Farai on day 8...).</summary>
    public double AbsenceOdds = 0.01;

    private int LastRecordedDay => _lastRecordedDay ??= EncounterTiersByDay?["hours"] is JObject { HasValues: true } hours
        ? hours.Properties().Max(p => int.Parse(p.Name))
        : 0;
    private int? _lastRecordedDay;

    /// <summary>The last day with at least half the busiest day's encounter hours (live: day 7; the
    /// later days have too few hours to say an event has stopped coming).</summary>
    private int WellMeasuredDay => _wellMeasuredDay ??= EncounterTiersByDay?["hours"] is JObject { HasValues: true } hours
        ? hours.Properties().Where(p => 2 * (int)p.Value >= hours.Properties().Max(q => (int)q.Value)).Max(p => int.Parse(p.Name))
        : int.MaxValue;
    private int? _wellMeasuredDay;

    /// <summary>Board cells: Played, level 1 has 4; GameData unlocks 2 "carpet sockets" a
    /// level (NumCarpetSocketsUnlockPerLevel), up to the 10 the board has.</summary>
    public int BoardCellsAt(int level) => Math.Min(10, 2 + 2 * level);

    /// <summary>The TCardPlayerEffect a hero starts each run with. The server's hero definitions are
    /// not in GameData; these two OnRunStarted effects are referenced by nothing else in it, and
    /// what they deal is what live runs open with: Jules one Cooler or Stove (2 runs; ghost pool day
    /// 1, 36 of 36 boards, 19 Cooler : 17 Stove, all on sockets 3-6), The Dragons one Note (2 runs;
    /// day 1, 37 of 47 boards hold one, the rest have added a second).</summary>
    public Dictionary<string, Guid> StartingEffects = new()
    {
        ["Jules"] = Guid.Parse("15d06ad8-c064-40e4-be83-ffc3be8fc5d9"),  // [PlayerAttributes] Add random Stove or Cooler
        ["Hero8"] = Guid.Parse("1979db9f-4729-413d-b313-9018cf299578"),  // [PlayerAttributes] Add random music note
    };

    /// <summary>The Temple's guardians (hour 4 of a Temple expedition), left to right (326 of 326).</summary>
    private static readonly Guid[] Guardians =
    {
        Guid.Parse("4ce6d441-4aed-455b-b83f-0b057b462515"),  // Mythkeeper
        Guid.Parse("d1dc075f-f5d4-4bb7-9655-55591e123941"),  // Greenheart Guardian
        Guid.Parse("a5103989-fb08-4ac6-a5e8-6a610e0b1d46"),  // Qomatz
    };

    /// <summary>What an expedition does to the rest of its day. Its step names a "replacement set"
    /// (NewSetIdOnExit) that the server deals the next hours from; the set is not in GameData, so this is
    /// what live play showed, per set: the hour (1-based, as HourPlan) and the encounters that hour offers
    /// instead of the usual ones. Crash Site Expedition (day 6, 3 of 3 runs, steps Tactical, Zoology and
    /// Astrometrics taken): hour 2 offered only Crystal Growth Chamber, the monster hour only Conspiracy
    /// Theorist, Augmented Hellbilly and The Vessel (left to right); all three runs lost that fight, its
    /// reward was the monster's Exit step (TActionExitReplacementSet) and the hours after were the usual
    /// ones. Temple Expedition (day 9, 1 run, Fiery Door): hour 2 offered the three Fiery trap monsters;
    /// the run lost, got Blowguns Exit, and its monster hour was the usual one. The Toxic and Obsidian
    /// Doors deal their own trap monsters. What a won fight leads to is from the bazaardb runs (tools/s20/expeditions.py,
    /// 10-08..10-12 and 10-23..10-28): after Crash Site's monster (won in 498 of 508 and 520 of 549 expeditions) hour 4 is
    /// Command Nexus (496 and 520) and hour 5 Cargo Hold (496 and 518); after the trap room (won in 324 of 336 and 351 of 368) the
    /// monster hour is the Vault of the door (322 and 348), hour 4 the three guardians (324 and 352) and hour 5, if the guardian is
    /// beaten, the Reliquary (293 and 333). A lost fight's Exit step ends the set, the usual hours follow.</summary>
    public Dictionary<Guid, Dictionary<int, Guid[]>> ReplacementSets = new()
    {
        // [Crash Site Expedition] Tactical, Zoology, Engineering, Med-Bay, Astrometrics
        [Guid.Parse("bc2ca2fe-2958-4cff-8c5a-ff30592d2b76")] = new()
        {
            [2] = new[] { Guid.Parse("2950afee-ce0e-40c1-becb-735570e560c5") },  // Crystal Growth Chamber
            [3] = new[]
            {
                Guid.Parse("7718437a-cc2e-44d0-b3f1-4a370ea84fdc"),  // Conspiracy Theorist
                Guid.Parse("10504dc3-99cf-46be-b8ac-ea0be24c7b0b"),  // Augmented Hellbilly
                Guid.Parse("4ef60802-3b84-482a-8ba5-640534a94c64"),  // The Vessel
            },
            [4] = new[] { Guid.Parse("54a0e045-36fe-4de4-92fb-9254fa73c48f") },  // Command Nexus
            [5] = new[] { Guid.Parse("07139793-c844-4fbb-ad90-9f279843cdc8") },  // Cargo Hold
        },
        // [Jungle Expedition] Fiery Door
        [Guid.Parse("ffc6b072-d9e1-4a1c-b0e7-6d0a9da5c591")] = new()
        {
            [2] = new[]
            {
                Guid.Parse("14854ca0-bd1f-4f63-951b-97c1afb3af3b"),  // Blowguns Monster (Fiery)
                Guid.Parse("16a97acb-0b8c-4d04-b30a-c861a52a82e2"),  // Caltrops Monster (Fiery)
                Guid.Parse("3b0b8b93-75bd-4a2d-8001-1cb8171e71bb"),  // Boulder Monster (Fiery)
            },
            [3] = new[] { Guid.Parse("a1d43a69-6798-41a2-b356-211a726eee9d") },  // Temple Vault (Fiery)
            [4] = Guardians,
            [5] = new[] { Guid.Parse("5852a0ba-c097-419b-98b7-dadd8bd7ae6e") },  // Temple Reliquary
        },
        // [Jungle Expedition] Toxic Door 
        [Guid.Parse("fc9adb79-acc7-4021-800c-358853eae91f")] = new()
        {
            [2] = new[]
            {
                Guid.Parse("7570c77c-7d47-4ab2-ab33-a140bcdf4b70"),  // Blowguns Monster (Toxic)
                Guid.Parse("e915e6f0-93c1-46cc-a546-3867f192bb17"),  // Caltrops Monster (Toxic)
                Guid.Parse("374416cd-89ed-451d-a131-e3839400432e"),  // Boulder Monster (Toxic)
            },
            [3] = new[] { Guid.Parse("810acb8e-e60a-4a84-b773-431d4d10a071") },  // Temple Vault (Toxic)
            [4] = Guardians,
            [5] = new[] { Guid.Parse("5852a0ba-c097-419b-98b7-dadd8bd7ae6e") },  // Temple Reliquary
        },
        // [Jungle Expedition] Obsidian Door 
        [Guid.Parse("3e44be75-cf74-489f-9c9c-a5a1d64bd172")] = new()
        {
            [2] = new[]
            {
                Guid.Parse("9283b658-2d0b-4c0a-8e62-b185a8ac6ad0"),  // Blowguns Monster (Obsidian)
                Guid.Parse("967508d9-5c1b-4084-a445-23e53a3839bc"),  // Caltrops Monster (Obsidian)
                Guid.Parse("b654d08b-cd50-44af-b92c-ebf189d81547"),  // Boulder Monster (Obsidian)
            },
            [3] = new[] { Guid.Parse("7a6ce8eb-3098-403f-96d4-faa47048272b") },  // Temple Vault (Obsidian)
            [4] = Guardians,
            [5] = new[] { Guid.Parse("5852a0ba-c097-419b-98b7-dadd8bd7ae6e") },  // Temple Reliquary
        },
        // [Tiny World Expedition] You have been shrunk! (new in Season 20, never recorded). GameData names its
        // rooms and monsters but neither their order nor their hours: taken to run as Crash Site does, a room in
        // hour 2 and its monster in hour 3, then the room the device is for. Losing to Barnacle Bigwig or
        // Bananniboss ends it (RewardDefeat deals You Awaken Later, TActionExitReplacementSet).
        [Guid.Parse("e40c7e1f-6c6c-4a13-ad28-7bcd0d1af531")] = new()
        {
            [2] = new[] { Guid.Parse("875caea4-93c5-440b-a9fd-2886eeaa0fc5") },  // Where am I?
            [3] = new[] { Guid.Parse("1a3f7d6a-3f24-42dc-ba27-9d4bf199d0b8") },  // Bananniboss
            [4] = new[] { Guid.Parse("f418a73c-d442-4ee1-aa7f-ec43f0418d9f") },  // Ethergy Nexus
        },
    };

    /// <summary>The Thieves Guild (a Medallion sold opens it "at the start of the next day", its tooltip):
    /// offered beside the day's first encounter hour's choices while it is out of the exclusion set and the
    /// Medallion's Custom_12 is set (GameData: SpawningChance 1, ShouldProgressHour false, so the hour goes on
    /// after it). How the server shows it was never recorded.</summary>
    public static readonly Guid ThievesGuild = Guid.Parse("e792b6a6-2f85-4190-8e3c-002d2736d03d");

    // ---- tools/run_sim/encounter_tiers_by_day_s20.json (tools/s20/fit_encounters.py) ----

    /// <summary>What an hour offers, when --encounter-tiers names no file (relative to the working directory).</summary>
    public const string DefaultEncounters = "tools/run_sim/encounter_tiers_by_day_s20.json";

    /// <summary>The fitted hour lists: what each of an hour's three places (merchant, event, special) deals
    /// on a day, with weights, fitted to recorded runs of patch 10-23. An hour's options come in
    /// that order, and each place has its own list whatever the cards' kind: the event place also deals
    /// Aerodrome, Mysterious Portal, the Travel Agent and the duels, the special place Gunpowder Cache and
    /// Moonlit Meadow. Drawn by weight among those still eligible. Days past the last listed
    /// one use it. With a file that has no lists the older rules apply.</summary>
    public bool HasLists => EncounterTiersByDay?["lists"] is JObject;

    public JObject? ListFor(int day, int hour, string slot) => Cell(EncounterTiersByDay?["lists"]?[slot] as JObject, day, hour);

    /// <summary>A day's cell, or its hour's when the file was fitted by hour ("3:4").</summary>
    private static JObject? Cell(JObject? days, int day, int hour)
        => days is null ? null : days[LastListed(days, day)] as JObject ?? days[$"{LastListed(days, day)}:{hour}"] as JObject;

    /// <summary>The day's monsters by position (left, middle, right), id -> weight, or null where the file
    /// has none for the day.</summary>
    public List<Dictionary<Guid, double>>? MonsterListsFor(int day)
        => EncounterTiersByDay?["monsters"] is JObject days && days[LastListed(days, day)] is JArray positions
            ? positions.OfType<JObject>().Select(p => p.Properties().ToDictionary(o => Guid.Parse(o.Name), o => (double)o.Value)).ToList() : null;

    private static string LastListed(JObject days, int day)
        => days.Properties().Select(p => int.Parse(p.Name.Split(':')[0])).Where(d => d <= day).DefaultIfEmpty(1).Max().ToString();

    public string Describe()
        => $"hero={Hero} startGold={StartingGold}+income{Income} startXp={StartingXp} startHp={StartingHealth} board=2+2/level "
           + $"hours=[{string.Join(",", HourPlan)}] monsterHourXp={MonsterHourXp} merge={MergeDuplicates} "
           + $"pvpLoss=day×{PvpLossPerDay} levelUp=level_ups.Rewards encounterTiers={(EncounterTiersByDay is null ? "flat" : $"live-by-day specials=live-days{(EncounterTiersByDay["event_seen"] is null ? "" : " events=live-days")}")} loot=pick1of{LootChoices} "
           + $"socketEffects=start({(StartingEffects.ContainsKey(Hero) ? "yes" : "none")})+spawned";
}

/// <summary>
/// What real players of the simulated hero hold on each day: the bot's whole
/// sense of what is good. It imitates rather than evaluates, so a run measures how
/// the economy, shops and fights carry a real-looking build, not how strong an
/// optimiser could be.
/// </summary>
public sealed class Prior
{
    private readonly Dictionary<int, Dictionary<Guid, double>> _share = new();
    public readonly List<GhostPool.Board> LateBoards;
    /// <summary>All real boards of the hero, for following the closest one a little ahead.</summary>
    public readonly List<GhostPool.Board> Boards;

    public Prior(GhostPool pool, string hero)
    {
        // Either side of a recorded fight is a real player's board of the day; the Season 20 pool has
        // opponents only (convert_pool.py).
        var own = pool.Boards.Where(b => b.Hero == hero).ToList();
        foreach (var group in own.GroupBy(b => b.Day))
        {
            var counts = new Dictionary<Guid, double>();
            foreach (var board in group)
                foreach (var id in board.Items.Concat(board.Skills).Select(c => c.Id).Distinct())
                    counts[id] = counts.GetValueOrDefault(id) + 1;
            _share[group.Key] = counts.ToDictionary(p => p.Key, p => p.Value / group.Count());
        }
        LateBoards = own.Where(b => b.Day >= 9 && b.Items.Count() >= 4).ToList();
        Boards = own.Where(b => b.Items.Count() >= 3).ToList();
    }

    /// <summary>Share of real boards around this day holding the card.</summary>
    public double Share(Guid id, int day)
    {
        double total = 0;
        var n = 0;
        for (var d = day - 1; d <= day + 1; d++)
            if (_share.TryGetValue(d, out var map))
            {
                total += map.GetValueOrDefault(id);
                n++;
            }
        return n == 0 ? 0 : total / n;
    }
}

public sealed partial class RunSimulator
{
    private readonly RunData _data;
    private readonly CardRepository _repo;
    private readonly GhostPool _ghosts;
    private readonly Prior _prior;
    private readonly RunConfig _config;
    private Random _rng;
    private Random _intuition;
    private SpawnQuery _spawn;
    private readonly CombatRules _rules = new()
        { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
    /// <summary>Fight seeds count up from seed * 1000 (each fight takes the next); the run phase's
    /// engines take theirs from the same count, mixed (RunPhaseSeed).</summary>
    private int _seedCounter;
    private int _runSeed;

    /// <summary>Switch all future environment RNG (shops, encounters, events, monsters, PvP, sparring)
    /// to an independent CRN worldline seed right before executing a branch action at a fixed root.</summary>
    public void ReseedFuture(int futureSeed)
    {
        _runSeed = futureSeed;
        _rng = new Random(Seeds.Of(futureSeed, Seeds.Stream.Run));
        _intuition = new Random(Seeds.Of(futureSeed, Seeds.Stream.Intuition));
        _spawn = new SpawnQuery(_data, _rng);
        _seedCounter = futureSeed * 1000;
        _sparringDay = -1;
    }

    // Run state.
    private int _day, _gold, _level = 1, _xp, _healthMax, _prestige, _wins, _losses, _income;
    /// <summary>The hero's own regeneration, kept for every fight: Enjoy the Scenery +3, Found a
    /// Healing Spring +10 (its RegenApplyAmount), Vitality Stew... Live, Vanessa ends runs with 3 to 24.</summary>
    private int _regen;
    private int _hour;
    /// <summary>Max Health for the rest of the day (Wishful Drinking, Jules' Cafe's Relax: 5-10% of Max
    /// Health) and for the hour, on top of _healthMax, which is the run's own. Gone at the next day's
    /// (hour's) start (EndDay, EndHour).</summary>
    private int _healthMaxToday, _healthMaxThisHour;
    /// <summary>The Max Health the player has now, the day's and hour's included: what fights,
    /// conditions, the observation and the run's record read.</summary>
    private int HealthMaxNow => Math.Max(1, _healthMax + _healthMaxToday + _healthMaxThisHour);

    /// <summary>Takes the run's decisions instead of the built-in sparring bot (RL environments,
    /// RunSim/EnvServer.cs). Null keeps the bot, unchanged.</summary>
    public IRunPolicy? Policy { get; set; }

    /// <summary>When set, each PvP hour first scores the board against this day's sparring
    /// partners (Strength: a win 1, a loss the share of their health taken) into Potential, the
    /// shaping term RL environments add (EnvServer --shaping). Costs SparringPartners fights a day.</summary>
    public bool TrackPotential { get; set; }

    public double Potential { get; private set; }

    /// <summary>Where Strength() draws its sparring partners (null: the run's own opponents, as
    /// the bot always has). env-server --phi-feature points it at the train boards, so the
    /// potential it shows the policy never comes from held-out boards, even in an eval run.</summary>
    public GhostPool? SparringPool { get; set; }

    /// <summary>F3: with a Policy, the policy picks which item a pedestal or an event's "choose an
    /// item" effect (an upgrade, enchantment or attribute gain on the X-most target) goes to, as a
    /// "target" decision over the eligible board items, instead of the bot's best by Score
    /// (env-server --targets). Off keeps the rule; the bot never asks.</summary>
    public bool PolicyTargets { get; set; }

    /// <summary>Midgame curriculum (env-server --withhold): cards no source deals or gives this run until
    /// WithheldUntilDay (exclusive; int.MaxValue = the whole run). Null (the default) is the run as before.</summary>
    public HashSet<Guid>? Withheld { get; set; }
    public int WithheldUntilDay { get; set; } = int.MaxValue;
    /// <summary>Acquisitions refused because the card was withheld (should stay 0: offers are filtered first).</summary>
    internal static int WithheldLeaks;
    private bool IsWithheld(Guid id) => Withheld is { } w && _day < WithheldUntilDay && w.Contains(id);

    /// <summary>env-server --pvp-log: each PvP's day, the ghost board's key and hero, and the result. Read only.</summary>
    public Action<(int Day, string Key, string Hero, bool Won)>? OnPvpResult { get; set; }

    /// <summary>env-server --sell-targets: selling a card whose "when sold" effect goes to the leftmost matching item
    /// (TTargetCardXMost LeftMostCard) asks the policy a "target" decision over the matching board items, in board
    /// order (option 0 = today's leftmost, so answering 0 is the run as before). The chosen item is laid out first
    /// for that sale only (live: drag it leftmost, sell, Arrange). Off keeps the rule.</summary>
    public bool PolicySellTargets { get; set; }
    private Held? _leftmostOverride;
    private List<Held>? _sellCandidates;
    private List<(Held Held, int Socket)>? _saleLayout;
    private List<Held>? _saleBoard;  // the board _saleLayout was laid out for; once the sale changes it, Arrange() again
    /// <summary>--sell-targets self-check over all runs of the process: the sale changed exactly the intended
    /// candidate (hit), another or several (miss), or none of them (none: e.g. a capped or temporary effect).</summary>
    internal static int SellTargetHit, SellTargetMiss, SellTargetNone;
    private static string Mark(Held h) => h.Tier + "|" + string.Join(",", h.Gains.OrderBy(g => g.Key.ToString()).Select(g => $"{g.Key}={g.Value}"));

    /// <summary>Common random numbers (play --crn, env-server --crn): the PvP opponent and fight, the monster hour's fight
    /// and each merchant deal (its shelf, its sale, its Lucky Clover-type engine) draw from streams of their own, seeded by
    /// where in the run they are (Seeds.Pvp, PvpFight, MonsterFight: the day and hour; Seeds.Shop: day, hour, visit and
    /// deal), not from the run's shared Random and fight count. Two runs of one seed that part at a decision then meet the
    /// same opponents and shelves afterwards: one more reroll no longer shifts every later draw. Each stream is still
    /// SplitMix64 of the run seed, so across seeds they stay independent and unbiased. Off (the default) is the run as
    /// before, draw for draw.</summary>
    public bool Crn { get; init; }

    /// <summary>Crn: the merchant visit of this hour (0, 1... if one hour opens several), for the shop stream's key.</summary>
    private (int Day, int Hour, int Visit) _shopVisit = (-1, -1, -1);

    /// <summary>Crn: the monster fights so far this hour, so a second one (an event's) does not reuse the first's seed
    /// (MonsterFightSeed).</summary>
    private (int Day, int Hour, int Fights) _monsterFights = (-1, -1, 0);

    private int NextShopVisit()
    {
        var visit = _shopVisit.Day == _day && _shopVisit.Hour == _hour ? _shopVisit.Visit + 1 : 0;
        if (!_dry) _shopVisit = (_day, _hour, visit);  // a what-if's visit is not the run's: the real one keeps its key
        return visit;
    }

    /// <summary>A merchant's deal (the visit's first shelf or a reroll's). With Crn, on its own Random seeded by
    /// (day, hour, visit, deal): the shelf (SpawnQuery), the sale and the dealt-trigger engine's seed come from it,
    /// and the run's Random and fight count are not touched. Without, exactly as it always dealt.</summary>
    private List<Offer> Deal(RunData.Merchant merchant, HashSet<Guid> shown, int visit, int deal)
    {
        if (!Crn) return Dealt(merchant, OnSale(merchant, Stock(merchant.SpawnContext, shown, merchant: true)));
        var key = (((long)_day * 100 + _hour) * 100 + visit) * 1000 + deal;
        var rng = new Random(Seeds.Of(_runSeed, Seeds.Stream.Shop, key));
        var offers = OnSale(merchant, Stock(merchant.SpawnContext, shown, merchant: true, spawn: new SpawnQuery(_data, rng)), rng);
        return Dealt(merchant, offers, engineSeed: rng.Next());
    }

    /// <summary>The "when sold" target of a card at its tier, if it goes to the leftmost matching item.</summary>
    private JObject? SoldLeftmostTarget(Held sold)
    {
        if (!_data.CardRows.TryGetValue(sold.Card.Id, out var row) || row["Abilities"] is not JObject abilities) return null;
        var ids = J.At(row, "Tiers", sold.Tier, "AbilityIds") as JArray;
        foreach (var p in abilities.Properties())
        {
            if (ids is not null && ids.Count > 0 && !ids.Any(i => (string?)i == p.Name)) continue;
            if (p.Value is not JObject ability || (string?)J.At(ability, "Trigger", "$type") != "TTriggerOnCardSold") continue;
            var subject = J.At(ability, "Trigger", "Subject") as JObject;
            if (subject is not null && (string?)subject["$type"] != "TTargetCardSelf") continue;
            if (J.At(ability, "Action", "Target") is JObject target && (string?)target["$type"] == "TTargetCardXMost"
                && (string?)target["TargetMode"] == "LeftMostCard") return target;
        }
        return null;
    }

    /// <summary>--sell-targets: the board items the sold card's leftmost effect may reach, in board order; with two or
    /// more the policy picks (option 0 = the leftmost, today's target). Null: nothing to choose.</summary>
    private Held? AskSellTarget(Held sold)
    {
        if (SoldLeftmostTarget(sold) is not { } target) return null;
        var excludeSelf = (bool?)target["ExcludeSelf"] ?? false;
        while (true)
        {
            var layout = Arrange();
            var candidates = layout.OrderBy(p => p.Socket).Select(p => p.Held)
                .Where(h => _repo.Items.ContainsKey(h.Card.Id) && !(excludeSelf && h == sold) && CardRules.Matches(target["Conditions"], h))
                .ToList();
            if (candidates.Count < 2) return null;
            _sellCandidates = candidates;
            _saleLayout = layout;
            _saleBoard = _board.ToList();
            // The sold card is marked on its own entity (Decision.Sold, env-server ent_sold), never through the
            // options' Encounter id: the policy reads it as it reads every held card, from what it does.
            var choice = Ask(new Decision("target", candidates.Select(h => new DecisionOption("target", h.Card.Id, h.Tier)).ToList()) { Refreshable = true, Sold = sold, Targets = candidates });
            if (choice == Reask) { _saleLayout = null; continue; }
            _today["sellTargets"] = ((int?)_today["sellTargets"] ?? 0) + 1;
            if (choice != 0) _today["sellTargetsMoved"] = ((int?)_today["sellTargetsMoved"] ?? 0) + 1;
            return choice == 0 ? null : candidates[choice];
        }
    }

    /// <summary>The layout of the sale in progress: the one the sell-target candidates were read from (Arrange() is
    /// not asked twice), with the chosen target (if any) moved to the leftmost occupied socket. The items that were
    /// left of it shift right by its width, everything right of it stays where it was: gaps are kept, as when a
    /// person drags the item to the front.</summary>
    private List<(Held Held, int Socket)> ArrangeForSale()
    {
        var placed = _saleLayout is { } cached && _saleBoard is { } board && board.SequenceEqual(_board) ? cached : Arrange();
        if (_leftmostOverride is not { } first || placed.All(p => p.Held != first)) return placed;
        var start = placed.Min(p => p.Socket);
        var from = placed.First(p => p.Held == first).Socket;
        return placed.Select(p => p.Held == first ? (p.Held, start) : p.Socket < from ? (p.Held, p.Socket + first.Cells) : p)
            .OrderBy(p => p.Item2).ToList();
    }

    /// <summary>A sale the policy chose (shop, encounter choice, event step). With --sell-targets the sold card's
    /// leftmost "when sold" effect asks its target first (AskSellTarget); the self-check then counts whether the sale
    /// changed exactly the intended candidate.</summary>
    private void PolicySell(Held sold, Func<Decision>? nextDecision = null)
    {
        _sellCandidates = null;
        _saleLayout = null;
        _saleNextDecision = nextDecision;
        try
        {
            _leftmostOverride = PolicySellTargets && Policy is not null ? AskSellTarget(sold) : null;
        }
        finally
        {
            _saleNextDecision = null;
        }
        var watch = _sellCandidates?.Select(h => (h, Mark(h))).ToList();
        var intended = _leftmostOverride ?? _sellCandidates?.FirstOrDefault();
        try { Sell(sold); }
        finally { _leftmostOverride = null; _saleLayout = null; }
        if (watch is not null)
        {
            // Self-check: which candidates did the sale change? Exactly the intended one is a hit.
            var changed = watch.Where(w => Mark(w.h) != w.Item2).Select(w => w.h).ToList();
            if (changed.Count == 0) Interlocked.Increment(ref SellTargetNone);
            else if (changed.Count == 1 && changed[0] == intended) Interlocked.Increment(ref SellTargetHit);
            else Interlocked.Increment(ref SellTargetMiss);
        }
    }

    /// <summary>F3: up to count of the candidates, picked one at a time by the policy (options in
    /// the bot's Score order, so the rule's pick is the first).</summary>
    private List<Held> PickTargets(Func<List<Held>> candidates, int count)
    {
        var picked = new List<Held>();
        while (picked.Count < count)
        {
            // Listed again before each pick: a person may have moved items between board and stash meanwhile (Reask).
            var left = candidates().Where(h => !picked.Contains(h)).OrderByDescending(Score).ToList();
            if (left.Count == 0) break;
            var held = left[0];
            if (left.Count > 1)
            {
                var choice = Ask(new Decision("target", left.Select(h => new DecisionOption("target", h.Card.Id, h.Tier)).ToList()) { Refreshable = true, Targets = left });
                if (choice == Reask) continue;
                held = left[choice];
            }
            picked.Add(held);
        }
        return picked;
    }

    /// <summary>D3 curriculum (env-server --midgame-own, program.md section 5's second exception as widened
    /// on 2026-10-24): start the run on this board's day, with its items, skills, socket effects, level,
    /// experience, gold, income, health and prestige, instead of day 1. Null (the default, and every
    /// run, record-bot and guard run) is a normal run, unchanged.</summary>
    public GhostPool.Board? StartFrom { get; set; }

    /// <summary>With StartFrom: the wins, losses and Fates of the run the board was taken from (exp-143,
    /// the policy's own runs). Null estimates the wins from the day (exp-099, players' boards).</summary>
    public (int Wins, int Losses, bool FatesUsed)? StartRecord { get; set; }

    /// <summary>exp-143: when set, called at the start of every day from day 2 on with this run's state as a
    /// board (items, skills, socket effects, level, experience, gold, income, health, prestige) and its
    /// wins, losses and Fates. Read only: the run goes on exactly as without it.</summary>
    public Action<GhostPool.Board, (int Wins, int Losses, bool FatesUsed)>? OnDayStart { get; set; }

    /// <summary>With StartFrom: restore the start's stash as well (env-server --midgame-keep-stash).</summary>
    public bool RestoreStash { get; set; }

    /// <summary>Stash cards restored by starts (env-server self-check).</summary>
    public static int StashRestored;

    // ---------- midgame r2 per-run counters (env-server self-check, by start type) ----------

    /// <summary>The start type env-server gave this run (EnvServer.StartTypes); 0 natural.</summary>
    public int StartType { get; set; }
    /// <summary>The run's wins so far (final once it is over).</summary>
    public int Wins => _wins;
    /// <summary>The main-line items (env-server --withhold): what is "off-line" for the counters below.</summary>
    public static HashSet<Guid> MainLine = new();
    /// <summary>Refused acquisitions of withheld cards in this run (in a collapse start these are the intended
    /// effect, not a leak); stash cards a start restored.</summary>
    public int LeaksRun, StashRestoredRun;
    /// <summary>Off-line items acquired on days 8-12 and still held two day starts later (the switch proxy), and
    /// off-line items in the stash summed over the day starts 9-13 (day ends 8-12).</summary>
    public int OfflineKept, OfflineStashDays;
    private readonly Dictionary<Held, int> _offlineSeen = new(ReferenceEqualityComparer.Instance);
    private int _trackFrom;

    /// <summary>PvP wins and losses per day of this run (index = day; real fights only, not dry runs).</summary>
    public readonly int[] DayWins = new int[32], DayLosses = new int[32];
    /// <summary>Mantis Shrimp (env-server sets it from the rules DB): "shrimp held at the day-8 start".</summary>
    public static Guid Shrimp = Guid.Empty;
    /// <summary>The run's state at its day-8 start (or at its start day, if it started later): that day (0 if the run
    /// ended before day 8), the record then, and whether Mantis Shrimp was held (board or stash).</summary>
    public int D8Day, D8Wins, D8Losses;
    public bool D8Shrimp;

    /// <summary>Positive withholding evidence (review r3 L1), per run: withheld cards that entered the board or stash
    /// while withheld, after the start (should be 0: copies restored by a collapse start are present at the start and do
    /// not count); and main-line cards gained after the start, in any run (the control: main-line cards still arrive).
    /// Counted per held item at the day start it is first seen.</summary>
    public int WithheldGained, MainLineGained;
    private HashSet<Held>? _seenHeld;

    private void TrackGained()
    {
        var first = _seenHeld is null;
        _seenHeld ??= new HashSet<Held>(ReferenceEqualityComparer.Instance);
        foreach (var h in _board.Concat(_stash))
        {
            if (!_seenHeld.Add(h) || first) continue;
            if (IsWithheld(h.Card.Id)) WithheldGained++;
            if (MainLine.Contains(h.Card.Id)) MainLineGained++;
        }
    }

    private void TrackDay8()
    {
        if (D8Day != 0 || _day < 8) return;
        (D8Day, D8Wins, D8Losses) = (_day, _wins, _losses);
        D8Shrimp = Shrimp != Guid.Empty && _board.Concat(_stash).Any(h => h.Card.Id == Shrimp);
    }

    /// <summary>At each day start from day 8 (or the start day, if later): items present at the first tracked day
    /// start count as held before; an off-line item first seen at day start D (acquired on day D-1) and present at
    /// day start D+2 counts once in OfflineKept.</summary>
    private void TrackOffline()
    {
        if (MainLine.Count == 0 || _day < 8 || _day > 15) return;
        if (_trackFrom == 0) _trackFrom = _day;
        foreach (var h in _board.Concat(_stash))
        {
            if (MainLine.Contains(h.Card.Id)) continue;
            if (!_offlineSeen.TryGetValue(h, out var first))
                _offlineSeen[h] = _day == _trackFrom ? 0 : _day;
            else if (first > 0 && first <= 13 && _day == first + 2)
                OfflineKept++;
        }
        if (_day >= 9 && _day <= 13) OfflineStashDays += _stash.Count(h => !MainLine.Contains(h.Card.Id));
    }

    public RunObservation Observe() => new(
        _day, _hour, _gold, _level, _xp, _income, HealthMaxNow, _prestige, _wins, _losses, _config.Hero, _over, Potential,
        _board.ToList(), _stash.ToList(), _skills.ToList(), _sockets.All.Select(p => (p.Socket, p.Effect.Card, p.Effect.Tier)).ToList(),
        _window?.ToList(), _fatesUsed)
    {
        SellValues = _board.Concat(_stash).ToDictionary(h => h, SellValue),
        BoughtThisVisit = new HashSet<Held>(_boughtThisVisit),
    };

    /// <summary>The cards bought at the merchant whose page is open (Observe).</summary>
    private readonly HashSet<Held> _boughtThisVisit = new();

    /// <summary>During a policy's shop decision: the offers it cannot afford yet (not options; the
    /// observation shows them so the policy can sell or save for them). Null otherwise.</summary>
    private List<Offer>? _window;

    /// <summary>Points the combat engine's transform picker at this run (hero, day). Several runs
    /// in one process (EnvServer) take turns; the picker is static.</summary>
    public void InstallTransforms() => Transforms.Install(_repo, _data, () => _config.Hero, () => Math.Max(1, _day),
                                                          Withheld is null ? null : IsWithheld);

    /// <summary>Sees each decision the built-in bot makes, as the Decision a policy would get and
    /// the index of the option the bot took (`record-bot`, behaviour cloning in tools/rl). Called
    /// before the choice is applied; never changes what the bot does. Decisions inside a what-if
    /// (StrengthIf: the bot trying an event or a level-up reward before choosing) are not the run's
    /// and are not passed on; they used to be, ahead of the real choice.</summary>
    public Action<RunSimulator, Decision, int>? Recorder { get; set; }

    private void Record(Decision decision, int chosen)
    {
        if (chosen >= 0 && !_dry) Recorder?.Invoke(this, decision, chosen);
    }

    /// <summary>A policy's answer to a Refreshable decision: list its options again (PlayServer, after the board was laid out anew).</summary>
    internal const int Reask = -2;

    private int Ask(Decision decision)
    {
        var index = Policy!.Choose(this, decision);
        if (index == Reask && decision.Refreshable) return Reask;
        return index >= 0 && index < decision.Options.Count ? index : decision.Options.Count - 1;
    }
    private bool _fatesUsed, _over;
    private string _outcome = "timeout";
    private readonly List<Held> _board = new();
    private readonly List<Held> _skills = new();
    private SocketBoard _sockets = new();
    private readonly HashSet<Guid> _visitedSingle = new();
    /// <summary>The encounters offered so far today. Real runs never offer one twice in a day and repeat freely
    /// across the day boundary (runs of 10-08..10-12: see docs/S20_PORT.md); the simulator used to leave out
    /// the previous hour's three only, across the boundary too.</summary>
    private readonly HashSet<Guid> _offeredToday = new();
    /// <summary>The replacement set an expedition's step put the rest of the day under
    /// (RunConfig.ReplacementSets), or null.</summary>
    private Guid? _replacementSet;
    private HashSet<Guid> _target = new();
    private List<Guid> _targetOrder = new();

    // Measurements.
    private readonly JArray _days = new();
    private JObject _today = new();
    private readonly Dictionary<Guid, int> _firstSeenDay = new();
    private readonly Dictionary<Guid, int> _boughtDay = new();

    public RunSimulator(RunData data, CardRepository repo, GhostPool ghosts, Prior prior,
                        RunConfig config, int seed)
    {
        _data = data;
        _repo = repo;
        _ghosts = ghosts;
        _prior = prior;
        _config = config;
        // Mixed, not seed itself: runs seeded base + i (every env-server slot, every `run`) dealt their
        // shops, events and opponents in lockstep, each draw the last run's plus a fixed offset (Seeds).
        _runSeed = seed;
        _rng = new Random(Seeds.Of(seed, Seeds.Stream.Run));
        _intuition = new Random(Seeds.Of(seed, Seeds.Stream.Intuition));
        _spawn = new SpawnQuery(data, _rng);
        _seedCounter = seed * 1000;
        Transforms.Install(repo, data, () => _config.Hero, () => Math.Max(1, _day));
    }

    public JObject Run(int seed)
    {
        _gold = _config.StartingGold;
        _xp = _config.StartingXp;
        _income = _config.Income;
        _healthMax = _config.StartingHealth;
        (_healthMaxToday, _healthMaxThisHour) = (0, 0);
        _regen = 0;
        _prestige = _data.PrestigeInitial;
        Array.Clear(_counters);
        _excluded.Clear();
        _excluded.UnionWith(_data.ExclusionSet);
        Retarget(initial: true);
        var firstDay = StartFrom is { } start ? Begin(start) : 1;

        for (_day = firstDay; _day <= _config.MaxDays && !_over; _day++)
        {
            EndDay();
            TrackOffline();
            TrackDay8();
            TrackGained();
            if (OnDayStart is { } onDayStart && _day >= 2 && (StartFrom is null || _day > firstDay)) onDayStart(Capture(), (_wins, _losses, _fatesUsed));
            _today = new JObject
            {
                ["day"] = _day, ["bought"] = new JArray(), ["gained"] = new JArray(),
                ["choices"] = new JArray(), ["offersSeen"] = 0, ["rerolls"] = 0, ["levelUps"] = 0, ["sold"] = new JArray(), ["lost"] = new JArray(), ["eventFights"] = new JArray(),
                ["fights"] = new JArray(),
            };
            AddGold(_income);
            if (_day == 1) StartingSocketEffects();
            if (_day > 1) Retarget(initial: false);
            Dispatch(RunTrigger.DayStarted);
            _hour = 0;
            _offeredToday.Clear();
            _replacementSet = null;
            foreach (var hour in _config.HourPlan)
            {
                if (_over) break;
                EndHour();
                _hour++;
                Dispatch(RunTrigger.HourStarted);
                if (_over) break;
                if (hour != "pvp" && ReplacedHour() is { } replaced) Replaced(replaced);
                else
                    switch (hour)
                    {
                        case "encounter": Encounter(); break;
                        case "pve": Pve(); break;
                        case "pvp": Pvp(); break;
                    }
                PayLevelUps();
            }
            _days.Add(_today);
        }

        return new JObject
        {
            ["seed"] = seed,
            ["hero"] = _config.Hero,
            ["outcome"] = _outcome,
            ["wins"] = _wins,
            ["losses"] = _losses,
            ["lastDay"] = Math.Min(_day - 1, _config.MaxDays),
            ["prestige"] = _prestige,
            ["fatesUsed"] = _fatesUsed,
            ["level"] = _level,
            ["board"] = new JArray(Ordered().Select(Describe)),
            ["skills"] = new JArray(_skills.Select(Describe)),
            ["sockets"] = new JArray(_sockets.Describe()),
            ["targetSize"] = _target.Count,
            ["targetHeld"] = _board.Concat(_skills).Count(h => _target.Contains(h.Card.Id)),
            ["targetSeenDay"] = new JObject(_target.Where(_firstSeenDay.ContainsKey)
                .Select(id => new JProperty(_data.Cards[id].Name, _firstSeenDay[id]))),
            ["targetBoughtDay"] = new JObject(_target.Where(_boughtDay.ContainsKey)
                .Select(id => new JProperty(_data.Cards[id].Name, _boughtDay[id]))),
            ["days"] = _days,
        };
    }

    /// <summary>Takes over a board mid-run (StartFrom). Without StartRecord, wins so far are unknown: half
    /// the days before, so the ten-win cap still means about the same; no losses. Cards the 19.2 data does
    /// not know (or not at that tier) are left out. The cards' run gains come with them (an own board's,
    /// or a player's board's drawn from GhostGains); quests and stash are not on a board, so they start
    /// empty. With TrackPotential, Potential starts at the board's Strength().
    /// Returns the day to start on.</summary>
    private int Begin(GhostPool.Board start)
    {
        int At(string key, int fallback) => start.Attributes.TryGetValue(key, out var v) ? v : fallback;
        _level = Math.Max(1, At("Level", _level));
        _xp = At("Experience", _xp);
        _gold = At("Gold", _gold);
        _income = At("Income", _income);
        // The hero's own Max Health and regeneration: heroAttrs' (pool-gains, Capture) where the board has them. A recorded
        // board's attrs are the live ones, its own player auras in them (Belt, Regenerative...), which the run's fights fold
        // again: solved for the own value on the board's cards. Regeneration a pool-gains row does not write is 0 of its own.
        var own = start.HeroAttributes;
        if (own?.TryGetValue("HealthMax", out var ownMax) == true)
            (_healthMax, _regen) = (ownMax, own.GetValueOrDefault("HealthRegen"));
        else
        {
            // Build solves what it fights with (GhostPool.Build); a bare board fights without its regeneration, a run has it.
            var side = GhostPool.Build(_repo, start, ECombatantId.Player, "start");
            if (own is null) GhostPool.SolveOwnBases(side, start.Day, start.HealthMax, At("HealthRegen", 0));
            (_healthMax, _regen) = (side.HealthMax, side.Regen);
        }
        _prestige = Math.Min(_data.PrestigeInitial, At("Prestige", _prestige));
        if (StartRecord is { } record)
            (_wins, _losses, _fatesUsed) = record;
        else
            _wins = Math.Min(_data.VictoriesToWin - 1, (start.Day - 1) / 2);
        // The hidden counters (RunCounters.cs) as far as the board records them: an own state (Capture) has
        // them all, players' boards none today (0, as at a run's start).
        // pool-gains writes them with the other hero attributes (heroAttrs), less what own auras add.
        for (var n = 3; n < _counters.Length; n++)
            _counters[n] = start.Attributes.TryGetValue($"Custom_{n}", out var counter) ? counter
                : start.HeroAttributes?.GetValueOrDefault($"Custom_{n}") ?? 0;
        // An enchantment the card cannot carry in the 19.2 data is dropped (the card is kept), as an
        // in-run enchant would skip it.
        Held? Take(GhostPool.Card c)
        {
            if (!_data.Cards.TryGetValue(c.Id, out var meta) || !meta.HasTier(c.Tier)) return null;
            var held = new Held { Card = meta, Tier = c.Tier,
                                  Enchantment = !string.IsNullOrEmpty(c.Enchantment) && meta.Enchantments.Contains(c.Enchantment) ? c.Enchantment : null };
            // An own board (Capture) carries its run gains; a player's board draws them like any ghost.
            return GhostPool.Grown(held, c);
        }
        foreach (var c in start.Items.OrderBy(c => c.Position))
            if (_repo.Items.ContainsKey(c.Id) && Take(c) is { } held) _board.Add(held);
        foreach (var c in start.Skills.OrderBy(c => c.Position))
            if (_repo.Skills.ContainsKey(c.Id) && Take(c) is { } held) _skills.Add(held);
        // --midgame-keep-stash: the start's stash too (an own state records it, zone 2), in its order while it fits.
        // Off (the default) keeps the stash empty, as exp-143's own starts always had it.
        if (RestoreStash)
        {
            var cells = 0;
            foreach (var c in start.Cards.Where(c => c.Zone == 2 && c.Type == "Item").OrderBy(c => c.Position))
                if (_repo.Items.ContainsKey(c.Id) && Take(c) is { } held && cells + held.Cells <= StashCells)
                {
                    _stash.Add(held);
                    cells += held.Cells;
                    Interlocked.Increment(ref StashRestored);
                    StashRestoredRun++;
                }
        }
        foreach (var c in start.SocketEffects)
            if (_data.SocketEffects.TryGetValue(c.Id, out var effect) && effect.HasTier(c.Tier))
                _sockets.Sockets[c.Position] = new SocketBoard.Effect(effect, c.Tier, int.TryParse(c.Enchantment, out var note) ? note : null);
        ApplyExclusionsOf(_skills.Concat(_board));
        // exp-099: with the potential tracked, Phi starts at this board's strength against the day's
        // sparring partners (the ones its first PvP will use), as if it had just fought, not at 0.
        _day = start.Day;
        ObservePotentialBoard?.Invoke(this);
        if (TrackPotential) Potential = Strength();
        return start.Day;
    }

    /// <summary>exp-143: this run's state as a board Begin can start from (OnDayStart).</summary>
    private GhostPool.Board Capture()
    {
        var cards = new List<GhostPool.Card>();
        static IReadOnlyDictionary<string, int>? Grown(Held h)
            => h.Gains.Count == 0 ? null : h.Gains.Where(g => g.Value != 0).ToDictionary(g => g.Key.ToString(), g => g.Value);
        cards.AddRange(_board.Select((h, i) => new GhostPool.Card(h.Card.Id, h.Tier, h.Enchantment ?? "", i, 0, "Item") { Gains = Grown(h) }));
        cards.AddRange(_skills.Select((h, i) => new GhostPool.Card(h.Card.Id, h.Tier, h.Enchantment ?? "", 100 + i, 1, "Skill") { Gains = Grown(h) }));
        cards.AddRange(_stash.Select((h, i) => new GhostPool.Card(h.Card.Id, h.Tier, h.Enchantment ?? "", 200 + i, 2, "Item") { Gains = Grown(h) }));
        // A socket's note (keyboard sockets) rides in the enchantment field; players' boards leave it empty.
        cards.AddRange(_sockets.All.Select(p => new GhostPool.Card(p.Effect.Card.Id, p.Effect.Tier, p.Effect.Note?.ToString() ?? "", p.Socket, 3, "SocketEffect")));
        var attributes = new Dictionary<string, int>
        {
            ["Level"] = _level, ["Experience"] = _xp, ["Gold"] = _gold, ["Income"] = _income,
            ["HealthMax"] = HealthMaxNow, ["HealthRegen"] = _regen, ["Prestige"] = _prestige,
        };
        for (var n = 3; n < _counters.Length; n++) attributes[$"Custom_{n}"] = _counters[n];
        // The run's own Max Health and regeneration, as heroAttrs: a loaded capture is not solved as a live snapshot (GhostPool.Build).
        return new GhostPool.Board(_config.Hero, _day, "own", attributes, cards, "")
        {
            HeroAttributes = new Dictionary<string, int> { ["HealthMax"] = HealthMaxNow, ["HealthRegen"] = _regen },
        };
    }

    private static string Describe(Held h)
        => $"{h.Card.Name}@{h.Tier}" + (h.Enchantment is null ? "" : $"+{h.Enchantment}");

    private void Note(string kind, string text)
    {
        if (!_dry && !_counterfactual) ((JArray)_today[kind]!).Add(text);
    }

    // ---------- judging a board by fighting ----------

    private bool _dry;
    private List<GhostPool.Board> _sparring = new();
    private int _sparringDay;
    public static int SparringPartners = 3;

    /// <summary>How the current board fares against a few real same-day boards (fixed
    /// per day, fixed seeds): a win counts 1, a loss the share of their health taken.</summary>
    private double Strength()
    {
        if (_sparringDay != _day)
        {
            _sparringDay = _day;
            _sparring = Enumerable.Range(0, SparringPartners).Select(_ => (SparringPool ?? _ghosts).Pick(_day, _intuition)).ToList();
        }
        double total = 0;
        var won = 0;
        for (var i = 0; i < _sparring.Count; i++)
        {
            var result = Fight(GhostPool.Build(_repo, _sparring[i], ECombatantId.Opponent, "ghost"), _day * 1000 + i);
            total += result.Won ? 1 : result.Damage * 0.8;
            if (result.Won) won++;
        }
        _strengthWins = (won, _sparring.Count);
        return _sparring.Count == 0 ? 0 : total / _sparring.Count;
    }

    /// <summary>Strength after a hypothetical change; the run state is restored afterwards.</summary>
    private double StrengthIf(Func<bool> change)
    {
        var board = _board.Select(h => h.Clone()).ToList();
        var stash = _stash.Select(h => h.Clone()).ToList();
        var skills = _skills.Select(h => h.Clone()).ToList();
        var sockets = _sockets.Clone();
        var (gold, xp, level, health, income, prestige, regen) = (_gold, _xp, _level, _healthMax, _income, _prestige, _regen);
        var (healthToday, healthThisHour) = (_healthMaxToday, _healthMaxThisHour);
        var counters = (int[])_counters.Clone();
        var excluded = _excluded.ToList();
        var wasDry = _dry;
        _dry = true;
        double strength = double.NegativeInfinity;
        try
        {
            if (change()) strength = Strength();
        }
        finally
        {
            _dry = wasDry;
            _board.Clear();
            _board.AddRange(board);
            _stash.Clear();
            _stash.AddRange(stash);
            _skills.Clear();
            _skills.AddRange(skills);
            _sockets = sockets;
            (_gold, _xp, _level, _healthMax, _income, _prestige, _regen) = (gold, xp, level, health, income, prestige, regen);
            (_healthMaxToday, _healthMaxThisHour) = (healthToday, healthThisHour);
            counters.CopyTo(_counters, 0);
            _excluded.Clear();
            _excluded.UnionWith(excluded);
        }
        return strength;
    }

    // ---------- encounter hours ----------

    private sealed record Option(Guid Id, string Kind, RunData.Merchant? Merchant, RunData.EncounterMeta? Encounter);

    private void Encounter(List<Option>? forced = null)
    {
        var options = forced ?? OfferEncounters();
        _offeredToday.UnionWith(options.Select(o => o.Id));
        if (options.Count == 0) return;
        Option pick;
        if (Policy is not null)
        {
            // A card can be sold while choosing too, and a sold Compass deals the hour again.
            while (true)
            {
                var sellable = _board.Concat(_stash).ToList();
                var choice = Ask(new Decision("encounter", EncounterOptions(options)));
                if (choice < options.Count)
                {
                    pick = options[choice];
                    break;
                }
                _rerollEncounters = false;
                PolicySell(sellable[choice - options.Count], () => new Decision("encounter", EncounterOptions(options)));
                if (_visits.Count > 0)
                {
                    // A sold Globe's encounter takes the place of the choices (SpawnMode Replace).
                    options = new List<Option> { _visits.Dequeue() };
                    _visits.Clear();
                }
                if (_rerollEncounters)
                {
                    _rerollEncounters = false;
                    var again = forced ?? OfferEncounters();  // none of today's earlier ones (_offeredToday)
                    if (again.Count > 0) options = again;
                    _offeredToday.UnionWith(options.Select(o => o.Id));
                }
            }
        }
        else
        {
            var baseline = Strength();
            pick = options.OrderByDescending(o => EncounterGain(o, baseline)).First();
            if (Recorder is not null)
                Record(new Decision("encounter", EncounterOptions(options)),
                       options.IndexOf(pick));
        }
        Note("choices", $"{pick.Kind}:{pick.Merchant?.Name ?? pick.Encounter!.Name}");
        Dispatch(RunTrigger.EncounterSelected,
                 encounter: EncounterOf(pick.Id, pick.Encounter?.Raw, pick.Merchant is not null, pick.Encounter?.Type,
                                        pick.Merchant?.StartingTier ?? pick.Encounter?.StartingTier));
        // The expedition's ticket destroys itself when the expedition is chosen (its OnEncounterSelected
        // ability; live, gone on the next screen in 3 of 3 runs), if the trigger above has not already.
        foreach (var (ticket, expedition, _) in _data.Tickets)
            if (expedition == pick.Id && _board.Concat(_stash).FirstOrDefault(h => h.Card.Id == ticket) is { } used)
            {
                _board.Remove(used);
                _stash.Remove(used);
                Note("lost", $"{used.Card.Name}@{used.Tier}");
            }
        if (pick.Merchant is { } merchant)
        {
            if (merchant.SingleSpawn) _visitedSingle.Add(merchant.Id);
            AddXp(merchant.Experience);
            VisitMerchant(merchant);
        }
        else
        {
            var encounter = pick.Encounter!;
            if (encounter.SingleSpawn) _visitedSingle.Add(encounter.Id);
            AddXp(encounter.Experience);
            OnPage(encounter.Id, EncounterOf(encounter.Id, encounter.Raw, false, encounter.Type, encounter.StartingTier), () =>
            {
                if (encounter.Type == "Pedestal") Pedestal(encounter.Raw);
                else SelectEvent(encounter.Raw, 0);
            });
            // The Thieves Guild does not take the hour (ShouldProgressHour false): the other choices stay.
            if (encounter.Id == RunConfig.ThievesGuild && !_over) Encounter(options.Where(o => o.Id != encounter.Id).ToList());
        }
        if (!_over && _visits.Count > 0 && _visitDepth < 8)
        {
            _visitDepth++;
            try { Encounter(new List<Option> { _visits.Dequeue() }); }
            finally { _visitDepth--; }
        }
    }

    private int _visitDepth;

    /// <summary>The encounter decision as a policy sees it: the encounters, then selling any board
    /// or stash card (a sold Compass deals the hour again).</summary>
    private List<DecisionOption> EncounterOptions(List<Option> options)
        => options.Select(o => new DecisionOption(o.Kind, Encounter: o.Id))
            .Concat(_board.Concat(_stash).Select(h => new DecisionOption("sell", h.Card.Id, h.Tier, SellValue(h))))
            .ToList();

    /// <summary>One merchant, one ordinary event or pedestal, and one special: the GuidOnly
    /// encounter the server deals from its own day table (RunData.Specials). Live, 118 of 124
    /// hours had exactly that shape. Each slot rolls its tier from that slot's measured counts
    /// for the day (EncounterTiersByDay); what was offered earlier the same day (_offeredToday) and
    /// visited single-spawn cards are left out, a special named for some days only comes then, and
    /// the special comes from the server's day list as live play saw it (RunConfig.OnSpecialList),
    /// the ordinary event and merchant from the days live play offered them on (RunConfig.OnEventList,
    /// OnMerchantList).</summary>
    private List<Option> OfferEncounters()
    {
        var options = new List<Option>();
        foreach (var slot in new[] { "merchant", "event", "special" })
        {
            if (_config.HasLists)
            {
                if (Listed(slot, options) is { } listed) options.Add(listed);
                continue;
            }
            var tier = RollEncounterTier(slot);
            var pool = slot switch
            {
                // A GuidOnly merchant comes from the server's day list too (live: Pol, days 6-7).
                "merchant" => _data.Merchants.Where(m => Eligible(m.Id, m.Heroes) && _config.OnMerchantList(m.Name, _day))
                    .Concat(_config.HasSpecialList
                        ? _data.MerchantsById.Values.Where(m => !_data.Merchants.Contains(m) && Eligible(m.Id, m.Heroes)
                                                               && _config.OnSpecialList(m.Name, _day))
                        : Enumerable.Empty<RunData.Merchant>())
                    .Select(m => new Option(m.Id, "merchant", m, null)).ToList(),
                "event" => _data.Events.Concat(_data.Pedestals).Where(e => Eligible(e.Id, e.Heroes) && _config.OnEventList(e.Name, _day))
                    .Select(e => new Option(e.Id, e.Type == "Pedestal" ? "pedestal" : "event", null, e)).ToList(),
                _ => _data.Specials.Where(e => Eligible(e.Id, e.Heroes) && InDays(e.Id) && _config.OnSpecialList(e.Name, _day))
                    .Select(e => new Option(e.Id, e.Type == "Pedestal" ? "pedestal" : "event", null, e)).ToList(),
            };
            pool = pool.Where(o => options.All(p => p.Id != o.Id)).ToList();
            var tiered = pool.Where(o => (o.Merchant?.StartingTier ?? o.Encounter!.StartingTier) == tier).ToList();
            var from = tiered.Count > 0 ? tiered : pool;
            if (from.Count == 0) continue;
            if (slot == "event" && _config.HasEventShares)
            {
                // Weighted by each event's live share of its tier (RunConfig.EventShare).
                var weights = from.Select(o => _config.EventShare(o.Encounter!.Name, from.Count)).ToList();
                var roll = _rng.NextDouble() * weights.Sum();
                var k = 0;
                while (k < from.Count - 1 && (roll -= weights[k]) > 0) k++;
                options.Add(from[k]);
            }
            else options.Add(from[_rng.Next(from.Count)]);
        }
        // A ticket held on its day adds its expedition as a fourth option to the day's first encounter
        // hour. Live, 5 of 5 runs holding the Crash Site ticket on day 6 were offered the expedition there
        // (3 took it), at no later hour; no run without a ticket was ever offered one.
        if (_hour == Array.IndexOf(_config.HourPlan, "encounter") + 1)
            foreach (var (ticket, expedition, day) in _data.Tickets)
                if (day == _day && _board.Concat(_stash).Any(h => h.Card.Id == ticket)
                    && _data.EncounterRows.TryGetValue(expedition, out var row) && options.All(o => o.Id != expedition))
                    options.Add(new Option(expedition, "event", null, RunData.MetaOf(row)));
        if (_hour == Array.IndexOf(_config.HourPlan, "encounter") + 1 && _counters[12] > 0 && !_excluded.Contains(RunConfig.ThievesGuild)
            && !_offeredToday.Contains(RunConfig.ThievesGuild) && _data.EncounterRows.TryGetValue(RunConfig.ThievesGuild, out var guild))
            options.Add(new Option(RunConfig.ThievesGuild, "event", null, RunData.MetaOf(guild)));
        return options;
    }

    /// <summary>One of a place's fitted list (RunConfig.ListFor), by weight among those still eligible. New
    /// Season 20 encounters that may come today (RunConfig.NewEncounterDays) stand in the event place with
    /// RunConfig.NewEncounterWeight, which no recording gives.</summary>
    private Option? Listed(string slot, List<Option> options)
    {
        if (_config.ListFor(_day, _hour, slot) is not { } list) return null;
        Option? Make(Guid id)
            => _data.MerchantsById.TryGetValue(id, out var merchant) ? Eligible(id, merchant.Heroes) ? new Option(id, "merchant", merchant, null) : null
                : _data.EncounterRows.TryGetValue(id, out var row) && RunData.MetaOf(row) is var meta && Eligible(id, meta.Heroes)
                    ? new Option(id, meta.Type == "Pedestal" ? "pedestal" : "event", null, meta) : null;
        var from = list.Properties().Select(p => (Option: Make(Guid.Parse(p.Name)), Weight: (double)p.Value))
            .Where(o => o.Option is not null && options.All(x => x.Id != o.Option.Id)).Select(o => (Option: o.Option!, o.Weight)).ToList();
        if (slot == "event")
            foreach (var e in _data.Events.Concat(_data.Pedestals).Concat(_data.Specials))
                if (_config.NewEncounterDays.ContainsKey(e.Name) && !_config.IsInFittedLists(e.Id)
                    && _config.OnEventList(e.Name, _day) && Eligible(e.Id, e.Heroes)
                    && options.All(x => x.Id != e.Id) && from.All(x => x.Option.Id != e.Id))
                    from.Add((new Option(e.Id, e.Type == "Pedestal" ? "pedestal" : "event", null, e), _config.NewEncounterWeight));
        if (from.Count == 0) return null;
        var roll = _rng.NextDouble() * from.Sum(o => o.Weight);
        var k = 0;
        while (k < from.Count - 1 && (roll -= from[k].Weight) > 0) k++;
        return from[k].Option;
    }

    /// <summary>The draws of a run's screens and nothing else (offer-sim).</summary>
    internal void OffersOnly(int days, Action<int, int, IEnumerable<Guid>> seen)
    {
        _excluded.UnionWith(_data.ExclusionSet);
        for (_day = 1; _day <= days; _day++)
        {
            _offeredToday.Clear();
            _hour = 0;
            foreach (var hour in _config.HourPlan)
            {
                _hour++;
                if (hour == "pve") seen(_day, _hour, OfferMonsters().Select(m => m.Id));
                if (hour != "encounter") continue;
                var options = OfferEncounters();
                seen(_day, _hour, options.Select(o => o.Id));
                _offeredToday.UnionWith(options.Select(o => o.Id));
                if (options.Count == 0) continue;
                var pick = options[_rng.Next(options.Count)];
                if (pick.Merchant?.SingleSpawn ?? pick.Encounter!.SingleSpawn) _visitedSingle.Add(pick.Id);
            }
        }
    }

    /// <summary>The encounters the day's replacement set deals this hour instead of the usual ones, or null.</summary>
    private Guid[]? ReplacedHour()
        => _replacementSet is { } set && _config.ReplacementSets.TryGetValue(set, out var hours)
           && hours.TryGetValue(_hour, out var ids) ? ids : null;

    /// <summary>An hour of an expedition: its monsters are fought as a monster hour's are (in any hour:
    /// the Temple's trap rooms come in an encounter hour), its room is the hour's only encounter. The set
    /// ends after its last listed hour.</summary>
    private void Replaced(Guid[] ids)
    {
        var monsters = ids.Select(id => _data.CombatsById.GetValueOrDefault(id)).OfType<RunData.CombatEncounter>().ToList();
        if (monsters.Count > 0) PveFight(monsters);
        else
        {
            var rooms = ids.Where(_data.EncounterRows.ContainsKey).Select(id => RunData.MetaOf(_data.EncounterRows[id]))
                           .Select(e => new Option(e.Id, e.Type == "Pedestal" ? "pedestal" : "event", null, e)).ToList();
            if (rooms.Count > 0) Encounter(rooms);
        }
        if (_replacementSet is { } set && _config.ReplacementSets.TryGetValue(set, out var hours) && !hours.Keys.Any(h => h > _hour))
            _replacementSet = null;
    }

    private bool InDays(Guid id)
        => !_data.SpecialDays.TryGetValue(id, out var days) || (_day >= days.From && _day <= days.To);

    private bool Eligible(Guid id, string[] heroes)
        => (heroes.Contains(_config.Hero) || heroes.Contains("Common"))
           && !_offeredToday.Contains(id) && !_visitedSingle.Contains(id) && !_excluded.Contains(id);

    private string RollEncounterTier(string slot)
    {
        // GameData's flat table, unless live play measured this slot on this day (EncounterTiersByDay).
        var odds = _config.EncounterTiersFor(_day, slot) ?? (JObject)_data.GameMode["EncounterSpawnTierPercentages"]!;
        var roll = _rng.NextDouble() * odds.Properties().Sum(p => (double)p.Value);
        foreach (var p in odds.Properties())
        {
            roll -= (double)p.Value;
            if (roll <= 0) return p.Name;
        }
        return "Bronze";
    }

    /// <summary>Expected sparring gain of an option. Pedestals and events are tried for
    /// real (their outcome is mostly visible when choosing); a merchant's stock is not
    /// visible, so it is valued by how promising its kind of shop is for the board and
    /// how much gold there is to spend.</summary>
    private double EncounterGain(Option option, double baseline)
    {
        switch (option.Kind)
        {
            case "pedestal":
                return PedestalTarget(option.Encounter!.Raw) is null ? -1
                    : StrengthIf(() => { Pedestal(option.Encounter!.Raw); return true; }) - baseline;
            case "event":
                return StrengthIf(() => { SelectEvent(option.Encounter!.Raw, 0); return true; }) - baseline
                       + option.Encounter!.Experience * 0.005 + TicketGain(option.Encounter!.Raw);
            default:
                return EncounterValue(option) * 0.12 * Math.Min(1, _gold / 12.0);
        }
    }

    /// <summary>What the bot sees in an event that sells an expedition ticket (The Travel Agent) or is a
    /// held ticket's expedition: a ticket adds nothing to sparring strength, but live, 9 of 11 runs offered
    /// the Travel Agent went in, 15% of players' day-5 boards hold the Crash Site ticket and 0.1% on day 6
    /// (holders use it). Worth TicketVisitGain while it sells a ticket the bot wants (WantsTicket) and
    /// can afford, or is the expedition of a ticket it holds.</summary>
    private double TicketGain(JObject row)
    {
        if (Guid.TryParse((string?)row["Id"], out var self)
            && _data.Tickets.Any(t => t.Expedition == self && _board.Concat(_stash).Any(h => h.Card.Id == t.Ticket)))
            return TicketVisitGain;
        var ids = ((J.At(row, "SelectionContext", "SpawnContext", "Groups") as JArray)?.OfType<JObject>()
                      ?? Enumerable.Empty<JObject>())
            .SelectMany(g => (g["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            .SelectMany(f => (f["Ids"] as JArray)?.Select(t => (string?)t) ?? Enumerable.Empty<string?>())
            .Where(i => i is not null).Select(i => Guid.Parse(i!)).ToHashSet();
        return _data.Tickets.Any(t => ids.Contains(t.Ticket) && _data.Cards.TryGetValue(t.Ticket, out var card)
                                      && WantsTicket(card) && _data.BuyPrice(card, card.StartingTier) <= _gold)
            ? TicketVisitGain : 0;
    }

    private const double TicketVisitGain = 0.5;

    /// <summary>An expedition ticket for a day still ahead that the bot does not hold yet.</summary>
    private bool WantsTicket(RunData.CardMeta card)
        => _data.Tickets.Any(t => t.Ticket == card.Id && t.Day > _day) && _board.Concat(_stash).All(h => h.Card.Id != card.Id);

    /// <summary>A held expedition ticket whose day has not passed: kept in the stash until then.</summary>
    private bool KeptTicket(Held held) => _data.Tickets.Any(t => t.Ticket == held.Card.Id && t.Day >= _day);

    /// <summary>The bot sees what kind of encounter it is, not its exact contents.</summary>
    private double EncounterValue(Option option)
    {
        switch (option.Kind)
        {
            case "merchant":
                if (_gold < 3) return 0;
                var sampler = new SpawnQuery(_data, _intuition);
                double best = 0;
                for (var i = 0; i < 3; i++)
                    foreach (var offer in sampler.Evaluate(option.Merchant!.SpawnContext, Input()))
                        best = Math.Max(best, Score(offer.Card, offer.Tier) * (offer.Price <= _gold ? 1 : 0.3));
                return best;
            case "pedestal":
                return PedestalTarget(option.Encounter!.Raw) is { } held ? 0.15 + Score(held) * 0.6 : 0;
            default:
                return 0.12 + EventPreview(option.Encounter!.Raw);
        }
    }

    // ---------- merchants ----------

    private void VisitMerchant(RunData.Merchant merchant)
    {
        // Its auras raise the sell value of matching items while its page is open (SellValue).
        _merchantPage = merchant;
        _boughtThisVisit.Clear();
        try { OnPage(merchant.Id, EncounterOf(merchant.Id, null, true, null, merchant.StartingTier), () => Shop(merchant)); }
        finally { _merchantPage = null; _boughtThisVisit.Clear(); }
    }

    private void Shop(RunData.Merchant merchant)
    {
        var shown = new HashSet<Guid>();
        var rerolls = merchant.RerollsAllowed;
        var baseCost = merchant.RerollCost;
        var (visit, deal) = (Crn ? NextShopVisit() : 0, 0);
        var offers = Deal(merchant, shown, visit, deal);
        if (Policy is not null)
        {
            ShopByPolicy(merchant, offers, shown, visit);
            return;
        }
        while (true)
        {
            var bought = false;
            Action<Offer>? chose = Recorder is null ? null : best =>
            {
                var options = ShopOptions(Priced(offers), rerolls, RerollPrice(baseCost), out var buyable);
                Record(new Decision("shop", options), buyable.IndexOf(best));
            };
            while (BuyBest(offers, chose))
            {
                bought = true;
                if (merchant.PickOne) return;  // Farai: one free package, then the shop closes
            }
            // Purchases may acquire or upgrade a refresh discount during this visit.
            var cost = RerollPrice(baseCost);
            // Reroll when nothing was worth buying, or when rich enough to keep shopping.
            var leave = rerolls <= 0 || _gold < cost + 4 || (bought && _gold < cost + 20);
            if (Recorder is not null)
            {
                var options = ShopOptions(Priced(offers), rerolls, cost, out _);
                Record(new Decision("shop", options), leave ? options.Count - 1 : options.FindIndex(o => o.Kind == "reroll"));
            }
            if (leave) break;
            AddGold(-cost);
            baseCost += merchant.RerollIncrease;
            rerolls--;
            _today["rerolls"] = (int)_today["rerolls"]! + 1;
            offers = Deal(merchant, shown, visit, ++deal);
        }
    }

    /// <summary>The policy shops: buy an affordable offer, reroll while allowed, or leave.</summary>
    private void ShopByPolicy(RunData.Merchant merchant, List<Offer> offers, HashSet<Guid> shown, int visit = 0)
    {
        var deal = 0;
        var rerolls = merchant.RerollsAllowed;
        var baseCost = merchant.RerollCost;
        while (true)
        {
            var cost = RerollPrice(baseCost);
            var priced = Priced(offers);
            var options = ShopOptions(priced, rerolls, cost, out var buyable);
            var sellable = _board.Concat(_stash).ToList();  // the sell options, in ShopOptions' order
            _window = priced.Where(o => o.Price > _gold || !Fits(o.Card, o.Tier, o.Cells)).ToList();  // shown to the policy's observation only
            var choice = Ask(new Decision("shop", options, merchant.Id) { Refreshable = true });
            _window = null;
            if (choice == Reask) continue;  // the board was laid out anew: what fits is listed again
            switch (options[choice].Kind)
            {
                case "pass":
                    return;
                case "sell":
                {
                    PolicySell(sellable[choice - (options.Count - 1 - sellable.Count)], () =>
                    {
                        var costNow = RerollPrice(baseCost);
                        var pricedNow = Priced(offers);
                        var optsNow = ShopOptions(pricedNow, rerolls, costNow, out _);
                        _window = pricedNow.Where(o => o.Price > _gold || !Fits(o.Card, o.Tier, o.Cells)).ToList();
                        return new Decision("shop", optsNow, merchant.Id) { Refreshable = true };
                    });
                    continue;
                }
                case "reroll":
                    AddGold(-cost);
                    baseCost += merchant.RerollIncrease;
                    rerolls--;
                    _today["rerolls"] = (int)_today["rerolls"]! + 1;
                    offers = Deal(merchant, shown, visit, ++deal);
                    continue;
            }
            var offer = buyable[choice];
            offers.RemoveAt(priced.IndexOf(offer));
            if (!Acquire(offer.Card, offer.Tier, enchantment: offer.Enchantment, tiny: offer.Tiny)) continue;
            AddGold(-offer.Price);
            Note("bought", $"{offer.Card.Name}@{offer.Tier}");
            if (_lastAcquired is { } bought) { _boughtThisVisit.Add(bought); Dispatch(RunTrigger.CardPurchased, subject: bought); }
            _boughtDay.TryAdd(offer.Card.Id, _day);
            if (merchant.PickOne) return;
        }
    }

    /// <summary>A shop decision as a policy sees it: each affordable offer, reroll if allowed and
    /// affordable, leave.</summary>
    private List<DecisionOption> ShopOptions(List<Offer> offers, int rerolls, int cost, out List<Offer> buyable)
    {
        // The bot's recorded decisions keep every affordable offer (it makes room by its rule).
        buyable = offers.Where(o => o.Price <= _gold && (Policy is null || Fits(o.Card, o.Tier, o.Cells))).ToList();
        var options = buyable.Select(o => new DecisionOption("buy", o.Card.Id, o.Tier, o.Price, Enchantment: o.Enchantment)).ToList();
        if (rerolls > 0 && _gold >= cost) options.Add(new DecisionOption("reroll", Price: cost));
        // Selling is part of shopping: every board and stash card, at its sell value. The bot's
        // recorded decisions list them too (it never picks them), so imitation sees them as options.
        options.AddRange(_board.Concat(_stash).Select(h => new DecisionOption("sell", h.Card.Id, h.Tier, SellValue(h))));
        options.Add(new DecisionOption("pass"));
        return options;
    }

    /// <summary>Buys the offer that most improves the board in sparring, if any does.
    /// Real players' holding rates only shortlist (and break near-ties): an item no real
    /// board of the hero ever holds is not considered.</summary>
    private bool BuyBest(List<Offer> offers, Action<Offer>? chose = null)
    {
        var priced = Priced(offers);
        var shortlist = priced.Where(o => o.Price <= _gold).ToList();
        if (shortlist.Count == 0) return false;
        var baseline = Strength();
        var best = shortlist
            .Select(o => (Offer: o, Gain: StrengthIf(() => Acquire(o.Card, o.Tier, enchantment: o.Enchantment, tiny: o.Tiny)) - baseline
                                           + Score(o.Card, o.Tier) * PriorWeight
                                           + (_target.Contains(o.Card.Id) ? TargetBonus : 0)))
            .OrderByDescending(x => x.Gain).First();
        // Gold is worth nothing at the end of a run: the richer the bot, the less gain it asks for.
        var demanded = _gold >= best.Offer.Price + 20 ? -0.02 : _gold >= best.Offer.Price + 8 ? 0 : MinGain;
        if (best.Gain < demanded) return false;
        chose?.Invoke(best.Offer);
        if (!Acquire(best.Offer.Card, best.Offer.Tier, enchantment: best.Offer.Enchantment, tiny: best.Offer.Tiny)) return false;
        AddGold(-best.Offer.Price);
        if (_lastAcquired is { } bought) { _boughtThisVisit.Add(bought); Dispatch(RunTrigger.CardPurchased, subject: bought); }
        offers.RemoveAt(priced.IndexOf(best.Offer));
        Note("bought", $"{best.Offer.Card.Name}@{best.Offer.Tier}");
        _boughtDay.TryAdd(best.Offer.Card.Id, _day);
        return true;
    }

    /// <summary>The merchant's shelf sale (RunData.Merchant.SaleChance), applied each time it deals.</summary>
    private List<Offer> OnSale(RunData.Merchant merchant, List<Offer> offers, Random? rng = null)
    {
        rng ??= _rng;
        for (var i = 0; i < offers.Count; i++)
        {
            var price = merchant.StandingPrice(offers[i].Price);
            if (price != offers[i].Price) offers[i] = offers[i] with { Price = price };
        }
        if (offers.Count == 0 || merchant.SaleCount <= 0 || rng.NextDouble() >= merchant.SaleChance) return offers;
        foreach (var i in Enumerable.Range(0, offers.Count).OrderBy(_ => rng.Next()).Take(merchant.SaleCount).ToList())
            offers[i] = offers[i] with
            {
                Price = (int)Math.Round(offers[i].Price * merchant.SaleMultiplier, MidpointRounding.AwayFromZero),
            };
        _today["sales"] = ((int?)_today["sales"] ?? 0) + 1;
        return offers;
    }

    private const double PriorWeight = 0.05;
    private const double TargetBonus = 0.12;
    private const double MinGain = 0.03;

    /// <summary>A shelf, with TierDuplicateCardHandling at merchants: a card the player holds (below
    /// Diamond, on the board or in the stash) is offered at that held tier when the slot rolled it at
    /// that tier or above, so it can merge; held above the roll it is not dealt (Input.HeldTiers).
    /// Live, merchants did so 98 times of 98 (36 of them stash copies, 5 at a tier the day never
    /// rolls); events and level-up rewards kept their own tier 37 times of 87
    /// (a Silver Sharpening Kit offers a Silver Sharpening Stone to a player holding a Bronze one).</summary>
    private List<Offer> Stock(JObject query, HashSet<Guid> shown, bool merchant = false, SpawnQuery? spawn = null)
    {
        var input = Input();
        input.Exclude = shown;
        if (merchant)
        {
            input.MerchantShelf = true;
            input.HeldTiers = _board.Concat(_stash).Where(h => h.Tier is not ("Diamond" or "Legendary"))
                .GroupBy(h => h.Card.Id).ToDictionary(g => g.Key, g => g.Max(h => Array.IndexOf(RunData.TierOrder, h.Tier)));
        }
        var offers = (spawn ?? _spawn).Evaluate(query, input);
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            shown.Add(offer.Card.Id);
            if (!_counterfactual) _firstSeenDay.TryAdd(offer.Card.Id, _day);
            if (!merchant) continue;
            var held = _board.Concat(_stash).Where(h => h.Card.Id == offer.Card.Id && h.Tier != "Diamond" && h.Tier != "Legendary")
                             .Select(h => Array.IndexOf(RunData.TierOrder, h.Tier)).DefaultIfEmpty(-1).Max();
            // The held tier wins (live: a Bronze Concealed Dagger in hand made Aila offer a Silver roll at
            // Bronze), so the copy can merge. A card held above the slot's tier is not dealt at all
            // (Input.HeldTiers), so this only ever lowers an offer.
            if (held >= 0 && held != Array.IndexOf(RunData.TierOrder, offer.Tier) && offer.Card.HasTier(RunData.TierOrder[held]))
            {
                var tier = RunData.TierOrder[held];
                offers[i] = offer with { Tier = tier, Price = _data.BuyPrice(offer.Card, tier) };
            }
        }
        if (!_dry && !_counterfactual) _today["offersSeen"] = (int)_today["offersSeen"]! + offers.Count;
        return offers;
    }

    private SpawnQuery.Input Input() => new()
    {
        Hero = _config.Hero,
        Day = _day,
        Owned = _skills.Select(h => h.Card.Id).ToHashSet(),
        // What upgrade slots offer, and the run that card-dealing groups' prerequisites read
        // (Grandmaster: none, one or two upgrades by how many Bronze-Gold skills are held).
        OwnedCards = _skills.Concat(_board).Concat(_stash).ToList(),
        GroupAllowed = prerequisites => CardRules.Prerequisites(prerequisites, View()),
        InheritedTier = _dealerTier,
        Withheld = Withheld is null ? null : IsWithheld,
    };

    /// <summary>The tier of the event or step whose cards are being dealt (SpawnQuery.Input.InheritedTier).</summary>
    private string? _dealerTier;

    /// <summary>Runs deal with card (an event, a step) as the dealer; a row without a tier (a step's
    /// TActionGameDealCards) keeps the step's.</summary>
    private T DealingFrom<T>(JObject card, Func<T> deal)
    {
        var outer = _dealerTier;
        _dealerTier = (string?)card["StartingTier"] ?? outer;
        try { return deal(); }
        finally { _dealerTier = outer; }
    }

    // ---------- events, pedestals, level-ups ----------

    /// <summary>An event: its SelectionContext deals steps (or cards); the bot takes one;
    /// the step's OnCardSelected abilities run; a step may lead to the next encounter.</summary>
    private void RunEvent(JObject row, int depth)
    {
        // Dealt steps restart at depth 1 and can deal each other (Jules' Cafe: Nevermind deals
        // Rearrange Kitchen, which deals Nevermind), so the nesting itself is bounded as well: 4 deep once
        // a step on the chain has been chosen again, else MaxEventNesting. Gumball Machine is a 10-step
        // chain ((10) deals (9) ... (1)); live went down to (1) in 14 of 18 visits, where the old bound of
        // 4 stopped it at (6). Bex: 5 screens and the result's reward deal.
        if (depth > 4 || _eventNesting > MaxEventNesting || (_eventNesting > 4 && ChainRepeats())) return;
        _eventNesting++;
        try
        {
            EventChoice(row, depth);
        }
        finally
        {
            _eventNesting--;
        }
    }

    private int _eventNesting;

    /// <summary>Nested event choices allowed while no step repeats (GameData's longest chain: Gumball
    /// Machine, the event and 10 steps).</summary>
    private const int MaxEventNesting = 12;

    /// <summary>The steps chosen on the chain being played, outermost first.</summary>
    private readonly List<string> _stepChain = new();

    private bool ChainRepeats() => _stepChain.Distinct().Count() < _stepChain.Count;

    private void EventChoice(JObject row, int depth)
    {
        var context = row["SelectionContext"] as JObject;
        var query = J.At(context, "SpawnContext") as JObject;
        var rules = J.At(context, "Rules") as JObject;
        var free = (bool?)rules?["SelectionIsFree"] ?? false;
        if (query is null) return;

        var steps = Steps(query);
        if (steps.Count > 0)
        {
            var affordable = steps.Where(s => free || StepCost(s) <= _gold).ToList();
            if (affordable.Count == 0) return;
            var shutSteps = steps.Except(affordable).Select(s => new DecisionOption(
                "step", Encounter: Guid.TryParse((string?)s["Id"], out var shut) ? shut : null, Price: StepCost(s))).ToList();
            PlayShut = Policy is null ? null : shutSteps;
            var step = Policy is not null
                ? affordable[ChooseStep(affordable, free)]
                : affordable.Count > 1 && affordable.Any(TouchesSockets)
                    ? BySparring(affordable, free)
                    : affordable.OrderByDescending(StepValue).First();
            PlayShut = null;
            if (Policy is null && Recorder is not null)
            {
                // The dealt steps out of reach go along for offer-audit (live lists them too), not as options.
                PlayShut = shutSteps;
                Record(new Decision("event_step", affordable.Select(st => new DecisionOption(
                    "step", Encounter: Guid.TryParse((string?)st["Id"], out var sid) ? sid : null, Price: free ? 0 : StepCost(st))).ToList()),
                    affordable.IndexOf(step));
                PlayShut = null;
            }
            if (!free) AddGold(-StepCost(step));
            // A query can deal encounter cards that are not steps (llm_play fix, 2026-11-21): chests
            // and other events (Shrouded Figure's chests, Treasure Chest, Dungeon chest), pedestals
            // (Fate's Crossroads: Guardian's Gorge ...) and merchants (Ask for Help, Visit a Hero Merchant).
            switch ((string?)step["$type"])
            {
                case "TCardEncounterPedestal":
                    Note("choices", $"pedestal:{(string?)step["InternalName"]}");
                    Pedestal(step);
                    return;
                case "TCardEncounterCombat":
                    // An event that deals a fight (Mountain Pass, half its weight on days 4-7; Deadly Duel and Epic
                    // Battle, all of it; a chest's Mimic; Where am I?): fought like any monster, with its
                    // experience, gold and loot. Real runs: 1.38 such fights a run by day 10, here 0 before.
                    if (!_dry && Guid.TryParse((string?)step["Id"], out var combatId) && _data.CombatsById.TryGetValue(combatId, out var combat))
                    {
                        Note("eventFights", combat.Name);
                        PveFight(new List<RunData.CombatEncounter> { combat }, hour: false);
                    }
                    return;
                case "TCardEncounterEvent":
                    if (Guid.TryParse((string?)step["Id"], out var dealtId) && _data.MerchantsById.TryGetValue(dealtId, out var dealtMerchant))
                    {
                        Note("choices", $"merchant:{dealtMerchant.Name}");
                        VisitMerchant(dealtMerchant);
                        return;
                    }
                    Note("choices", $"event:{(string?)step["InternalName"]}");
                    _stepChain.Add((string?)step["Id"] ?? "");
                    try { SelectEvent(step, depth + 1); }
                    finally { _stepChain.RemoveAt(_stepChain.Count - 1); }
                    return;
            }
            Note("choices", $"step:{(string?)step["InternalName"]}");
            // A step's own ExperienceAwardUponSelection is not paid on top of the hour's 1
            // (live: six Gumball steps of 1 each, The Lost Crate, Tiny Furry Creature: the hour
            // still gave 1). Experience from a step's abilities is (Bex's "+1": the hour gave 2).
            _stepChain.Add((string?)step["Id"] ?? "");
            try
            {
                RunAbilities(step);
                // An expedition's step puts the day's next hours under its replacement set (RunConfig.ReplacementSets).
                if (!_dry && Guid.TryParse((string?)step["NewSetIdOnExit"], out var replacement)
                    && _config.ReplacementSets.ContainsKey(replacement))
                    _replacementSet = replacement;
                FollowUp(step, depth);
            }
            finally
            {
                _stepChain.RemoveAt(_stepChain.Count - 1);
            }
            return;
        }

        // Card offers (free picks, or a shop-like event).
        var offers = TinyDealt(row, DealingFrom(row, () => Stock(query, new HashSet<Guid>())));
        if (!free) offers = Priced(offers);
        var multiple = (bool?)rules?["CanSelectMultiple"] ?? false;
        if (Policy is not null)
        {
            TakeOffersByPolicy("event_offer", offers, free, multiple);
            FollowUp(row, depth);
            return;
        }
        // For the recorder: the offers still on the table, in the order a policy sees them.
        var left = offers.ToList();
        var tookOne = false;
        foreach (var offer in offers.OrderByDescending(o => Score(o.Card, o.Tier)).ToList())
        {
            if (!free && (offer.Price > _gold || Score(offer.Card, offer.Tier) < BuyThreshold && !WantsTicket(offer.Card))) continue;
            if (Recorder is not null)
            {
                var takeable = left.Where(o => free || o.Price <= _gold).ToList();
                Record(OfferDecision("event_offer", takeable, free), takeable.IndexOf(offer));
            }
            left.Remove(offer);
            if (!Acquire(offer.Card, offer.Tier, enchantment: offer.Enchantment, tiny: offer.Tiny)) continue;
            if (!free) AddGold(-offer.Price);
            Note("gained", $"{offer.Card.Name}@{offer.Tier}");
            tookOne = true;
            if (!multiple) break;
        }
        if (Recorder is not null && left.Count > 0 && !(tookOne && !multiple))
        {
            var takeable = left.Where(o => free || o.Price <= _gold).ToList();
            Record(OfferDecision("event_offer", takeable, free), takeable.Count);
        }
        FollowUp(row, depth);
    }

    /// <summary>The policy takes a step. On a page that buys cards (Salvage Yard) it may sell board and stash
    /// cards first: sell options after the steps, the decision asked again after each sale.</summary>
    private int ChooseStep(List<JObject> steps, bool free)
    {
        while (true)
        {
            var sellable = SellsHere ? _board.Concat(_stash).ToList() : new List<Held>();
            var choice = Ask(new Decision("event_step", steps.Select(s => new DecisionOption(
                    "step", Encounter: Guid.TryParse((string?)s["Id"], out var id) ? id : null, Price: free ? 0 : StepCost(s)))
                .Concat(sellable.Select(h => new DecisionOption("sell", h.Card.Id, h.Tier, SellValue(h)))).ToList()));
            if (choice < steps.Count) return choice;
            PolicySell(sellable[choice - steps.Count], () =>
            {
                var sellableNow = SellsHere ? _board.Concat(_stash).ToList() : new List<Held>();
                return new Decision("event_step", steps.Select(s => new DecisionOption(
                        "step", Encounter: Guid.TryParse((string?)s["Id"], out var id) ? id : null, Price: free ? 0 : StepCost(s)))
                    .Concat(sellableNow.Select(h => new DecisionOption("sell", h.Card.Id, h.Tier, SellValue(h)))).ToList());
            });
        }
    }

    private static Decision OfferDecision(string kind, List<Offer> takeable, bool free)
        => new(kind, takeable.Select(o => new DecisionOption("take", o.Card.Id, o.Tier, free ? 0 : o.Price, Enchantment: o.Enchantment))
                             .Append(new DecisionOption("pass")).ToList());

    /// <summary>The policy takes cards from an offer (an event's free picks, loot), or passes.</summary>
    private void TakeOffersByPolicy(string kind, List<Offer> offers, bool free, bool multiple)
    {
        // --withhold: a fixed drop (a monster's loot) of a withheld card is not offered.
        var left = offers.Where(o => !IsWithheld(o.Card.Id)).ToList();
        while (left.Count > 0)
        {
            var takeable = left.Where(o => (free || o.Price <= _gold) && Fits(o.Card, o.Tier, o.Cells)).ToList();
            var decision = OfferDecision(kind, takeable, free) with { Refreshable = true };
            PlayShut = left.Except(takeable).Select(o => new DecisionOption("take", o.Card.Id, o.Tier, o.Price, Enchantment: o.Enchantment)).ToList();
            var choice = Ask(decision);
            PlayShut = null;
            if (choice == Reask) continue;
            if (decision.Options[choice].Kind == "pass") return;
            var offer = takeable[choice];
            left.Remove(offer);
            if (!Acquire(offer.Card, offer.Tier, enchantment: offer.Enchantment, tiny: offer.Tiny)) continue;
            if (!free) AddGold(-offer.Price);
            Note("gained", $"{offer.Card.Name}@{offer.Tier}");
            if (!multiple) return;
        }
    }

    private void FollowUp(JObject row, int depth)
    {
        if (Guid.TryParse((string?)row["NextEncounterOnSelection"], out var next)
            && _data.EncounterRows.TryGetValue(next, out var nextRow))
        {
            if ((string?)nextRow["$type"] == "TCardEncounterPedestal") Pedestal(nextRow);
            else RunEvent(nextRow, depth + 1);
        }
    }

    /// <summary>Step cards a query deals, honouring group prerequisites and the limit.</summary>
    private List<JObject> Steps(JObject query)
    {
        var limit = query["Limit"] is JObject l && (string?)l["$type"] == "TFixedValue"
            ? (int)Math.Round((double)l["Value"]!) : 3;
        var steps = new List<JObject>();
        var groups = (query["Groups"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
        // A query that draws its groups at random takes them in a weighted random order (RandomWeight),
        // not the first ones: Crash Site Expedition shows 3 of its 5 rooms (live, 4 runs: Med-Bay, Zoology,
        // Tactical twice; Zoology, Astrometrics, Med-Bay; Med-Bay, Astrometrics, Tactical), where taking
        // them in order always showed Tactical, Zoology, Engineering. Groups whose prerequisites fail are
        // skipped below, so the first ones drawn among the eligible keep their weights.
        if ((string?)query["SelectionMethod"] == "Random") groups = RandomOrder(groups);
        // Ask for Help deals other heroes' merchants (its query says IgnoreHero); read for the dealt
        // events and pedestals only, so the steps are dealt as before.
        var ignoreHero = ((query["Behaviors"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            .Any(b => (string?)b["$type"] == "TSpawnBehaviorIgnoreHero" && ((bool?)b["IgnoreHero"] ?? false));
        foreach (var group in groups)
        {
            if (!CardRules.Prerequisites(group["Prerequisites"], View())) continue;
            foreach (var filter in (group["Filters"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                if ((string?)filter["$type"] != "TSpawnFilterIdList") continue;
                var ids = ((JArray?)filter["Ids"])?.Select(t => (string)t!).ToList() ?? new();
                var candidates = ids.Select(i => Guid.TryParse(i, out var g) && _data.EncounterRows.TryGetValue(g, out var r) ? r : null)
                                    .Where(r => r is not null && DealtEncounter(r) && (ignoreHero && (string?)r["$type"] != "TCardEncounterStep" || StepForHero(r)))
                                    .Cast<JObject>().ToList();
                if (candidates.Count == 0) continue;
                // A random group shows one of its steps; a sequential one shows them in order.
                if ((string?)group["SelectionMethod"] == "Random") steps.Add(candidates[_rng.Next(candidates.Count)]);
                else steps.AddRange(candidates);
            }
            if (steps.Count >= limit) break;
        }
        return steps.Take(limit).ToList();
    }

    /// <summary>The encounter cards a query can deal as the choices of an event screen: steps, and
    /// (llm_play fix, 2026-11-21) events (chests, merchants) and pedestals. Before, only steps were
    /// taken, so a step that dealt chests or pedestals offered nothing.</summary>
    private static bool DealtEncounter(JObject row)
        => (string?)row["$type"] is "TCardEncounterStep" or "TCardEncounterEvent" or "TCardEncounterPedestal" or "TCardEncounterCombat";

    /// <summary>An event card is chosen (an hour's event, a level-up reward, a dealt chest): its own
    /// OnCardSelected abilities run (Pip's +2 Gold, Borrow's -1 Income +9 Gold, Candy Stash's three
    /// Chocolate Bars, Snack Time's Max Health), then its SelectionContext is played. llm_play fix,
    /// 2026-11-21: before, only the SelectionContext ran (27 events' rewards were never given). Abilities
    /// first: OnCardSelected fires when the card is picked, before its screen opens.</summary>
    private void SelectEvent(JObject row, int depth)
    {
        RunAbilities(row);
        RunEvent(row, depth);
    }

    /// <summary>Groups in a weighted random order (RandomWeight, 1 when absent; all-zero weights draw evenly).</summary>
    private List<JObject> RandomOrder(List<JObject> groups)
    {
        var left = groups.ToList();
        var order = new List<JObject>();
        while (left.Count > 0)
        {
            var weights = left.Select(g => Math.Max(0, (double?)g["RandomWeight"] ?? 1)).ToList();
            if (weights.Sum() <= 0) weights = left.Select(_ => 1.0).ToList();
            var roll = _rng.NextDouble() * weights.Sum();
            var k = 0;
            while (k < left.Count - 1 && (roll -= weights[k]) > 0) k++;
            order.Add(left[k]);
            left.RemoveAt(k);
        }
        return order;
    }

    /// <summary>A step marked for other heroes is not offered (A Strange Mushroom: Brew a Potion only
    /// for Mak, Share It With a Friend for Vanessa, Dooley and Karnok). Live, 119 of 119 hero-marked
    /// steps offered were the run's hero's; Common or unmarked steps are for everyone.</summary>
    private bool StepForHero(JObject step)
    {
        var heroes = (step["Heroes"] as JArray)?.Select(t => (string?)t).ToList();
        return heroes is null || heroes.Count == 0 || heroes.Contains("Common") || heroes.Contains(_config.Hero);
    }

    private int StepCost(JObject step) => (int?)J.At(step, "Attributes", "BuyPrice") ?? 0;

    private double EventPreview(JObject row)
    {
        var query = J.At(row, "SelectionContext", "SpawnContext") as JObject;
        if (query is null) return 0;
        var steps = Steps(query);
        return steps.Count == 0 ? 0.3 : steps.Max(StepValue);
    }

    /// <summary>A rough value of a step's effects in "card score" units (a card held by
    /// every real board is 1), so events compete with shops on one scale.</summary>
    private double StepValue(JObject step)
    {
        double value = -StepCost(step) * 0.03;  // a step's own experience award is not paid (see RunEvent)
        foreach (var ability in Abilities(step))
        {
            var action = ability["Action"] as JObject;
            switch ((string?)action?["$type"])
            {
                case "TActionPlayerModifyAttribute":
                    var amount = Amount(action["Value"], null)
                                 * ((string?)action["Operation"] == "Subtract" ? -1 : 1);
                    value += (string?)action["AttributeType"] switch
                    {
                        "Gold" => amount * 0.03,
                        "Experience" => amount * 0.04,
                        "Income" => amount * 0.03 * Math.Max(1, 10 - _day),
                        "HealthMax" => amount * 0.0008,
                        "HealthRegen" => amount * 0.02,
                        "Prestige" => amount * 0.08,
                        _ => 0,
                    };
                    break;
                case "TActionPlayerRegenApply":
                    value += ((int?)J.At(step, "Attributes", "RegenApplyAmount") ?? 0) * 0.02;
                    break;
                case "TActionGameSpawnCards" or "TActionCardTransform":
                    value += 0.35;
                    break;
                case "TActionCardUpgrade":
                    value += Targets(action, preview: true).Select(Score).DefaultIfEmpty(0).Max() * 0.7;
                    break;
                case "TActionCardEnchant" or "TActionCardEnchantRandom":
                    value += Targets(action, preview: true).Select(Score).DefaultIfEmpty(0).Max() * 0.4;
                    break;
                case "TActionCardModifyAttribute":
                    value += Targets(action, preview: true).Any() ? 0.2 : 0;
                    break;
                case "TActionGameDealCards":
                    value += 0.3;
                    break;
            }
        }
        return value;
    }

    private static IEnumerable<JObject> Abilities(JObject card)
        => (card["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>()
               .Where(a => (string?)J.At(a, "Trigger", "$type") == "TTriggerOnCardSelected")
           ?? Enumerable.Empty<JObject>();

    private void RunAbilities(JObject step)
        => DealingFrom(step, () =>
        {
            // The step's dealt choice is played at once (RunEvent inside the deal), so it goes after the
            // step's other effects: live, Bex's bet (listed after the deal) was on from the next screen.
            // Each ability's own prerequisites hold as it comes up (Burn it Down only with 3 Burn items; the
            // Cult's two versions by day); before Season 20's port they were not read.
            var outerSelf = _pageSelf;
            _pageSelf = SelfOf(step);
            try
            {
                var abilities = Abilities(step).Where(a => a["Action"] is JObject).ToList();
                static bool Deals(JObject a) => (string?)J.At(a, "Action", "$type") == "TActionGameDealCards";
                foreach (var ability in abilities.Where(a => !Deals(a)).Concat(abilities.Where(Deals)))
                {
                    if (!CardRules.Prerequisites(ability["Prerequisites"], View())) continue;
                    var action = (JObject)ability["Action"]!;
                    // Regeneration by the step's own RegenApplyAmount (Found a Healing Spring: 10).
                    if ((string?)action["$type"] == "TActionPlayerRegenApply")
                        _regen += (int?)J.At(step, "Attributes", "RegenApplyAmount") ?? 0;
                    else
                        RunAction(action);
                }
            }
            finally { _pageSelf = outerSelf; }
            return true;
        });

    private void RunAction(JObject action)
    {
        switch ((string?)action["$type"])
        {
            case "TActionAnd":
                foreach (var inner in (action["Actions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                    RunAction(inner);
                break;
            case "TActionPlayerModifyAttribute":
                var amount = Amount(action["Value"], _rng);
                if ((string?)action["Operation"] == "Subtract") amount = -amount;
                switch ((string?)action["AttributeType"])
                {
                    case "Gold": AddGold(amount); break;
                    case "Experience": AddXp(amount); break;
                    case "Income": _income += amount; break;
                    case "HealthMax":
                        // Relax (Jules' Cafe): 10% of Max Health "for the rest of the day".
                        switch (Held.LastingOf(action))
                        {
                            case Lasting.Day: _healthMaxToday += amount; break;
                            case Lasting.Hour: _healthMaxThisHour += amount; break;
                            default: _healthMax = Math.Max(1, _healthMax + amount); break;
                        }
                        break;
                    case "HealthRegen": _regen = Math.Max(0, _regen + amount); break;
                    case "Prestige": _prestige = Math.Min(_data.PrestigeInitial, _prestige + amount); break;
                    default:
                        if (!ModifyCounter((string?)action["AttributeType"] ?? "", amount))
                            CardRules.Count("player:" + (string?)action["AttributeType"]);
                        break;
                }
                break;
            case "TActionGameSpawnCards" or "TActionCardTransform":
                if (action["SpawnContext"] is not JObject spawn) break;
                if (SocketEffectIds(spawn).Count > 0)
                {
                    if ((string?)action["$type"] == "TActionCardTransform") TransformSocketEffects(action, spawn);
                    else SpawnSocketEffects(spawn);
                    break;
                }
                if ((string?)action["$type"] == "TActionCardTransform")
                {
                    TransformHeld(action, spawn);
                    break;
                }
                foreach (var offer in Stock(spawn, new HashSet<Guid>()))
                    if (Acquire(offer.Card, offer.Tier, enchantment: offer.Enchantment, merge: false, tiny: ((int?)J.At(action, "Attributes", "Tiny", "Value") ?? 0) > 0))
                        Note("gained", $"{offer.Card.Name}@{offer.Tier}");
                break;
            case "TActionCardDestroy":
                // You Awaken Later: an uncharged Depleted Device goes. DestroyImmunity is the fight's.
                foreach (var held in Targets(action, preview: false))
                {
                    _board.Remove(held);
                    _stash.Remove(held);
                    Note("lost", $"{held.Card.Name}@{held.Tier}");
                }
                break;
            case "TActionExitReplacementSet":
                if (!_dry) _replacementSet = null;
                break;
            case "TActionGameAddToExclusionSet" or "TActionGameRemoveFromExclusionSet":
                Exclusion(action);
                break;
            case "TActionCardAddTagsList" or "TActionCardAddTagsRandom":
                // Vehicle Training: your leftmost item gains the Vehicle type; Photo Booth: a random one.
                var tags = ((action["Tags"] as JArray) ?? new JArray()).Select(t => Enum.TryParse<ECardTag>((string?)t, out var tag) ? tag : (ECardTag?)null)
                    .OfType<ECardTag>().ToList();
                foreach (var held in Targets(action, preview: false))
                    held.Tags.UnionWith((string?)action["$type"] == "TActionCardAddTagsList" ? tags
                        : tags.Where(t => !held.Tags.Contains(t) && !held.Card.Tags.Contains(t.ToString()))
                              .OrderBy(_ => _rng.Next()).Take(Math.Max(1, CardRules.Value(action["Value"], _rng))));
                break;
            case "TActionCardUpgrade":
                foreach (var held in Targets(action, preview: false))
                {
                    var target = (string?)action["UpgradeToTier"];
                    Upgrade(held, target);
                }
                break;
            case "TActionCardEnchant":
                var enchantment = (string?)action["Enchantment"];
                foreach (var held in Targets(action, preview: false))
                    if (enchantment is not null && held.Card.Enchantments.Contains(enchantment))
                        held.Enchant(enchantment, Held.LastingOf(action));
                break;
            case "TActionCardEnchantRandom":
                var options = (action["Enchantments"] as JArray)?.OfType<JObject>()
                    .Select(e => ((string)e["Enchantment"]!, (double?)e["Weight"] ?? 1)).ToList() ?? new();
                foreach (var held in Targets(action, preview: false))
                {
                    var fitting = options.Where(o => held.Card.Enchantments.Contains(o.Item1)).ToList();
                    if (fitting.Count == 0) continue;
                    var roll = _rng.NextDouble() * fitting.Sum(o => o.Item2);
                    foreach (var (name, weight) in fitting)
                    {
                        roll -= weight;
                        if (roll > 0) continue;
                        held.Enchant(name, Held.LastingOf(action));
                        break;
                    }
                }
                break;
            case "TActionCardModifyAttribute":
                if (!Enum.TryParse<ECardAttributeType>((string?)action["AttributeType"], out var type)) break;
                var delta = Amount(action["Value"], _rng);
                if ((string?)action["Operation"] == "Subtract") delta = -delta;
                var multiplies = (string?)action["Operation"] == "Multiply";
                // Strong Brew (+25 Damage) and Rejuvenating Blend (+50 Heal) last the rest of the day.
                foreach (var held in Targets(action, preview: false))
                    held.Add(type, !multiplies ? delta
                        : (int)((CardRules.Attribute(held.Card, held.Tier, type.ToString()) + held.Gain(type)) * ((double?)J.At(action, "Value", "Value") ?? 1))
                          - CardRules.Attribute(held.Card, held.Tier, type.ToString()) - held.Gain(type), Held.LastingOf(action));
                break;
            case "TActionGameDealCards":
                // The action's own SelectionContextRules say whether the dealt cards can all be taken
                // (CanSelectMultiple: 52 of the 142 card deals). Live, players took 3 of 3 (Make a Wish 2
                // Day 2, Jungle Ruins' Grab the Loot) and 2 of 3 from those, and never two different
                // cards from the others (114 single takes). Dealt steps choose one either way (EventChoice).
                if (action["SpawnContext"] is JObject deal)
                    RunEvent(new JObject { ["SelectionContext"] = new JObject { ["SpawnContext"] = deal,
                        // SelectionIsFree too: [Piano] Learn a Note Skill and [Likit] Test New Treats sell their
                        // cards (the level-up Learn a Note Skill gives them); every other deal is free.
                        ["Rules"] = new JObject { ["SelectionIsFree"] = (bool?)J.At(action, "SelectionContextRules", "SelectionIsFree") ?? true,
                            ["CanSelectMultiple"] = (bool?)J.At(action, "SelectionContextRules", "CanSelectMultiple") ?? false } } }, 1);
                break;
            default:
                CardRules.Count("action:" + (string?)action["$type"]);
                break;
        }
    }

    /// <summary>Cards an action reaches on the player's side. Section targets take every
    /// match; X-most and random targets take one (the bot's best for upgrades/enchants).</summary>
    private List<Held> Targets(JObject action, bool preview)
    {
        var target = action["Target"] as JObject;
        if (target is null) return new();
        var section = (string?)target["TargetSection"] ?? "";
        // The encounter card itself (Salvage Yard's and a package deal's Custom_0).
        if ((string?)target["$type"] == "TTargetCardSelf") return _pageSelf is { } self ? new() { self } : new();
        if (section.Contains("Opponent") || section.Contains("Socket") || section == "SelectionSet") return new();
        // Shipped TargetSystem.GetPlayerBoard: SelfBoard is hand, stash and skills.
        var pool = section.Contains("Skills") ? _skills : section.Contains("Board") ? _board.Concat(_stash).Concat(_skills) : section.Contains("HandAndStash") ? _board.Concat(_stash)
            : section.Contains("Stash") ? _stash : _board;
        var matches = pool.Where(h => CardRules.Matches(target["Conditions"], h)).ToList();
        var count = Math.Max(1, CardRules.Value(action["TargetCount"], null));
        return (string?)target["$type"] switch
        {
            "TTargetCardSection" => matches,
            "TTargetCardRandom" => preview ? matches.OrderByDescending(Score).Take(count).ToList()
                                           : matches.OrderBy(_ => _rng.Next()).Take(count).ToList(),
            _ => !preview && PolicyTargets && Policy is not null ? PickTargets(() => pool.Where(h => CardRules.Matches(target["Conditions"], h)).ToList(), count)
                                                                 : matches.OrderByDescending(Score).Take(count).ToList(),
        };
    }

    private void Upgrade(Held held, string? toTier = null)
    {
        var next = toTier ?? (Array.IndexOf(RunData.TierOrder, held.Tier) + 1 < RunData.TierOrder.Length
            ? RunData.TierOrder[Array.IndexOf(RunData.TierOrder, held.Tier) + 1] : null);
        if (next is not null && held.Card.HasTier(next))
        {
            Note("gained", $"upgrade {held.Card.Name} {held.Tier}->{next}");
            held.Tier = next;
            Dispatch(RunTrigger.CardUpgraded, subject: held);
        }
    }

    private Held? PedestalTarget(JObject row) => PedestalEligible(row).OrderByDescending(Score).FirstOrDefault();

    private List<Held> PedestalEligible(JObject row)
    {
        var behavior = row["Behavior"] as JObject;
        return _board.Where(h => CardRules.Matches(row["SelectionCriteria"], h)).Where(h =>
            (string?)behavior?["$type"] switch
            {
                "TPedestalBehaviorUpgrade" => (string?)behavior["TargetTier"] is { } t ? h.Card.HasTier(t)
                    : Array.IndexOf(RunData.TierOrder, h.Tier) + 1 < RunData.TierOrder.Length
                      && h.Card.HasTier(RunData.TierOrder[Array.IndexOf(RunData.TierOrder, h.Tier) + 1]),
                "TPedestalBehaviorEnchantRandom" => PedestalEnchantments(behavior).Any(e => h.Card.Enchantments.Contains(e.Name)),
                "TPedestalBehaviorEnchant" => h.Card.Enchantments.Contains((string?)behavior["Enchantment"] ?? ""),
                _ => false,
            }).ToList();
    }

    private static List<(string Name, double Weight)> PedestalEnchantments(JObject? behavior)
        => ((behavior?["Enchantments"] as JArray) ?? new JArray()).OfType<JObject>()
            .Select(e => ((string)e["Enchantment"]!, (double?)e["Weight"] ?? 1)).ToList();

    private void Pedestal(JObject row)
    {
        var held = PolicyTargets && Policy is not null ? PickTargets(() => PedestalEligible(row), 1).FirstOrDefault() : PedestalTarget(row);
        if (held is null) return;
        var behavior = (JObject)row["Behavior"]!;
        if ((string?)behavior["$type"] == "TPedestalBehaviorUpgrade") Upgrade(held, (string?)behavior["TargetTier"]);
        else if ((string?)behavior["$type"] == "TPedestalBehaviorEnchantRandom")
        {
            // The Artist: one of its weighted enchantments that the item takes.
            var fitting = PedestalEnchantments(behavior).Where(e => held.Card.Enchantments.Contains(e.Name)).ToList();
            var roll = _rng.NextDouble() * fitting.Sum(e => e.Weight);
            var k = 0;
            while (k < fitting.Count - 1 && (roll -= fitting[k].Weight) > 0) k++;
            held.Enchant(fitting[k].Name);
            Note("gained", $"enchant {held.Card.Name} {held.Enchantment}");
        }
        else
        {
            held.Enchant((string?)behavior["Enchantment"]);  // for good, over a day's one (Mystery Flavor)
            Note("gained", $"enchant {held.Card.Name} {held.Enchantment}");
        }
    }

    /// <summary>Level-up: the server deals "(Level Up)" encounters; tiers follow the day's odds.</summary>
    private void LevelUp(int level)
    {
        _today["levelUps"] = (int)_today["levelUps"]! + 1;
        if (!_dry) ((JArray)(_today["levelUpHours"] ??= new JArray())).Add(_hour);
        var offered = LevelUpOffers(level);
        if (offered.Count == 0) return;
        JObject pick;
        if (Policy is not null)
            pick = offered[Ask(new Decision("levelup", offered.Select(row => new DecisionOption(
                "levelup", Encounter: Guid.TryParse((string?)row["Id"], out var id) ? id : null)).ToList()))];
        else
        {
            var baseline = Strength();
            pick = offered.OrderByDescending(row => IsPedestal(row) && PedestalTarget(row) is null
                ? -1
                : StrengthIf(() => { TakeLevelUp(row); return true; }) - baseline).First();
            if (Recorder is not null)
                Record(new Decision("levelup", offered.Select(row => new DecisionOption(
                    "levelup", Encounter: Guid.TryParse((string?)row["Id"], out var lid) ? lid : null)).ToList()),
                    offered.IndexOf(pick));
        }
        Note("choices", $"levelup:{(string?)pick["InternalName"]}");
        TakeLevelUp(pick);
    }

    /// <summary>The level-up choices: GameData level_ups[level].Rewards, a query whose groups each
    /// name one encounter and carry prerequisites (hero, cards on the board). Sequential queries
    /// take the groups in order; at most Limit choices (live level 1: Shiny! and Pip).</summary>
    private List<JObject> LevelUpOffers(int level)
    {
        if (!_data.LevelUpRewards.TryGetValue(level, out var query)) return new();
        var limit = (int?)J.At(query, "Limit", "Value") ?? 3;
        var groups = ((query["Groups"] as JArray) ?? new JArray()).OfType<JObject>()
            .Where(g => CardRules.Prerequisites(g["Prerequisites"], View())).ToList();
        if ((string?)query["SelectionMethod"] == "Random")
            groups = groups.OrderBy(g => -Math.Log(1 - _rng.NextDouble()) / Math.Max(1, (int?)g["RandomWeight"] ?? 1)).ToList();
        var offers = new List<JObject>();
        foreach (var group in groups)
        {
            // A group can name many encounters for every hero and deal several of them (live
            // level 2: Bronze item, Bronze Loot, then two of the group's Vanessa encounters, its
            // Limit 3 cut to the query's 4). Only the hero's own and Common ones are dealt.
            var rows = ((group["Filters"] as JArray) ?? new JArray()).OfType<JObject>()
                .SelectMany(f => ((f["Ids"] as JArray) ?? new JArray()).Select(x => Guid.Parse((string)x!)))
                .Where(id => _data.EncounterRows.ContainsKey(id)).Select(id => _data.EncounterRows[id])
                .Where(row => ((row["Heroes"] as JArray) ?? new JArray()).Select(h => (string?)h)
                    .Any(h => h == _config.Hero || h == "Common"))
                .Where(row => offers.All(o => !ReferenceEquals(o, row)))
                .OrderBy(_ => _rng.Next()).ToList();
            var take = Math.Min((int?)J.At(group, "Limit", "Value") ?? int.MaxValue, limit - offers.Count);
            offers.AddRange(rows.Take(take));
            if (offers.Count >= limit) break;
        }
        return offers;
    }

    private static bool IsPedestal(JObject row) => (string?)row["$type"] == "TCardEncounterPedestal";

    private void TakeLevelUp(JObject row)
    {
        switch ((string?)row["$type"])
        {
            case "TCardEncounterPedestal":
                Pedestal(row);
                break;
            case "TCardEncounterStep":
                RunAbilities(row);
                FollowUp(row, 0);
                break;
            default:
                SelectEvent(row, 0);
                break;
        }
    }

    private int PlayerAttribute(string name) => name switch
    {
        "Gold" => _gold,
        "Level" => _level,
        "Income" => _income,
        "HealthMax" => HealthMaxNow,
        "HealthRegen" => _regen,
        "Prestige" => _prestige,
        "Experience" => _xp,
        _ => Counter(name),
    };

    /// <summary>An encounter action's amount: CardRules.Value, plus counts of the cards held
    /// (TReferenceValueCardCount), which it would read as 0. Live these pay real gold: Forged
    /// Fortune (Level Up) 1 per Weapon or Tool, Old Memories (Level Up) 1 per Friend or Relic,
    /// Landlord 5 per Property, all counting the stash too.</summary>
    private int Amount(JToken? value, Random? rng)
    {
        if (value is not JObject v) return CardRules.Value(value, rng, PlayerAttribute);
        var cards = (string?)v["$type"] is "TReferenceValueCardCount" or "TReferenceValueCardAttribute"
            or "TReferenceValueCardAttributeAggregate" or "TReferenceValueCardTagCount";
        // A player attribute times a plain number is CardRules' as before.
        return cards || (string?)J.At(v, "Modifier", "Value", "$type") is not (null or "TFixedValue")
            ? (int)Number(v, rng) : CardRules.Value(value, rng, PlayerAttribute);
    }

    /// <summary>A value read off held cards, the encounter's own counters or the player, its modifier applied as
    /// the shipped TValueModifier does (Multiply rounds only where ShouldRound says so; the modifier's own
    /// value can be another reference: 1% of Max Health for each of Ancient Locket's fights).</summary>
    private double Number(JToken? value, Random? rng)
    {
        if (value is not JObject v) return 0;
        var target = v["Target"] as JObject;
        double number;
        switch ((string?)v["$type"])
        {
            case "TReferenceValueCardCount":
                number = Targets(v, preview: true).Count;
                break;
            case "TReferenceValueCardAttribute":
                number = Enum.TryParse<ECardAttributeType>((string?)v["AttributeType"], out var one)
                         && (string?)target?["$type"] == "TTargetCardSelf" && _pageSelf is { } self ? self.Gain(one) : 0;
                break;
            case "TReferenceValueCardAttributeAggregate":
                number = Enum.TryParse<ECardAttributeType>((string?)v["AttributeType"], out var each)
                    ? Targets(v, preview: true).Sum(h => each == ECardAttributeType.SellPrice ? SellValue(h)
                        : CardRules.Attribute(h.Card, h.Tier, each.ToString()) + h.Gain(each)) : 0;
                break;
            case "TReferenceValueCardTagCount":
                number = Targets(v, preview: true).SelectMany(h => h.Card.Tags.Concat(h.Tags.Select(t => t.ToString()))).Distinct().Count();
                break;
            case "TReferenceValuePlayerAttribute" or "TReferenceValuePlayerAttributeUnscaled":
                number = PlayerAttribute((string?)v["AttributeType"] ?? "");
                break;
            default:
                return (string?)v["$type"] == "TFixedValue" ? (double)v["Value"]! : CardRules.Value(v, rng, PlayerAttribute);
        }
        if (v["Modifier"] is not JObject modifier) return number;
        var by = Number(modifier["Value"], rng);
        double Rounded(double x) => (bool?)modifier["ShouldRound"] != true ? x : x is > 0 and < 1 ? 1 : Math.Round(x, MidpointRounding.AwayFromZero);
        return (string?)modifier["ModifyMode"] switch
        {
            "Add" => number + by,
            "Subtract" => number - by,
            "Multiply" => Rounded(number * by),
            "Divide" => by == 0 ? number : Rounded(number / by),
            _ => number,
        };
    }

    private RunView View() => new(_day, _config.Hero, _level, _board, _skills, _sockets) { Stash = _stash, Player = PlayerAttribute, Self = _pageSelf };

    // ---------- board-socket effects ----------

    /// <summary>The hero's own OnRunStarted effect (RunConfig.StartingEffects): Jules' first Cooler
    /// or Stove, The Dragons' first Note.</summary>
    private void StartingSocketEffects()
    {
        if (!_config.StartingEffects.TryGetValue(_config.Hero, out var id)
            || !_data.PlayerEffects.TryGetValue(id, out var effect)) return;
        foreach (var ability in (effect["Abilities"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>()
                                ?? Enumerable.Empty<JObject>())
            if ((string?)J.At(ability, "Trigger", "$type") == "TTriggerOnRunStarted" && ability["Action"] is JObject action)
                RunAction(action);
    }

    private static IEnumerable<string> IdList(JObject group)
        => ((group["Filters"] as JArray) ?? new JArray()).OfType<JObject>()
            .Where(f => (string?)f["$type"] == "TSpawnFilterIdList")
            .SelectMany(f => ((f["Ids"] as JArray) ?? new JArray()).Select(x => (string)x!));

    /// <summary>Socket effects a spawn query names by id.</summary>
    private List<Guid> SocketEffectIds(JObject spawn)
        => ((spawn["Groups"] as JArray) ?? new JArray()).OfType<JObject>().SelectMany(IdList)
            .Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(_data.SocketEffects.ContainsKey).ToList();

    /// <summary>A query naming socket effects ([EncounterStep] Add Cooler, [Piano] Add A Note, the
    /// run's first effect, a Note item sold): each group deals one of its ids, up to the query's
    /// Limit, at the effect's starting tier (live: Cooler and Stove Diamond, Notes Gold), placed as
    /// SocketBoard says.</summary>
    private void SpawnSocketEffects(JObject spawn)
    {
        var avoid = ((spawn["Behaviors"] as JArray) ?? new JArray()).OfType<JObject>()
            .Any(b => (string?)b["$type"] == "TSpawnBehaviorAvoidAdjacentSocketEffect");
        var limit = (int?)J.At(spawn, "Limit", "Value") ?? 1;
        var placed = 0;
        // Get a Tune-Up: a random one of the Notes whose skill is known and that still fits. A query that takes
        // its groups one after another comes round again while it is short (Add 2 Coolers: one group, two).
        var groups = ((spawn["Groups"] as JArray) ?? new JArray()).OfType<JObject>()
            .Where(g => CardRules.Prerequisites(g["Prerequisites"], View())).ToList();
        if ((string?)spawn["SelectionMethod"] == "Random") groups = RandomOrder(groups);
        else if (groups.Count > 0) groups = Enumerable.Range(0, limit).SelectMany(_ => groups).ToList();
        foreach (var group in groups)
        {
            if (placed >= limit) break;
            var ids = IdList(group).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty)
                .Where(_data.SocketEffects.ContainsKey).ToList();
            if (ids.Count == 0) continue;
            var card = _data.SocketEffects[ids[_rng.Next(ids.Count)]];
            var socket = _sockets.Add(card, card.StartingTier, _data.MusicNotes.TryGetValue(card.Id, out var n) ? n : null,
                                      avoid, _level, _rng);
            if (socket is null) continue;
            placed++;
            Note("gained", $"socket {SocketBoard.Short(card.Name)}@{socket}");
        }
    }

    /// <summary>A transform of the player's socket effects (Jules' Cafe, Rearrange Kitchen: "Stoves to
    /// Coolers"): every effect the target names becomes the query's effect on the same socket (live
    /// 005809 day 8: the Stove on socket 7 became a Cooler there).</summary>
    private void TransformSocketEffects(JObject action, JObject spawn)
    {
        var target = action["Target"] as JObject;
        if (!((string?)target?["TargetSection"] ?? "").Contains("SocketEffects")) return;
        var into = SocketEffectIds(spawn);
        foreach (var (socket, effect) in _sockets.All.ToList())
        {
            if (!CardRules.Matches(target!["Conditions"], new Held { Card = effect.Card, Tier = effect.Tier })) continue;
            var card = _data.SocketEffects[into[_rng.Next(into.Count)]];
            _sockets.Sockets[socket] = new SocketBoard.Effect(card, card.StartingTier,
                _data.MusicNotes.TryGetValue(card.Id, out var n) ? n : null);
            Note("gained", $"socket {SocketBoard.Short(effect.Card.Name)}@{socket}->{SocketBoard.Short(card.Name)}");
        }
    }

    /// <summary>Whether a step adds or changes a socket effect (Chef Brolin's Add Cooler / Add Stove,
    /// the Piano's notes, Rearrange Kitchen's transforms).</summary>
    private bool TouchesSockets(JObject step)
    {
        bool Touches(JObject action)
            => (string?)action["$type"] == "TActionAnd"
                ? ((action["Actions"] as JArray) ?? new JArray()).OfType<JObject>().Any(Touches)
                : action["SpawnContext"] is JObject spawn && (string?)action["$type"] != "TActionGameDealCards"
                  && SocketEffectIds(spawn).Count > 0;
        return Abilities(step).Any(a => a["Action"] is JObject action && Touches(action));
    }

    /// <summary>Steps where one changes the socket effects are judged in sparring: which effect, and
    /// so where it lands, depends on the board. A step's other effects (gold, experience) add
    /// StepValue at the merchant rate (EncounterGain).</summary>
    private JObject BySparring(List<JObject> steps, bool free)
    {
        var baseline = Strength();
        return steps.OrderByDescending(step => StrengthIf(() =>
        {
            if (!free) AddGold(-StepCost(step));
            RunAbilities(step);
            return true;
        }) - baseline + StepValue(step) * 0.12).First();
    }

    /// <summary>What a socket effect wants on it: Cooler a ChilledReference item, Stove a
    /// HeatedReference one, a Note an item its auras take (the Note's aura 0 conditions: A
    /// Weapon, B Burn, C Slow, D Shield, E Heal or Regen, F Haste, G Tempo, with a cooldown).</summary>
    private bool Wants(SocketBoard.Effect effect, Held item)
    {
        if (effect.Note is not null)
            return _data.SocketEffectRows.TryGetValue(effect.Card.Id, out var row)
                   && CardRules.Matches(J.At(row, "Auras", "0", "Action", "Target", "Conditions"), item);
        var tag = effect.Card.Name.Contains("Cooler") ? "ChilledReference" : "HeatedReference";
        return item.Card.HiddenTags.Contains(tag);
    }

    /// <summary>Where the board's items sit. They fill the unlocked sockets as one block, in the
    /// target board's order (913 of the ghost pool's 915 real boards with socket effects have no
    /// gap), and the block's offset and swaps of same-size items put what wants a socket effect
    /// onto it, as real players do: 59% of their Coolers and Stoves are under a *Reference item
    /// where 28% of their items carry one; 56% of their Notes are under their kind where 29% fit.</summary>
    /// <summary>Read-only view of Arrange() for observations: which socket each fighting board
    /// item starts on (items that do not fit are left out). Pure; changes nothing.</summary>
    public List<(Held Held, int Socket)> Placement() => Arrange();

    private List<(Held Held, int Socket)> Arrange()
    {
        if (PlacedLayout() is { } placed) return placed;  // the policy's own layout (PolicyPlacement)
        var (low, high) = SocketBoard.UnlockedRange(_level);
        var items = new List<Held>();
        var cells = 0;
        foreach (var held in Ordered())
        {
            if (!_repo.Items.ContainsKey(held.Card.Id)) continue;
            if (cells + held.Cells > high - low + 1) break;
            items.Add(held);
            cells += held.Cells;
        }
        static List<(Held Held, int Socket)> Place(List<Held> order, int start)
        {
            var placed = new List<(Held, int)>();
            foreach (var held in order)
            {
                placed.Add((held, start));
                start += held.Cells;
            }
            return placed;
        }
        var effects = _sockets.All.ToList();
        if (effects.Count == 0) return Place(items, low);
        int Fit(List<(Held Held, int Socket)> placed)
            => effects.Count(e => placed.Any(p => p.Socket <= e.Socket && e.Socket < p.Socket + p.Held.Cells
                                                  && Wants(e.Effect, p.Held)));
        List<(Held, int)>? best = null;
        var bestScore = (Fit: -1, Swaps: 0);
        for (var start = low; start + cells - 1 <= high; start++)
        {
            var order = items.ToList();
            var fit = Fit(Place(order, start));
            var swaps = 0;
            for (var improved = true; improved && swaps < 10;)
            {
                improved = false;
                for (var i = 0; i < order.Count && !improved; i++)
                    for (var j = i + 1; j < order.Count && !improved; j++)
                    {
                        if (order[i].Cells != order[j].Cells) continue;
                        (order[i], order[j]) = (order[j], order[i]);
                        var swapped = Fit(Place(order, start));
                        if (swapped > fit)
                        {
                            fit = swapped;
                            swaps++;
                            improved = true;
                        }
                        else (order[i], order[j]) = (order[j], order[i]);
                    }
            }
            if (fit > bestScore.Fit || (fit == bestScore.Fit && swaps < bestScore.Swaps))
            {
                best = Place(order, start);
                bestScore = (fit, swaps);
            }
        }
        return best ?? Place(items, low);
    }

    // ---------- valuing and holding cards ----------

    private const double BuyThreshold = 0.12;

    private static readonly Dictionary<string, double> TierWeight = new()
    {
        ["Bronze"] = 1.0, ["Silver"] = 1.35, ["Gold"] = 1.75, ["Diamond"] = 2.2, ["Legendary"] = 2.8,
    };

    private double Score(RunData.CardMeta card, string tier)
        => (_prior.Share(card.Id, _day) + (_target.Contains(card.Id) ? 0.6 : 0))
           * TierWeight.GetValueOrDefault(tier, 1);

    private double Score(Held held)
        => Score(held.Card, held.Tier) * (held.Enchantment is null ? 1 : 1.25)
           + (held.Gains.Count > 0 ? 0.05 : 0);

    /// <summary>Takes a card onto the board (or skills). With no room, the bot sells the weakest
    /// stash cards when they are worth less together (the sparring bot's rule). A policy is never
    /// offered what has no room (Fits): live, the server refuses it ("No available space in
    /// inventory.", 23 times in two recorded runs: 19 shop buys, 4 loot takes), the item stays on
    /// the shelf and the player sells first or leaves.</summary>
    /// <param name="spawned">Made by a card between fights (Fishing Rod, Supply Cache): it goes on
    /// the board, else in the stash, else it is lost; nothing is sold to make room (live: day 3
    /// with one stash cell free, Fishing Rod and Fishing Net brought one card between them, and
    /// none on the days after, board and stash full).</param>
    /// <param name="merge">Whether a copy of a held item at its tier lifts the held one a tier. Live, a
    /// bought copy did so 50 times and was never kept beside it, while copies that a card or a step
    /// spawned (Spare Change, Chocolate Bar, gumballs, Catalyst, Truffles) were kept beside the held one
    /// 137 times; spawned implies no merge.</param>
    /// <summary>
    /// Whether taking the card needs no room or finds some: a skill, a bought copy that lifts the held
    /// one a tier (Acquire's merge), else its cells free on the board or in the stash. A Note item that
    /// is sold the moment it is bought needs the room too (live: D Note and C Note refused).
    /// </summary>
    private bool Fits(RunData.CardMeta card, string tier, int cells)
    {
        if (card.Type == "Skill") return true;
        if (_config.MergeDuplicates && tier is not ("Diamond" or "Legendary")
            && Array.IndexOf(RunData.TierOrder, tier) is var at and >= 0 && card.HasTier(RunData.TierOrder[at + 1])
            && _board.Concat(_stash).Any(h => h.Card.Id == card.Id && h.Tier == tier)) return true;
        return cells <= BoardFree || cells <= StashFree;
    }

    /// <param name="tiny">It comes Tiny (Held.IsTiny).</param>
    private bool Acquire(RunData.CardMeta card, string tier, bool spawned = false,
                         string? enchantment = null, bool merge = true, bool tiny = false)
    {
        if (IsWithheld(card.Id))
        {
            if (!_counterfactual)
            {
                Interlocked.Increment(ref WithheldLeaks);
                LeaksRun++;
            }
            return false;
        }
        if (card.Type == "Skill")
        {
            if (_skills.FirstOrDefault(s => s.Card.Id == card.Id) is { } have)
            {
                // A copy of a skill you have, at its tier, lifts yours a tier (live: every
                // Grandmaster pick, and own skills taken again at Argenta, Nufu, Regenald,
                // Professor Riggle, Tiny Furry Creature, left one copy a tier up). A copy at another
                // tier is still not taken, as before: live shows no such pick.
                var up = Array.IndexOf(RunData.TierOrder, have.Tier) + 1;
                if (spawned || tier != have.Tier || up <= 0 || up >= RunData.TierOrder.Length
                    || !card.HasTier(RunData.TierOrder[up])) return false;
                Note("gained", $"upgrade {card.Name} {have.Tier}->{RunData.TierOrder[up]}");
                have.Tier = RunData.TierOrder[up];
                _lastAcquired = have;
                Dispatch(RunTrigger.CardUpgraded, subject: have, fusion: true);
                Dispatch(RunTrigger.CardSelected, subject: have);
                return true;
            }
            var skill = new Held { Card = card, Tier = tier };
            _skills.Add(skill);
            _lastAcquired = skill;  // Catalytic Converter: "when you buy a skill"
            if (!spawned) Dispatch(RunTrigger.CardSelected, subject: skill);
            return true;
        }
        if (card.Type != "Item") return false;
        if (_data.SoldOnPurchase.TryGetValue(card.Id, out var sold))
        {
            // A Note item is bought to be sold (RunData.SoldOnPurchase): its OnCardSold abilities
            // add the Note and an enchanted small weapon, and the sale pays its price back.
            AddGold(_data.SellPrice(card, tier));
            var ids = J.At(sold, "Tiers", tier, "AbilityIds") as JArray;
            foreach (var ability in (sold["Abilities"] as JObject)?.Properties()
                         .Where(p => ids is null || ids.Any(i => (string?)i == p.Name))
                         .Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
                if ((string?)J.At(ability, "Trigger", "$type") == "TTriggerOnCardSold" && ability["Action"] is JObject action)
                    RunAction(action);
            return true;
        }
        _lastAcquired = null;
        if (_config.MergeDuplicates && merge && !spawned
            && _board.Concat(_stash).FirstOrDefault(h => h.Card.Id == card.Id && h.Tier == tier
                                                         && tier is not ("Diamond" or "Legendary")) is { } same)
        {
            var next = RunData.TierOrder[Array.IndexOf(RunData.TierOrder, tier) + 1];
            if (card.HasTier(next))
            {
                Note("gained", $"merge {card.Name} {tier}->{next}");
                same.Tier = next;
                _lastAcquired = same;
                Dispatch(RunTrigger.CardUpgraded, subject: same, fusion: true);
                if (!spawned)
                {
                    CountTaken(card);
                    Dispatch(RunTrigger.CardSelected, subject: same);
                }
                return true;
            }
        }

        var added = new Held { Card = card, Tier = tier, Enchantment = enchantment };
        if (tiny && (card.Size is "Medium" or "Large")) added.Add(ECardAttributeType.Tiny, 1);
        if (added.Cells <= BoardFree) _board.Add(added);
        else if (added.Cells <= StashFree) _stash.Add(added);
        else if (spawned)
        {
            Note("lost", $"{card.Name}@{tier}");
            return false;
        }
        else
        {
            // Board and stash full: sell the weakest stash cards until it fits there, but only if
            // they are worth less together (a policy's purchase always makes room).
            var incoming = Score(card, tier);
            var free = StashFree;
            var sell = new List<Held>();
            foreach (var held in _stash.Where(h => !KeptTicket(h)).OrderBy(Score))
            {
                if (free >= added.Cells) break;
                sell.Add(held);
                free += held.Cells;
            }
            if (Policy is not null || free < added.Cells || sell.Sum(Score) * 1.15 >= incoming) return false;
            foreach (var held in sell) Sell(held);
            // A sold card can hand over another (when sold, get...), taking the room just made.
            while (StashFree < added.Cells && _stash.Any(h => !KeptTicket(h))) Sell(_stash.Where(h => !KeptTicket(h)).OrderBy(Score).First());
            if (StashFree < added.Cells) return false;
            _stash.Add(added);
        }
        _lastAcquired = added;
        if (!spawned)
        {
            CountTaken(card);
            Dispatch(RunTrigger.CardSelected, subject: added);
        }
        return true;
    }

    // ---------- fights ----------

    private void Pve() => PveFight(OfferMonsters());

    /// <summary>Crn: a monster fight's seed from the day and hour (day * 10 + hour; a second fight in the hour adds 1000
    /// per fight before it), not the run's fight count.</summary>
    private int MonsterFightSeed()
    {
        var k = _monsterFights.Day == _day && _monsterFights.Hour == _hour ? _monsterFights.Fights : 0;
        if (!_dry) _monsterFights = (_day, _hour, k + 1);
        return Seeds.Of(_runSeed, Seeds.Stream.MonsterFight, _day * 10L + _hour + 1000L * k);
    }

    private List<RunData.CombatEncounter> OfferMonsters()
    {
        if (_config.MonsterListsFor(_day) is { } lists)
        {
            var dealt = new List<RunData.CombatEncounter>();
            foreach (var list in lists)
            {
                var from = list.Where(m => _data.CombatsById.ContainsKey(m.Key) && dealt.All(x => x.Id != m.Key)).ToList();
                if (from.Count == 0) continue;
                var roll = _rng.NextDouble() * from.Sum(m => m.Value);
                var k = 0;
                while (k < from.Count - 1 && (roll -= from[k].Value) > 0) k++;
                dealt.Add(_data.CombatsById[from[k].Key]);
            }
            if (dealt.Count > 0) return dealt;
        }
        // The three monsters' levels: as live offered them that day (RunConfig.MonsterLevelsFor),
        // else one each of level day, day+1 and day+2 (live, days 2-3 always; later days mostly).
        var levels = _data.Combats.Select(c => c.Level).Where(l => l > 0).Distinct().ToList();
        if (_config.MonsterSlotsFor(_day) is { } slots)
        {
            // One monster from each of the day's three positions (RunConfig.MonsterSlotsFor), shown left
            // to right. The narrower lists are drawn first: day 1's middle (any of the seven) comes after
            // its level-1 left and level-2 right, which makes 1,1,2 3 in 5 (live 41 of 70).
            var picked = new RunData.CombatEncounter?[slots.Count];
            foreach (var k in Enumerable.Range(0, slots.Count).OrderBy(k => slots[k].Count))
            {
                var pool = _data.Combats.Where(c => slots[k].Contains(c.Name) && picked.All(x => x is null || x.Name != c.Name))
                                        .GroupBy(c => c.Name).Select(g => g.First()).ToList();
                if (pool.Count > 0) picked[k] = pool[_rng.Next(pool.Count)];
            }
            return picked.OfType<RunData.CombatEncounter>().ToList();
        }
        var wanted = _config.MonsterLevelsFor(_day, _rng)
                     ?? Enumerable.Range(0, 3).Select(step => levels.Where(l => l <= _day + step).DefaultIfEmpty(levels.Min()).Max()).ToArray();
        var choices = new List<RunData.CombatEncounter>();
        foreach (var level in wanted)
        {
            // From the day's roster (RunConfig.MonsterOnDay); any monster of the level if it has none.
            var fresh = _data.Combats.Where(c => c.Level == level && choices.All(x => x.Id != c.Id)).ToList();
            var pool = fresh.Where(c => _config.MonsterOnDay(c.Name, _day)).ToList();
            if (pool.Count == 0) pool = fresh;
            if (pool.Count > 0) choices.Add(pool[_rng.Next(pool.Count)]);
        }
        return choices;
    }

    /// <param name="hour">The monster hour's own fight (an expedition's included), not one an event deals.</param>
    private void PveFight(List<RunData.CombatEncounter> choices, bool hour = true)
    {
        if (choices.Count == 0) return;
        if (hour && _config.MonsterHourXp) AddXp(_data.ExperiencePerHourValue);

        RunData.CombatEncounter pick;
        if (Policy is not null)
            pick = choices[Ask(new Decision("monster", choices.Select(c => new DecisionOption(
                "monster", Tier: c.Tier, Price: c.Gold, Encounter: c.Id)).ToList()))];
        else
        {
            // Scout each with one probe fight and take the best expected reward.
            var probes = choices.Select(c => (Encounter: c, Result: Fight(Monster(c), _seedCounter++))).ToList();
            pick = probes.OrderByDescending(p => (p.Result.Won ? 1.0 : p.Result.Damage * 0.5)
                                                 * (p.Encounter.Gold + 2 * p.Encounter.Experience + 3))
                         .First().Encounter;
            if (Recorder is not null)
                Record(new Decision("monster", choices.Select(c => new DecisionOption(
                    "monster", Tier: c.Tier, Price: c.Gold, Encounter: c.Id)).ToList()), choices.IndexOf(pick));
        }
        var spec = _repo.Monsters.FirstOrDefault(m => m.Id == pick.MonsterId);
        // Choosing a monster is choosing an encounter too (live: 169 of 1094 recorded choices).
        Dispatch(RunTrigger.EncounterSelected,
                 encounter: new CombatEngine.EncounterInfo(new HashSet<string>(), pick.Id, "CombatEncounter", pick.Tier));
        BeforeFight();
        var fight = Fight(Monster(pick), Crn ? MonsterFightSeed() : _seedCounter++, keep: true);
        _today[hour ? "pve" : "eventFight"] = pick.Name;
        // The Temple's trap room and guardians: fights of an expedition outside the monster hour.
        if (hour && _hour >= 1 && _hour <= _config.HourPlan.Length && _config.HourPlan[_hour - 1] != "pve") Note("eventFights", pick.Name);
        _today[hour ? "pveWon" : "eventFightWon"] = fight.Won;
        // Every fight that is not the PvP, in order: a day can have two that set the same keys above (the Temple's trap room
        // at hour 2 and its guardian later, both "pve"), and a reader of the last one only told the second.
        if (!_dry) ((JArray)(_today["fights"] ??= new JArray())).Add(new JObject { ["kind"] = hour ? "pve" : "event", ["name"] = pick.Name, ["won"] = fight.Won, ["hour"] = _hour });
        // Gold drips in as the monster's health crosses MaxHP/(gold+1) steps (old server, code).
        AddGold(fight.Won ? pick.Gold : Math.Min(pick.Gold, (int)Math.Floor(fight.Damage * (pick.Gold + 1))));
        AddXp(fight.Won ? pick.Experience : ExperienceEarned(pick.Experience, fight.Damage));
        CountFight(pve: true, fight.Won);
        Dispatch(RunTrigger.FightEnded, pve: true, won: fight.Won);
        if (!_dry && FightReward(pick.Id, fight.Won)) return;
        if (fight.Won && spec is not null) Loot(spec);
    }

    /// <summary>A won monster offers cards from its own board at its tiers; one is taken free.</summary>
    private void Loot(MonsterSpec monster)
    {
        var cards = monster.Board.Concat(monster.Skills)
            .Where(e => _data.Cards.ContainsKey(e.TemplateId))
            // Eight Arm Davvy's Cutlasses are Tiny on his board and in players' stashes (101 such in the S20 pool).
            .Select(e => (Card: _data.Cards[e.TemplateId], Tier: e.Tier.ToString(), Enchantment: e.Enchantment?.ToString(),
                          Tiny: e.Attributes?.GetValueOrDefault(ECardAttributeType.Tiny) > 0))
            .GroupBy(c => c.Card.Id).Select(g => g.First())
            .OrderBy(_ => _rng.Next()).Take(_config.LootChoices).ToList();
        if (Policy is not null)
        {
            TakeOffersByPolicy("loot", cards.Select(c => new Offer(c.Card, c.Tier, 0, c.Enchantment) { Tiny = c.Tiny }).ToList(), free: true, multiple: false);
            return;
        }
        var baseline = Strength();
        var best = cards.Select(c => (c.Card, c.Tier, c.Enchantment, c.Tiny, Gain: StrengthIf(() => Acquire(c.Card, c.Tier, enchantment: c.Enchantment, tiny: c.Tiny)) - baseline
                                                       + Score(c.Card, c.Tier) * PriorWeight))
                        .OrderByDescending(x => x.Gain).FirstOrDefault();
        var take = best.Card is not null && best.Gain > 0;
        if (Recorder is not null && cards.Count > 0)
        {
            var offered = cards.Select(c => new Offer(c.Card, c.Tier, 0)).ToList();
            Record(OfferDecision("loot", offered, free: true),
                   take ? cards.FindIndex(c => c.Card.Id == best.Card!.Id) : offered.Count);
        }
        if (take && Acquire(best.Card!, best.Tier, enchantment: best.Enchantment, tiny: best.Tiny))
            Note("gained", $"loot {best.Card!.Name}@{best.Tier}");
    }

    private Combatant? Monster(RunData.CombatEncounter encounter)
    {
        var spec = _repo.Monsters.FirstOrDefault(m => m.Id == encounter.MonsterId);
        return spec is null ? null : Program.BuildCombatant(_repo, spec, ECombatantId.Opponent);
    }

    /// <summary>Experience from a lost monster fight. The server's combat message lists the
    /// thresholds (OpponentHealthThresholdsForXp): spread evenly from 10% to 90% of the monster's
    /// health removed, one point per threshold crossed (3 XP: 0.1, 0.5, 0.9; 4 XP: 0.1, 0.367,
    /// 0.633, 0.9). Gold uses k/(gold+1), which the floor in Pve already computes.</summary>
    private static int ExperienceEarned(int experience, double damage)
    {
        if (experience <= 0) return 0;
        if (experience == 1) return damage >= 0.1 ? 1 : 0;
        return Enumerable.Range(0, experience).Count(k => damage >= 0.1 + 0.8 * k / (experience - 1) - 1e-6);
    }

    /// <summary>When set, sees this run's board at each PvP fight, before it (Capture: items, stash,
        /// skills, socket effects with their run gains). Read only (`run --capture-boards`).</summary>
    public Action<GhostPool.Board>? OnPvp { get; set; }

    /// <summary>Read-only observation at the reward potential sampling points.</summary>
    internal Action<RunSimulator>? ObservePotentialBoard { get; set; }

    private void Pvp()
    {
        BeforeFight(pvp: true);
        if (!_dry)
        {
            OnPvp?.Invoke(Capture());
            ObservePotentialBoard?.Invoke(this);
        }
        if (TrackPotential) (Potential, PotentialWins) = (Strength(), _strengthWins);
        Snapshot();
        var ghost = Crn ? _ghosts.Pick(_day, new Random(Seeds.Of(_runSeed, Seeds.Stream.Pvp, _day))) : _ghosts.Pick(_day, _rng);
        if (PlayPvpStop)
        {
            // sandbox play: the person sees the opponent before the fight, as live (its one option fights).
            PlayPvpGhost = ghost;
            Ask(new Decision("pvp", new List<DecisionOption> { new("fight") }));
            PlayPvpGhost = null;
        }
        Dispatch(RunTrigger.EncounterSelected,
                 encounter: new CombatEngine.EncounterInfo(new HashSet<string>(), null, "PvpEncounter"));
        var fight = Fight(GhostPool.Build(_repo, ghost, ECombatantId.Opponent, "ghost"),
                          Crn ? Seeds.Of(_runSeed, Seeds.Stream.PvpFight, _day) : _seedCounter++, keep: true);
        CountFight(pve: false, fight.Won);
        Dispatch(RunTrigger.FightEnded, pve: false, won: fight.Won);
        _today["pvpOpponent"] = ghost.Hero;
        _today["pvpOpponentDay"] = ghost.Day;
        _today["pvpWon"] = fight.Won;
        if (!_dry) OnPvpResult?.Invoke((_day, ghost.Key, ghost.Hero, fight.Won));
        if (!_dry && _day < DayWins.Length) (fight.Won ? DayWins : DayLosses)[_day]++;
        // The PvP hour pays the hour's experience win or lose (live: +1 after each of 7 PvPs).
        AddXp(_data.ExperiencePerHourValue);
        if (fight.Won)
        {
            _wins++;
            if (_wins >= _data.VictoriesToWin)
            {
                _over = true;
                _outcome = "victory";
            }
            return;
        }
        _losses++;
        _prestige -= _day * _config.PvpLossPerDay;
        if (_prestige <= _data.FatesAtOrBelow && !_fatesUsed)
        {
            _fatesUsed = true;
            _prestige = _data.AfterFates;
            // Fates also deals its encounter (live: Futura, where the bot took Fate's Bounty: +20
            // gold, +5 experience); the simulator used to reset prestige only.
            if (_data.FatesEncounter is { } fates && _data.EncounterRows.TryGetValue(fates, out var futura))
            {
                Note("choices", "fates:" + (string?)futura["InternalName"]);
                RunEvent(futura, 0);
            }
        }
        else if (_prestige <= 0)
        {
            _over = true;
            _outcome = "defeat";
        }
    }

    /// <param name="keep">A fight of the run (not a what-if): what the fight added to quest
    /// counters stays (Cooking Mallet counts uses across fights).</param>
    private (bool Won, double Damage) Fight(Combatant? opponent, int seed, bool keep = false)
    {
        if (opponent is null) return (true, 1);
        var cards = keep ? new List<(CardInstance Card, Held Held)>() : null;
        var player = PlayerCombatant(cards);
        var run = new RunContext { Day = (uint)_day, Player = player, Opponent = opponent };
        var engine = new CombatEngine(run, _rules, seed);
        var result = engine.Run();
        if (cards is not null) KeepFromFight(engine, player, cards);
        // Rewards follow the deepest the opponent's health went, not where it ended: the server's
        // thresholds are paid as they are crossed (live: a monster that lifestole back to full
        // still paid its first experience and gold).
        var lowest = result.Trace.Count > 0 ? Math.Min(opponent.Health, result.Trace.Min(t => t.Opponent.Hp)) : opponent.Health;
        var damage = 1 - Math.Max(0, lowest) / (double)Math.Max(1, opponent.HealthMax);
        if (_config.WinFights && keep) return (true, 1);
        return (result.Winner == player.Label, Math.Clamp(damage, 0, 1));
    }

    /// <summary>
    /// What a fight of the run leaves on the run, taken as it stood when the fight was decided: its own
    /// "when a fight ends" abilities belong to the run, whose FightEnded (Pve, Pvp) runs them once on
    /// the run's cards. Quest counters (Cooking Mallet counts uses across fights; Safe counts fights,
    /// and counted each one twice while the fight's own FightEnded was kept too), counts the card
    /// settles after the fight (SettledAfterFight), and every change with no Duration the engine kept
    /// for after the fight (CombatEngine.FightKept) on the player's own cards and the player: value,
    /// Damage, Regen, Crit Chance, counters, an enchantment; gold, income, Max Health, experience.
    /// A card destroyed in the fight is back after it and keeps what it gained (Peacewrought gains its
    /// Regen as it is destroyed); a card a fight transformed is its old self again, and what its
    /// stand-in gained goes with it (it is not one of the run's cards). Statuses and the fight's own
    /// counters (Freeze, Slow, Haste, Flying, Heated, Chilled, cooldown progress, Ammo) stay.
    /// </summary>
    private void KeepFromFight(CombatEngine engine, Combatant player, List<(CardInstance Card, Held Held)> cards)
    {
        foreach (var (card, held) in cards)
            foreach (var (type, gain) in engine.GainsBeforeFightEnded?.GetValueOrDefault(card) ?? card.CombatGains)
                if (card.IsQuestCounter(type) || SettledAfterFight(card, type))
                    held.Add(type, gain);
        var byCard = cards.ToDictionary(p => p.Card, p => p.Held);
        var xp = 0;
        foreach (var kept in engine.FightKept)
            switch (kept)
            {
                case CombatEngine.TemporaryCardGain gain when byCard.TryGetValue(gain.Card, out var held)
                                                             && !FightState.Contains(gain.Attribute)
                                                             && !gain.Card.IsQuestCounter(gain.Attribute)
                                                             && !SettledAfterFight(gain.Card, gain.Attribute):
                    held.Add(gain.Attribute, gain.Delta);
                    break;
                case CombatEngine.TemporaryEnchantment enchant when byCard.TryGetValue(enchant.Card, out var held):
                    held.Enchant(enchant.After?.ToString());
                    break;
                case CombatEngine.TemporaryPlayerGain moved when ReferenceEquals(moved.Player, player):
                    switch (moved.Attribute)
                    {
                        case EPlayerAttributeType.Gold:
                            var before = _gold;
                            _gold = Math.Max(0, _gold + moved.Delta);
                            CountGold(_gold - before);
                            break;
                        case EPlayerAttributeType.Income: _income += moved.Delta; break;
                        case EPlayerAttributeType.HealthMax: _healthMax = Math.Max(1, _healthMax + moved.Delta); break;
                        case EPlayerAttributeType.Prestige: _prestige = Math.Min(_data.PrestigeInitial, _prestige + moved.Delta); break;
                        case EPlayerAttributeType.Experience: xp += moved.Delta; break;
                        case EPlayerAttributeType.HealthRegen: _regen = Math.Max(0, _regen + moved.Delta); break;
                    }
                    break;
            }
        if (xp > 0) AddXp(xp);
    }

    /// <summary>
    /// The run's gold, income, experience, level and prestige on a side, as the run phase's side has
    /// them (RunSide). A fight's side had none, so what reads them in a fight read 0: Dragon Tooth spends
    /// its gold "at the start of each fight" only with that much gold, ATM, Decadence, Power Broker,
    /// Ring King Gauntlets and Strong Arm scale with income, Cash Deposits, Commercial Zoning and Gold
    /// Garnish with gold, Well-Oiled Machine and Heavy Mettle with level. Recorded fights (real-fight)
    /// carry the live values and are unchanged.
    /// </summary>
    private void SetPurse(Combatant side)
    {
        side.Extra[EPlayerAttributeType.Gold] = _gold;
        side.Extra[EPlayerAttributeType.Income] = _income;
        side.Extra[EPlayerAttributeType.Experience] = _xp;
        side.Extra[EPlayerAttributeType.Level] = _level;
        side.Extra[EPlayerAttributeType.Prestige] = _prestige;
    }

    /// <summary>A card's fight state, not something it keeps (RealFight's live-board fitting leaves the
    /// same out, and the heat and chill flags).</summary>
    private static readonly HashSet<ECardAttributeType> FightState = new()
    {
        ECardAttributeType.Ammo, ECardAttributeType.Cooldown, ECardAttributeType.Haste, ECardAttributeType.Slow,
        ECardAttributeType.Freeze, ECardAttributeType.Flying, ECardAttributeType.Heated,
        ECardAttributeType.Chilled, ECardAttributeType.CooldownDisabled,
    };

    /// <summary>
    /// A counter the card's own "when a fight ends" abilities spend and zero (a FightEnded ability that
    /// subtracts it from itself): what the fight added to it stays for that trigger. Tour Schedule and
    /// Treasure Map count the quests completed in a fight in Custom_2 (CombatOnly) and, the fight over,
    /// gain that many skills and reset it; with the count dropped at the fight's end they gave none.
    /// Assembly Line (Custom_0) and Spider Fern (Custom_3) have the same reset but move those only at a
    /// fight's end, so nothing of theirs comes out of a fight.
    /// </summary>
    private static bool SettledAfterFight(CardInstance card, ECardAttributeType type)
        => SettledCounters.GetOrAdd((card.TemplateId, type), _ => card.Template.Abilities.Values.Any(ability =>
               ability.Trigger is TTriggerOnFightEnded && Resets(ability.Action, type)));

    private static bool Resets(ITAction? action, ECardAttributeType type) => action switch
    {
        TActionAnd and => and.Actions.Any(inner => Resets(inner, type)),
        TActionCardModifyAttribute { Operation: EAttributeModifierOperation.Subtract, Target: TTargetCardSelf } modify
            => modify.AttributeType == type,
        _ => false,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, ECardAttributeType), bool> SettledCounters = new();

    private Combatant PlayerCombatant(List<(CardInstance Card, Held Held)>? cards = null)
    {
        var combatant = new Combatant
        {
            CombatantId = ECombatantId.Player,
            Label = "player",
            Hero = Enum.TryParse<EHero>(_config.Hero, out var hero) ? hero : EHero.Common,
            HealthMax = HealthMaxNow,
            Health = HealthMaxNow,
            Regen = _regen,
        };
        SetCounters(combatant);
        SetPurse(combatant);
        foreach (var (held, socket) in Arrange())
            if (Instance(held, socket, combatant, EInventorySection.Hand) is { } card)
            {
                combatant.HandInventory.AddItem(card, (EContainerSocketId)socket, true);
                cards?.Add((card, held));
            }
        foreach (var (socket, effect) in _sockets.All)
            if (_repo.SocketEffects.TryGetValue(effect.Card.Id, out var template))
                combatant.AddSocketEffect(new CardInstance(template, RunData.ToTier(effect.Tier), null, (EContainerSocketId)socket),
                                          (EContainerSocketId)socket);
        var slot = 0;
        foreach (var held in _skills)
            if (Instance(held, Math.Min(slot++, 9), combatant, EInventorySection.Hand) is { } card)
            {
                combatant.Skills.Add(card);
                cards?.Add((card, held));
            }
        return combatant;
    }

    /// <summary>Board order: the target board's order for its cards, the rest after.</summary>
    private IEnumerable<Held> Ordered()
        => _board.OrderBy(h => _targetOrder.IndexOf(h.Card.Id) is var i && i >= 0 ? i : 100);

    // ---------- growth ----------

    /// <summary>Experience resets each level (the current client's bar caps at ExperiencePerLevel).</summary>
    private void AddXp(int amount, [System.Runtime.CompilerServices.CallerMemberName] string from = "")
    {
        if (_config.XpLog && !_dry && !_counterfactual && amount != 0) ((JArray)(_today["xpLog"] ??= new JArray())).Add(new JArray(_hour, amount, from + (_today["choices"] is JArray { Count: > 0 } c ? ":" + c.Last : "")));
        _xp += amount;
        while (_xp >= _data.ExperiencePerLevel)
        {
            _xp -= _data.ExperiencePerLevel;
            var healthBefore = HealthMaxNow;
            _healthMax += _data.HealthIncreaseByLevel.GetValueOrDefault(_level);
            _level++;
            // Money Tree, Schematics, Scavenger: "when you level up".
            Announce(EPlayerAttributeType.Level, _level - 1, _level);
            Announce(EPlayerAttributeType.HealthMax, healthBefore, HealthMaxNow);
            if (!_dry && !_counterfactual) _levelUpsDue.Enqueue(_level - 1);
        }
    }

    /// <summary>Level-up rewards wait for the hour's encounter to end: live, the reward screen came
    /// after leaving a shop or event (178), taking its last card (76) or step (48), a fight (57) or
    /// loot (30), and after choosing only for encounters that end at once (Study, Snack Time, Candy
    /// Stash...); never in the middle of an event. The level itself (board cells, health) is
    /// immediate.</summary>
    private readonly Queue<int> _levelUpsDue = new();

    private void PayLevelUps()
    {
        while (_levelUpsDue.Count > 0 && !_over) LevelUp(_levelUpsDue.Dequeue());
    }

    /// <summary>Aim at a real late board of the hero: a random one at the start, then the
    /// one sharing most cards with what is already held (players pivot).</summary>
    private void Retarget(bool initial)
    {
        if (_prior.LateBoards.Count == 0) return;
        GhostPool.Board board;
        if (initial)
        {
            board = _prior.LateBoards[_rng.Next(_prior.LateBoards.Count)];
        }
        else
        {
            // The real board two days ahead that shares most items with this one (players
            // steer toward a build they can still reach), ties broken at random.
            var held = _board.Select(h => h.Card.Id).ToHashSet();
            var ahead = _prior.Boards.Where(b => b.Day >= _day + 1 && b.Day <= _day + 3).ToList();
            if (ahead.Count == 0) ahead = _prior.LateBoards;
            var bestOverlap = ahead.Max(b => b.Items.Count(c => held.Contains(c.Id)));
            if (bestOverlap == 0 && _target.Count > 0) return;
            var best = ahead.Where(b => b.Items.Count(c => held.Contains(c.Id)) == bestOverlap).ToList();
            board = best[_rng.Next(best.Count)];
        }
        _targetOrder = board.Items.OrderBy(c => c.Position).Select(c => c.Id).ToList();
        _target = board.Items.Concat(board.Skills).Select(c => c.Id).ToHashSet();
    }

    private void Snapshot()
    {
        _today["level"] = _level;
        _today["xp"] = _xp;
        _today["gold"] = _gold;
        _today["income"] = _income;
        _today["healthMax"] = HealthMaxNow;
        _today["regen"] = _regen;
        _today["prestige"] = _prestige;
        _today["items"] = _board.Count;
        _today["cells"] = _board.Sum(h => h.Cells);
        _today["skillCount"] = _skills.Count;
        _today["enchanted"] = _board.Count(h => h.Enchantment is not null);
        _today["tiers"] = new JObject(_board.GroupBy(h => h.Tier).Select(g => new JProperty(g.Key, g.Count())));
        _today["targetHeld"] = _board.Concat(_skills).Count(h => _target.Contains(h.Card.Id));
        _today["sockets"] = new JArray(_sockets.Describe());
        // Socket effects with an item that wants them on top (Wants), as arranged for the fight.
        var arranged = Arrange();
        _today["socketsWanted"] = _sockets.All.Count(e => arranged.Any(p => p.Socket <= e.Socket
            && e.Socket < p.Socket + p.Held.Cells && Wants(e.Effect, p.Held)));
        if (Policy is null) _today["sparring"] = Math.Round(Strength(), 3);
    }
}

public static class RunCommand
{
    /// <summary>offer-sim --encounter-tiers PATH --runs N --days N --out PATH [--seed N]: what an hour's screen and
    /// the monster hour offer, every hero, N runs each of nothing but those draws (one option visited at
    /// random, so single-spawn cards go), as JSON lines {hero, run, day, hour, ids} (hour 3: the monsters).
    /// tools/s20/eval_encounters.py compares them with recorded runs.</summary>
    public static int OfferSim(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key) => Array.IndexOf(args, key) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var data = RunData.Load(dbPath);
        var tiers = JObject.Parse(File.ReadAllText(Arg("--encounter-tiers")!));
        var (runs, days) = (int.Parse(Arg("--runs") ?? "200"), int.Parse(Arg("--days") ?? "13"));
        var seed = int.Parse(Arg("--seed") ?? "1");
        using var writer = new StreamWriter(Arg("--out") ?? "offers.jsonl");
        var ghosts = new GhostPool();
        foreach (var hero in new[] { "Vanessa", "Pygmalien", "Dooley", "Mak", "Jules", "Stelle", "Karnok", "Hero8" })
            for (var k = 0; k < runs; k++)
                new RunSimulator(data, repo, ghosts, new Prior(ghosts, hero), new RunConfig { Hero = hero, EncounterTiersByDay = tiers }, seed++)
                    .OffersOnly(days, (day, hour, ids) => writer.WriteLine(new JObject
                        { ["hero"] = hero, ["run"] = k, ["day"] = day, ["hour"] = hour, ["ids"] = new JArray(ids.Select(i => i.ToString())) }.ToString(Formatting.None)));
        return 0;
    }

    /// <summary>Calibration of the PvP pipeline itself: real boards of the hero against
    /// random same-day ghosts should win about half the time.</summary>
    public static int GhostCheck(CardRepository repo, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var ghosts = GhostPool.Load(Arg("--ghosts")!);
        var hero = Arg("--hero") ?? "Vanessa";
        var samples = int.TryParse(Arg("--samples"), out var n) ? n : 40;
        var rng = new Random(7);
        var rules = new CombatRules
            { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };
        for (var day = 2; day <= 12; day++)
        {
            var own = ghosts.Boards.Where(b => b.Hero == hero && b.Day == day && b.Side == "player").ToList();
            if (own.Count == 0) continue;
            int wins = 0, fights = 0;
            for (var i = 0; i < samples; i++)
            {
                var mine = own[rng.Next(own.Count)];
                var theirs = ghosts.Pick(day, rng);
                var player = GhostPool.Build(repo, mine, ECombatantId.Player, "player");
                var opponent = GhostPool.Build(repo, theirs, ECombatantId.Opponent, "ghost");
                var result = new CombatEngine(new RunContext { Day = (uint)day, Player = player, Opponent = opponent },
                                              rules, 1000 + i).Run();
                fights++;
                if (result.Winner == "player") wins++;
            }
            Console.WriteLine($"day {day,2}: real {hero} vs same-day ghost  {100.0 * wins / fights,5:F1}%  ({wins}/{fights})");
        }
        return 0;
    }

    public static int Execute(CardRepository repo, string dbPath, string[] args)
    {
        string? Arg(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        var ghostsPath = Arg("--ghosts");
        if (ghostsPath is null || !File.Exists(ghostsPath))
        {
            Console.Error.WriteLine("run needs --ghosts PATH (decode_ghost_pool.py output)");
            return 1;
        }
        var config = new RunConfig();
        if (Arg("--hero") is { } hero) config.Hero = hero;
        if (int.TryParse(Arg("--start-gold"), out var startGold)) config.StartingGold = startGold;
        if (args.Contains("--no-merge")) config.MergeDuplicates = false;
        var tierFile = Arg("--encounter-tiers") ?? RunConfig.DefaultEncounters;
        if (File.Exists(tierFile) && !args.Contains("--flat-encounter-tiers"))
            config.EncounterTiersByDay = JObject.Parse(File.ReadAllText(tierFile));
        if (args.Contains("--monster-hour-xp")) config.MonsterHourXp = true;
        if (args.Contains("--win-fights")) config.WinFights = true;
        var runs = int.TryParse(Arg("--runs"), out var r) ? r : 20;
        var baseSeed = int.TryParse(Arg("--seed"), out var s) ? s : 1;
        var outPath = Arg("--out") ?? "runs.jsonl";
        var quiet = args.Contains("--quiet");

        var data = RunData.Load(dbPath);
        var ghosts = GhostPool.Load(ghostsPath);
        var prior = new Prior(ghosts, config.Hero);
        // --split eval|train: PvP opponents from ghost boards recorded on/after or before --eval-from (all without it)
        // (as env-server does); the bot's prior then comes from the train boards only.
        if (Arg("--split") is { } split)
        {
            var evalFrom = Arg("--eval-from");
            var train = ghosts.Where(b => GhostPool.Trains(b, evalFrom));
            prior = new Prior(train, config.Hero);
            ghosts = split == "eval" ? ghosts.Where(b => GhostPool.Evals(b, evalFrom)) : train;
        }
        Console.WriteLine($"run data: {data.Merchants.Count} merchants, {data.Events.Count} events, "
                          + $"{data.Pedestals.Count} pedestals, {data.LevelUps.Count} level-up offers, "
                          + $"{data.Combats.Count} monster encounters; {ghosts.Boards.Count} ghost boards, "
                          + $"{prior.LateBoards.Count} late {config.Hero} boards as targets");
        Console.WriteLine($"assumptions: {config.Describe()}");

        // --policy human --odds FILE (HumanOdds), --xp-log: every experience gain of a day as [hour, amount, source] ("xpLog").
        var odds = Arg("--odds") is { } oddsPath ? JObject.Parse(File.ReadAllText(oddsPath)) : null;
        config.XpLog = args.Contains("--xp-log");
        using var writer = new StreamWriter(outPath);
        // --capture-boards PATH: every run's board at each PvP fight, with the cards' run gains (the
        // ghost-gains table and the placement data's boards come from these).
        using var captureWriter = Arg("--capture-boards") is { } capturePath ? new StreamWriter(capturePath) : null;
        var started = DateTime.UtcNow;
        for (var i = 0; i < runs; i++)
        {
            var seed = baseSeed + i;
            var sim = new RunSimulator(data, repo, ghosts, prior, config, seed);
            if (Arg("--policy") == "human")
            {
                sim.PolicyTargets = true;
                sim.Policy = new HumanOdds(odds!, seed);
            }
            if (captureWriter is not null) sim.OnPvp = board => captureWriter.WriteLine(GhostPool.ToJson(board, seed).ToString(Formatting.None));
            var result = sim.Run(seed);
            result["config"] = config.Describe();
            writer.WriteLine(result.ToString(Formatting.None));
            if (!quiet)
                Console.WriteLine($"  seed {seed}: {result["outcome"]} {result["wins"]}W-{result["losses"]}L "
                                  + $"day {result["lastDay"]} level {result["level"]} "
                                  + $"target {result["targetHeld"]}/{result["targetSize"]}");
        }
        foreach (var (label, table) in new[] { ("spawn", SpawnQuery.Unsupported), ("card rules", CardRules.Unsupported) })
            if (table.Count > 0)
                Console.WriteLine($"unsupported {label}: "
                                  + string.Join(", ", table.OrderByDescending(p => p.Value).Select(p => $"{p.Key} x{p.Value}")));
        if (RunSimulator.RebalanceSales > 0) Console.WriteLine($"cards sold before a fight for want of room: {RunSimulator.RebalanceSales}");
        if (RunSimulator.ProviderFallbacks > 0) Console.WriteLine($"placement provider fallbacks to rule: {RunSimulator.ProviderFallbacks}");
        Console.WriteLine($"{runs} runs in {(DateTime.UtcNow - started).TotalSeconds:F1}s -> {outPath}");
        return 0;
    }
}
