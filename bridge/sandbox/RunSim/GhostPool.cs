using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarSandbox.Engine;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.RunSim;

/// <summary>
/// Real players' boards by day, decoded from reference ghost pool by
/// tools/run_sim/decode_ghost_pool.py. They are the PvP opponents (the game, too,
/// draws a ghost from players on the same day) and, for the simulated hero, the
/// prior the bot imitates.
/// </summary>
public sealed class GhostPool
{
    public sealed record Card(Guid Id, string Tier, string Enchantment, int Position, int Zone, string Type)
    {
        /// <summary>What the card gained in its run (+Damage, value, quest progress, counters...), by
        /// attribute name: a captured board's Held.Gains ("gains" in the JSONL), or for reference boards,
        /// which record none, drawn from GhostGains at load. Null: none.</summary>
        public IReadOnlyDictionary<string, int>? Gains { get; init; }

        /// <summary>Types the run taught the card ("tags", "htags" beyond the card's own: pool-gains). Null: none.</summary>
        public IReadOnlyList<ECardTag>? Tags { get; init; }
        public IReadOnlyList<EHiddenTag>? HiddenTags { get; init; }

        /// <summary>The cells it takes on a board: one size less when Tiny.</summary>
        public int Cells(CardRepository repo)
            => (int)repo.Items[Id].Size is var size && size > 1 && Gains?.GetValueOrDefault(nameof(ECardAttributeType.Tiny)) > 0 ? size - 1 : size;
    }

    /// <summary>
    /// The table ghost cards draw their run gains from (Program.GhostGainsData), or null to leave
    /// them bare. reference boards are real players' boards without the cards' attributes, so every
    /// opponent fought as if nothing on it had grown; live, the server's ghosts carry what their runs
    /// gave them (393 of 537 recorded PvP opponents fitted a gain at fight start).
    /// </summary>
    public static GhostGains? GainsTable { get; set; }

    public sealed record Board(string Hero, int Day, string Side, Dictionary<string, int> Attributes,
                               List<Card> Cards, string Key)
    {
        /// <summary>When the board was recorded (yyyy-MM-dd), for holding out dates.</summary>
        public string Date { get; init; } = "";
        /// <summary>The hero's own attributes at the fight's start without what its cards' auras add ("heroAttrs",
        /// pool-gains: regeneration, income, gold, level, run counters, rage thresholds...). Null: the board fights
        /// with Max Health only, as every board without the field does.</summary>
        public IReadOnlyDictionary<string, int>? HeroAttributes { get; init; }
        public int HealthMax => Attributes.GetValueOrDefault("HealthMax", Attributes.GetValueOrDefault("Health", 1000));
        public IEnumerable<Card> Items => Cards.Where(c => c.Zone == 0 && c.Type == "Item");
        public IEnumerable<Card> Skills => Cards.Where(c => c.Zone == 1 && c.Type == "Skill");
        /// <summary>Cooler, Stove, Notes on their board socket. The player side records the socket;
        /// for the opponent side decode_ghost_pool.py infers it from the items' Chilled, Heated and
        /// -10% cooldown (-1 when nothing fits, never so far).</summary>
        public IEnumerable<Card> SocketEffects => Cards.Where(c => c.Zone == 3 && c.Type == "SocketEffect"
                                                                && c.Position is >= 0 and <= 9);
    }

    /// <summary>Whether a board is on the training (Trains) or held-out (Evals) side of --eval-from. Without one
    /// (the default) nothing is held out and every board is on both sides: the Season 20 pool is all
    /// newer than any old patch date.</summary>
    public static bool Trains(Board b, string? evalFrom) => evalFrom is null || string.CompareOrdinal(b.Date, evalFrom) < 0;

    public static bool Evals(Board b, string? evalFrom) => evalFrom is null || string.CompareOrdinal(b.Date, evalFrom) >= 0;

    public readonly List<Board> Boards = new();

    /// <summary>Boards whose socket effects sit where they were recorded: the player side of a pool that has
    /// one (the opponent side's were inferred, decode_ghost_pool.py), all of a Season 20 pool, whose
    /// boards are all recorded opponents (convert_pool.py).</summary>
    public bool Placed(Board b) => !_hasPlayerSide || b.Side == "player";
    private bool _hasPlayerSide;

    private readonly Dictionary<int, List<Board>> _byDay = new();

