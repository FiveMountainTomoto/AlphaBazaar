using BazaarGameShared.Domain.Core.Types;
namespace BazaarSandbox.RunSim;

/// <summary>Per-card run gains for the lineup reader, never in the cached template encoder.
/// 12 familiar attributes, Lifesteal/Freeze/Slow, then combat-read Custom_0..3 gains.
/// Cooldown is the effective change in milliseconds, as in EnvServer's existing input.</summary>
public static class BattleFeatures
{
    public const int Count = 19;
    private static readonly (ECardAttributeType Type, float Scale)[] Columns = {
        (ECardAttributeType.CooldownMax, 10000), (ECardAttributeType.DamageAmount, 100),
        (ECardAttributeType.ShieldApplyAmount, 100), (ECardAttributeType.HealAmount, 100),
        (ECardAttributeType.BurnApplyAmount, 20), (ECardAttributeType.PoisonApplyAmount, 20),
        (ECardAttributeType.RegenApplyAmount, 20), (ECardAttributeType.Multicast, 3),
        (ECardAttributeType.AmmoMax, 6), (ECardAttributeType.HasteAmount, 3000),
        (ECardAttributeType.ChargeAmount, 3000), (ECardAttributeType.CritChance, 100),
        (ECardAttributeType.Lifesteal, 100), (ECardAttributeType.FreezeAmount, 3000),
        (ECardAttributeType.SlowAmount, 3000),
    };
    public static float[] Of(Held h)
    {
        var x = new float[Count];
        for (var i = 0; i < Columns.Length; i++) x[i] = h.Gain(Columns[i].Type) / Columns[i].Scale;
        x[0] = EnvServer.Encoder.CooldownGain(h.Card, h.Tier, h.Gains) / 10000f;
        var counter = h.Card.Name == "Spider Fern" ? 3
            : h.Card.Name is "Augmented Weaponry" or "Augmented Defenses" or "Langxian" or "Inexorable" ? 1 : -1;
        if (counter >= 0) x[15 + counter] = h.Gain(Enum.Parse<ECardAttributeType>($"Custom_{counter}")) / 20f;
        return x;
    }
    public static float[] Of(GhostPool.Card c, RunData data) => data.Cards.TryGetValue(c.Id, out var card)
        ? Of(GhostPool.Grown(new Held { Card = card, Tier = c.Tier }, c)) : new float[Count];
}
