using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Interfaces;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Cards.Skill;
using BazaarGameShared.Domain.Core.Types;

namespace BazaarSandbox.Runtime;

public static class TierResolver
{
    /// <summary>game_modes.StandardPrices: table name -> size -> tier -> price, set when a repository loads. A card's
    /// printed value is not in its tiers: the server's cards carry the table's (97.6% of the S20 pool's 175,456 fight-start
    /// SellPrices, the rest run gains), and Long-term Investments, Abacus or Heirlooms read it in a fight.</summary>
    public static Newtonsoft.Json.Linq.JObject? StandardPrices { get; set; }

    /// <summary>The price the tiers list, inherited like every other attribute (merged: this tier and those below it), else
    /// the table's (as RunData.SellPrice, also for a Tiny card: its printed size). Only the tier's own listing was asked
    /// before, so a price a lower tier lists went to the table at the tiers above it: Catalyst, Chunk of Lead, Safe, Pinata,
    /// Raffle Ticket and the crystals list SellPrice 0 at their first tier and sold for the table's 2-16 from Silver on, where
    /// live they sell for 0 (S20 pool: Catalyst Gold 97 of 114 copies at 0, the rest run gains; Chunk of Lead Gold 10 of 10;
    /// Mystery Flavor Legendary 39 of 45); Red Envelope and Red Piggles A list BuyPrice 0.</summary>
    private static void Price(Dictionary<ECardAttributeType, int> merged, TCardBase template, ETier tier)
    {
        if (template is not (TCardItem or TCardSkill)) return;
        foreach (var (type, name) in new[] { (ECardAttributeType.BuyPrice, "BuyPrices"), (ECardAttributeType.SellPrice, "SellPrices") })
        {
            if (merged.ContainsKey(type)) continue;
            var table = template is TCardSkill ? "Skill" : "Item";
            var size = template is TCardSkill ? "Medium" : template.Size.ToString();
            if ((int?)StandardPrices?[table + name]?[size]?[tier.ToString()] is { } price) merged[type] = price;
        }
    }

    private static readonly ETier[] Order =
        { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary };

    /// <summary>
    /// Tier attribute blocks are inherited: a higher tier only lists the keys it
    /// overrides. Merging along the tier order is mandatory before reading any
    /// value, otherwise every non-starting tier looks like it lost its cooldown.
    /// </summary>
    public static Dictionary<ECardAttributeType, int> Resolve(
        TCardBase template, ETier tier, EEnchantmentType? enchantment)
    {
        var merged = new Dictionary<ECardAttributeType, int>();
        foreach (var step in Order)
        {
            if (((IHasTierData)template).Tiers.TryGetValue(step, out var data))
                foreach (var (key, value) in data.Attributes)
                    merged[key] = value;
            if (step == tier) break;
        }
        Price(merged, template, tier);

        if (enchantment is { } e && template is TCardItem { Enchantments: { } map }
            && map.TryGetValue(e, out var enchant))
            foreach (var (key, value) in enchant.Attributes)
                merged[key] = value;

        return merged;
    }
}