    public static GhostPool Load(string path)
    {
        var pool = new GhostPool();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var board = Parse(JObject.Parse(line));
            pool.Boards.Add(board);
            pool._hasPlayerSide |= board.Side == "player";
            if (!pool._byDay.TryGetValue(board.Day, out var list)) pool._byDay[board.Day] = list = new();
            list.Add(board);
        }
        return pool;
    }

    /// <summary>One line of the JSONL.</summary>
    internal static Board Parse(JObject row)
    {
        var day = (int?)row["day"] ?? 0;
        var key = (string?)row["key"] ?? "";
        var cards = ((JArray)row["cards"]!).Select((c, i) =>
        {
            var card = new Card(Guid.Parse((string)c["id"]!), (string?)c["tier"] ?? "Bronze", (string?)c["ench"] ?? "",
                                (int?)c["pos"] ?? 0, (int?)c["zone"] ?? 0, (string?)c["type"] ?? "Item");
            var gains = (c["gains"] as JObject)?.Properties().ToDictionary(p => p.Name, p => (int)p.Value);
            // A Tiny card's size is on the board, not among what may have grown: the positions of
            // everything beside it depend on it (tools/s20/convert_pool.py --live records it).
            var tiny = (int?)c["live"]?["Tiny"] ?? 0;
            if (gains is null && GainsTable?.Draw(card.Id, day, key, i) is { } drawn) gains = new Dictionary<string, int>(drawn);
            if (tiny > 0) (gains ??= new())[nameof(ECardAttributeType.Tiny)] = 1;
            return card with
            {
                Gains = gains,
                Tags = (c["taught"] as JArray)?.Select(t => Enum.Parse<ECardTag>((string)t!)).ToList(),
                HiddenTags = (c["taughtHidden"] as JArray)?.Select(t => Enum.Parse<EHiddenTag>((string)t!)).ToList(),
            };
        }).ToList();
        var attributes = ((JObject?)row["attrs"])?.Properties()
            .ToDictionary(p => p.Name, p => (int)p.Value) ?? new();
        return new Board((string?)row["hero"] ?? "", day,
                              (string?)row["side"] ?? "", attributes, cards, key)
            {
                Date = ((string?)row["date"] ?? "") is { Length: >= 10 } date ? date[..10] : "",
                HeroAttributes = (row["heroAttrs"] as JObject)?.Properties().ToDictionary(p => p.Name, p => (int)p.Value),
            };
    }

    /// <summary>The boards that pass, as a pool of their own (a train or held-out split).</summary>
    public GhostPool Where(Func<Board, bool> keep)
    {
        var pool = new GhostPool { _hasPlayerSide = _hasPlayerSide };
        foreach (var board in Boards.Where(keep))
        {
            pool.Boards.Add(board);
            if (!pool._byDay.TryGetValue(board.Day, out var list)) pool._byDay[board.Day] = list = new();
            list.Add(board);
        }
        return pool;
    }

    /// <summary>A same-day ghost; past the pool's last day, the latest day it has.</summary>
    public Board Pick(int day, Random rng)
    {
        var available = _byDay.Keys.Where(d => d <= day).DefaultIfEmpty(_byDay.Keys.Min()).Max();
        var list = _byDay[available];
        return list[rng.Next(list.Count)];
    }

    public static Combatant Build(CardRepository repo, Board board, ECombatantId id, string label)
    {
        var combatant = new Combatant
        {
            CombatantId = id,
            Label = label,
            Hero = Enum.TryParse<EHero>(board.Hero, out var hero) ? hero : EHero.Common,
            HealthMax = board.HealthMax,
            Health = board.HealthMax,
        };
        foreach (var (name, value) in board.HeroAttributes ?? new Dictionary<string, int>())
            if (name == nameof(EPlayerAttributeType.HealthRegen)) combatant.Regen = value;
            else if (name == nameof(EPlayerAttributeType.HealthMax)) combatant.HealthMax = combatant.Health = Math.Max(1, value);
            else if (Enum.TryParse<EPlayerAttributeType>(name, out var type)) combatant.Extra[type] = value;
        foreach (var card in board.Items)
        {
            if (!repo.Items.TryGetValue(card.Id, out var template)) continue;
            var socket = (EContainerSocketId)Math.Clamp(card.Position, 0, 9);
            var instance = new CardInstance(template, Enum.Parse<ETier>(card.Tier), Enchantment(card.Enchantment), socket)
                { Owner = combatant };
            Grow(instance, card);
            combatant.HandInventory.AddItem(instance, socket, true);
        }
        foreach (var card in board.SocketEffects)
            if (repo.SocketEffects.TryGetValue(card.Id, out var effect))
                combatant.AddSocketEffect(new CardInstance(effect, Enum.Parse<ETier>(card.Tier), null,
                    (EContainerSocketId)card.Position), (EContainerSocketId)card.Position);
        var skillSlot = 0;
        foreach (var card in board.Skills)
        {
            if (!repo.Skills.TryGetValue(card.Id, out var template)) continue;
            var instance = new CardInstance(template, Enum.Parse<ETier>(card.Tier), null,
                (EContainerSocketId)Math.Min(skillSlot++, 9)) { Owner = combatant };
            Grow(instance, card);
            combatant.Skills.Add(instance);
        }
        // A recorded board's Max Health is the live one, its own player auras in it (Belt, Large Appetites, Pawn Shop...); the
        // engine folds them on top of the side's own, so without heroAttrs' own Max Health (pool-gains, Capture) it is solved here.
        // A pool-gains row from before it wrote Max Health has the live regeneration in heroAttrs: solved too.
        if (board.HeroAttributes?.ContainsKey(nameof(EPlayerAttributeType.HealthMax)) != true)
            SolveOwnBases(combatant, board.Day, board.HealthMax,
                          board.HeroAttributes?.TryGetValue(nameof(EPlayerAttributeType.HealthRegen), out var liveRegen) == true ? liveRegen : null);
        return combatant;
    }

    private static readonly CombatRules InspectRules = new() { BurnDecayIsPercent = true, CritEnabled = true, TempoEnabled = true, MutualKnockoutGoesToPlayer = true };

    /// <summary>
    /// The side's own Max Health (and regeneration, when regen is given) for which its own player auras that the start of a fight
    /// has (not CombatOnly) come to the given values, against an empty opponent. Health is the own Max Health after; a fight
    /// takes it to the full one at its first fold. Nothing is folded for a side without such an aura.
    /// </summary>
    internal static void SolveOwnBases(Combatant side, int day, int healthMax, int? regen)
    {
        var moves = side.BoardCards.Concat(side.Skills).Concat(side.SocketEffects).Any(c => c.GetActiveAuras().Any(a =>
            a.Action is TAuraActionPlayerModifyAttribute { AttributeType: EPlayerAttributeType.HealthMax or EPlayerAttributeType.HealthRegen }));
        side.HealthMax = side.Health = Math.Max(1, healthMax);
        if (regen is { } r) side.Regen = Math.Max(0, r);
        if (!moves) return;
        var nobody = new Combatant
        {
            CombatantId = side.CombatantId == ECombatantId.Player ? ECombatantId.Opponent : ECombatantId.Player,
            Label = "nobody", HealthMax = 1, Health = 1,
        };
        var run = side.CombatantId == ECombatantId.Player
            ? new RunContext { Day = (uint)day, Player = side, Opponent = nobody }
            : new RunContext { Day = (uint)day, Player = nobody, Opponent = side };
        var engine = new CombatEngine(run, InspectRules, 1)
            { AuraFilter = (source, aura) => aura.WorksIn != EEffectWorksIn.CombatOnly && ReferenceEquals(source.Owner, side) };
        for (var pass = 0; pass < 16; pass++)
        {
            engine.FoldAurasForInspection();
            if (!side.MoveBasesToward(healthMax, regen)) break;
        }
        side.Health = side.HealthMax;
        side.AuraExtra.Clear();
        // The fight folds its own; what this fold wrote on the cards is not the card's.
        foreach (var card in side.BoardCards.Concat(side.Skills).Concat(side.SocketEffects))
        {
            card.AuraAttributes.Clear();
            card.ResetTagsToBase();
        }
    }

    /// <summary>A ghost card's run gains on a held card (a board the run starts from, the arena's).</summary>
    internal static Held Grown(Held held, Card card)
    {
        foreach (var (name, delta) in card.Gains ?? new Dictionary<string, int>())
            if (Enum.TryParse<ECardAttributeType>(name, out var type)) held.Add(type, delta);
        foreach (var tag in card.Tags ?? Array.Empty<ECardTag>()) held.Tags.Add(tag);
        return held;
    }

    /// <summary>The card's run gains and taught types on its engine card, as the run's own cards get theirs (Instance).</summary>
    internal static void Grow(CardInstance instance, Card card)
    {
        foreach (var tag in card.Tags ?? Array.Empty<ECardTag>()) instance.BaseTags.Add(tag);
        foreach (var tag in card.HiddenTags ?? Array.Empty<EHiddenTag>()) instance.BaseHiddenTags.Add(tag);
        if (card.Tags is not null || card.HiddenTags is not null) instance.ResetTagsToBase();
        foreach (var (name, delta) in card.Gains ?? new Dictionary<string, int>())
            if (Enum.TryParse<ECardAttributeType>(name, out var type))
            {
                // 0: the card has the attribute, so auras write it (CardInstance.Holds).
                if (delta == 0) instance.Deltas.TryAdd(type, 0);
                instance.Nudge(type, delta);
            }
    }

    /// <summary>A board as one JSONL line of this pool's format, its cards' gains included.</summary>
    public static JObject ToJson(Board board, int seed)
    {
        var row = ToJsonCards(board, seed);
        // The hero's own Max Health and regeneration (Capture): attrs' Max Health is the run's own, not a snapshot's with auras.
        if (board.HeroAttributes is { } own) row["heroAttrs"] = JObject.FromObject(own);
        return row;
    }

    private static JObject ToJsonCards(Board board, int seed) => new()
    {
        ["hero"] = board.Hero, ["day"] = board.Day, ["side"] = board.Side, ["key"] = $"sim:{seed}:{board.Day}",
        ["attrs"] = JObject.FromObject(board.Attributes),
        ["cards"] = new JArray(board.Cards.Select(c =>
        {
            var o = new JObject { ["id"] = c.Id.ToString(), ["tier"] = c.Tier, ["ench"] = c.Enchantment, ["type"] = c.Type,
                                  ["pos"] = c.Position, ["zone"] = c.Zone };
            o["gains"] = JObject.FromObject(c.Gains ?? new Dictionary<string, int>());
            return o;
        })),
    };

    internal static EEnchantmentType? Enchantment(string name)
        => !string.IsNullOrEmpty(name) && Enum.TryParse<EEnchantmentType>(name, out var e) ? e : null;
}
