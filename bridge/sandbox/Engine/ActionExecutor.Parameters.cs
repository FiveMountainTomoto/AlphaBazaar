using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.Actions;

namespace BazaarSandbox.Engine;

public static partial class ActionExecutor
{
    // Runtime selection and param-coverage share this map: a declared consumer
    // cannot pass the audit while the action reads an unrelated count attribute.
    internal static readonly IReadOnlyDictionary<Type, ECardAttributeType> TargetParameters =
        new Dictionary<Type, ECardAttributeType>
        {
            [typeof(TActionCardCharge)] = ECardAttributeType.ChargeTargets,
            [typeof(TActionCardHaste)] = ECardAttributeType.HasteTargets,
            [typeof(TActionCardSlow)] = ECardAttributeType.SlowTargets,
            [typeof(TActionCardFreeze)] = ECardAttributeType.FreezeTargets,
            [typeof(TActionCardReload)] = ECardAttributeType.ReloadTargets,
            [typeof(TActionCardDisable)] = ECardAttributeType.DisableTargets,
            [typeof(TActionCardDestroy)] = ECardAttributeType.DestroyTargets,
            [typeof(TActionCardTransform)] = ECardAttributeType.TransformTargets,
            [typeof(TActionCardEnchant)] = ECardAttributeType.EnchantTargets,
            [typeof(TActionCardEnchantRandom)] = ECardAttributeType.EnchantTargets,
            [typeof(TActionCardEnchantRemove)] = ECardAttributeType.EnchantRemoveTargets,
            [typeof(TActionCardFlyingStart)] = ECardAttributeType.FlyingTargets,
            [typeof(TActionCardFlyingStop)] = ECardAttributeType.FlyingTargets,
            [typeof(TActionCardFlyingToggle)] = ECardAttributeType.FlyingTargets,
            [typeof(TActionCardForceUse)] = ECardAttributeType.ForceUseTargets,
            [typeof(TActionCardUpgrade)] = ECardAttributeType.UpgradeTargets,
        };

    private static ECardAttributeType? CountAttribute(ITAction action)
        => TargetParameters.TryGetValue(action.GetType(), out var attribute) ? attribute : null;

    // Key determinant values separately so a new duration value cannot silently
    // inherit a claim of support for UntilEndOfCombat. These declarations sit
    // beside the executor; TCombatDuration is implemented in its mutation paths.
    internal static string? DurationConsumption(string action, string duration) => (action, duration) switch
    {
        ("TActionCardModifyAttribute" or "TActionPlayerModifyAttribute", "TCombatDuration")
            => "yes: applied delta; ordered frame-start expiry; normal attribute notifications",
        ("TActionCardModifyAttribute" or "TActionPlayerModifyAttribute"
            or "TActionCardEnchant" or "TActionCardEnchantRandom", "TDeterminantDuration/UntilEndOfDay"
            or "TDeterminantDuration/UntilEndOfHour")
            => "run only: Lapsing/RunTemporaries; combat copy is discarded after fight",
        ("TActionCardModifyAttribute" or "TActionPlayerModifyAttribute"
            or "TActionCardEnchant" or "TActionCardEnchantRandom" or "TActionCardEnchantRemove"
            or "TActionCardTransform" or "TActionPlayerRegenApply", "TDeterminantDuration/UntilEndOfCombat")
            => "yes: combat copy/pool only; never retained in FightKept",
        ("TActionCardTransformDestroyed", "TDeterminantDuration/UntilEndOfCombat")
            => "explicit exclusion: action itself unsupported (reported by Coverage); no effect to expire",
        ("TActionCardModifyAttribute" or "TActionPlayerModifyAttribute"
            or "TActionCardEnchant" or "TActionCardEnchantRandom" or "TActionCardEnchantRemove"
            or "TActionCardTransform" or "TActionCardTransformDestroyed" or "TActionPlayerRegenApply"
            or "TActionCardFlyingStart", "null")
            => "no timer requested; existing permanent/action-specific semantics",
        _ => null,
    };
}
