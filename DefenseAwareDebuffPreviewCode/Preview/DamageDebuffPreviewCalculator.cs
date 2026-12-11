using System.Collections.ObjectModel;
using DefenseAwareDebuffPreview.Api;
using DefenseAwareDebuffPreview.Compatibility;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.ValueProps;

namespace DefenseAwareDebuffPreview.Preview;

/// <summary>
/// Side-effect-free damage simulation for debuffs that deal one or more hits.
/// The calculation follows the same damage, pre-block redirection, and HP-loss hooks
/// as CreatureCmd.Damage, but never consumes block, powers, relic counters, or HP.
/// </summary>
public static class DamageDebuffPreviewCalculator
{
    public static int CalculateTotalHpLoss(
        Creature target,
        IEnumerable<decimal> baseDamagePerHit,
        ValueProp props,
        Creature? dealer = null,
        CardModel? cardSource = null,
        CardPlay? cardPlay = null) =>
        CalculateTotalHpLoss(
            target,
            baseDamagePerHit,
            props,
            DamagePreviewBlockTiming.Current,
            dealer,
            cardSource,
            cardPlay);

    public static int CalculateTotalHpLoss(
        Creature target,
        IEnumerable<decimal> baseDamagePerHit,
        ValueProp props,
        DamagePreviewBlockTiming blockTiming,
        Creature? dealer = null,
        CardModel? cardSource = null,
        CardPlay? cardPlay = null)
    {
        var source = new object();
        return CalculateBySourceCore(
                target,
                [new DamagePreviewSource<object>(
                    source,
                    baseDamagePerHit,
                    props,
                    dealer,
                    cardSource,
                    cardPlay)],
                blockTiming,
                ReferenceEqualityComparer.Instance)
            .TotalHpLoss;
    }

    internal static DamagePreviewResult<TSource> CalculateBySourceCore<TSource>(
        Creature target,
        IEnumerable<DamagePreviewSource<TSource>> sources,
        DamagePreviewBlockTiming blockTiming,
        IEqualityComparer<TSource>? sourceComparer)
        where TSource : notnull
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(sources);

        var combatState = target.CombatState
            ?? throw new InvalidOperationException("Damage previews require a creature in combat.");
        var runState = combatState.RunState;
        var listeners = runState.IterateHookListeners(combatState).ToList();
        var defenses = new PreviewDefenseState(
            listeners,
            target,
            blockTiming is DamagePreviewBlockTiming.AfterAutomaticClear
                or DamagePreviewBlockTiming.AfterNextSideTurnStart);
        Creature blockOwner = target.PetOwner?.Creature ?? target;
        decimal remainingBlock = GetInitialBlock(combatState, blockOwner, blockTiming);
        int remainingHp = target.CurrentHp;
        int totalHpLoss = 0;
        var hpLossBySource = new Dictionary<TSource, int>(sourceComparer);
        var preBlockReceiverHp = new Dictionary<Creature, int>(ReferenceEqualityComparer.Instance);

        foreach (DamagePreviewSource<TSource> source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(source.Source);
            ArgumentNullException.ThrowIfNull(source.BaseDamagePerHit);
            hpLossBySource.TryAdd(source.Source, 0);

            foreach (decimal baseDamage in source.BaseDamagePerHit)
            {
                if (remainingHp <= 0)
                {
                    break;
                }

                decimal damage = HookCompatibility.ModifyDamage(
                    runState,
                    combatState,
                    target,
                    source.Dealer,
                    baseDamage,
                    source.Props,
                    source.CardSource,
                    source.CardPlay,
                    ModifyDamageHookType.All,
                    CardPreviewMode.None,
                    out _);

                damage = ApplyPreBlockRedirect(
                    combatState,
                    target,
                    damage,
                    source.Props,
                    source.Dealer,
                    preBlockReceiverHp);

                decimal blockedDamage = source.Props.HasFlag(ValueProp.Unblockable)
                    ? 0m
                    : Math.Min(remainingBlock, damage);
                remainingBlock = Math.Max(0m, remainingBlock - (int)blockedDamage);

                decimal hpLoss = Math.Max(damage - blockedDamage, 0m);
                hpLoss = defenses.ModifyBeforeOsty(
                    target,
                    hpLoss,
                    source.Props,
                    source.Dealer,
                    source.CardSource);

                Creature hpLossTarget = Hook.ModifyUnblockedDamageTarget(
                    combatState,
                    target,
                    hpLoss,
                    source.Props,
                    source.Dealer);

                hpLoss = defenses.ModifyAfterOsty(
                    hpLossTarget,
                    hpLoss,
                    source.Props,
                    source.Dealer,
                    source.CardSource);
                int resolvedHpLoss = (int)Math.Clamp(hpLoss, 0m, 999999999m);

                // NHealthBar previews HP that will disappear, not overkill damage.
                int lossFromOriginalTarget = hpLossTarget == target
                    ? Math.Min(resolvedHpLoss, remainingHp)
                    : 0;

                hpLossBySource[source.Source] += lossFromOriginalTarget;
                totalHpLoss += lossFromOriginalTarget;
                remainingHp -= lossFromOriginalTarget;
                defenses.AfterHitResolved(hpLossTarget, resolvedHpLoss);
            }

            if (remainingHp <= 0)
            {
                break;
            }
        }

        return new DamagePreviewResult<TSource>(
            totalHpLoss,
            new ReadOnlyDictionary<TSource, int>(hpLossBySource));
    }

    private static decimal ApplyPreBlockRedirect(
        ICombatState combatState,
        Creature target,
        decimal damage,
        ValueProp props,
        Creature? dealer,
        Dictionary<Creature, int> receiverHp)
    {
        Creature? receiver = HookCompatibility.ModifyPreBlockDamageTarget(
            combatState,
            target,
            damage,
            props,
            dealer);
        if (receiver is null)
        {
            return damage;
        }

        if (!receiverHp.TryGetValue(receiver, out int currentHp))
        {
            currentHp = receiver.CurrentHp;
        }

        // Wuppy's hook checks live HP. A receiver already defeated in the preview stops intercepting.
        if (currentHp <= 0)
        {
            return damage;
        }

        // Creature.LoseHpInternal clamps to whole HP and reports only the overkill.
        int resolvedDamage = (int)Math.Clamp(damage, 0m, 999999999m);
        receiverHp[receiver] = Math.Max(currentHp - resolvedDamage, 0);
        return Math.Max(resolvedDamage - currentHp, 0);
    }

    private static decimal GetInitialBlock(
        ICombatState combatState,
        Creature blockOwner,
        DamagePreviewBlockTiming blockTiming) =>
        blockTiming switch
        {
            DamagePreviewBlockTiming.Current => blockOwner.Block,
            DamagePreviewBlockTiming.AfterAutomaticClear => Hook.ShouldClearBlock(
                combatState,
                blockOwner,
                out _) ? 0m : blockOwner.Block,
            DamagePreviewBlockTiming.AfterNextSideTurnStart => Hook.ShouldClearBlock(
                combatState,
                blockOwner,
                out _) ? 0m : blockOwner.Block,
            _ => throw new ArgumentOutOfRangeException(
                nameof(blockTiming),
                blockTiming,
                "Unknown damage preview block timing."),
        };

    private sealed class PreviewDefenseState
    {
        private readonly IReadOnlyList<AbstractModel> _listeners;
        private readonly HpLossPreviewHooks _hooks;
        private readonly Dictionary<BufferPower, int> _bufferCharges = new();
        private readonly Dictionary<SlipperyPower, int> _slipperyCharges = new();
        private readonly Dictionary<HardenedShellPower, decimal> _hardenedShellRemaining = new();
        private readonly Dictionary<BeatingRemnant, decimal> _beatingRemnantRemaining = new();

        public PreviewDefenseState(
            IReadOnlyList<AbstractModel> listeners,
            Creature target,
            bool resetTurnBasedDefenses)
        {
            _listeners = listeners;
            _hooks = resetTurnBasedDefenses ? HpLossPreviewHooks.NextTurn : HpLossPreviewHooks.Current;

            foreach (AbstractModel listener in listeners)
            {
                switch (listener)
                {
                    case BufferPower buffer when buffer.Owner == target:
                        _bufferCharges[buffer] = buffer.Amount;
                        break;
                    case SlipperyPower slippery when slippery.Owner == target:
                        _slipperyCharges[slippery] = slippery.Amount;
                        break;
                    case HardenedShellPower shell when shell.Owner == target:
                        _hardenedShellRemaining[shell] = Math.Max(
                            0m,
                            resetTurnBasedDefenses ? shell.Amount : shell.DisplayAmount);
                        break;
                    case BeatingRemnant remnant when remnant.Owner.Creature == target:
                        _beatingRemnantRemaining[remnant] = Math.Max(
                            0m,
                            resetTurnBasedDefenses
                                ? remnant.DynamicVars["MaxHpLoss"].BaseValue
                                : _hooks.AfterOsty(
                                    remnant,
                                    target,
                                    decimal.MaxValue,
                                    ValueProp.Unpowered,
                                    null,
                                    null));
                        break;
                }
            }
        }

        public decimal ModifyBeforeOsty(
            Creature target,
            decimal amount,
            ValueProp props,
            Creature? dealer,
            CardModel? cardSource)
        {
            foreach (AbstractModel listener in _listeners)
            {
                amount = _hooks.BeforeOsty(
                    listener,
                    target,
                    amount,
                    props,
                    dealer,
                    cardSource);
            }

            foreach (AbstractModel listener in _listeners)
            {
                if (listener is HardenedShellPower shell &&
                    _hardenedShellRemaining.TryGetValue(shell, out decimal remaining))
                {
                    amount = Math.Min(amount, remaining);
                    continue;
                }

                amount = _hooks.BeforeOstyLate(
                    listener,
                    target,
                    amount,
                    props,
                    dealer,
                    cardSource);
            }

            return amount;
        }

        public decimal ModifyAfterOsty(
            Creature target,
            decimal amount,
            ValueProp props,
            Creature? dealer,
            CardModel? cardSource)
        {
            foreach (AbstractModel listener in _listeners)
            {
                if (listener is SlipperyPower slippery &&
                    _slipperyCharges.TryGetValue(slippery, out int charges))
                {
                    if (charges > 0)
                    {
                        amount = _hooks.AfterOsty(
                            slippery,
                            target,
                            amount,
                            props,
                            dealer,
                            cardSource);
                    }
                    continue;
                }

                if (listener is BeatingRemnant remnant &&
                    _beatingRemnantRemaining.TryGetValue(remnant, out decimal remaining))
                {
                    amount = Math.Min(amount, remaining);
                    continue;
                }

                amount = _hooks.AfterOsty(
                    listener,
                    target,
                    amount,
                    props,
                    dealer,
                    cardSource);
            }

            foreach (AbstractModel listener in _listeners)
            {
                if (listener is BufferPower buffer &&
                    _bufferCharges.TryGetValue(buffer, out int charges))
                {
                    if (charges > 0)
                    {
                        decimal modified = _hooks.AfterOstyLate(
                            buffer,
                            target,
                            amount,
                            props,
                            dealer,
                            cardSource);

                        if (decimal.Truncate(modified) != decimal.Truncate(amount))
                        {
                            _bufferCharges[buffer] = charges - 1;
                        }

                        amount = modified;
                    }
                    continue;
                }

                amount = _hooks.AfterOstyLate(
                    listener,
                    target,
                    amount,
                    props,
                    dealer,
                    cardSource);
            }

            return amount;
        }

        public void AfterHitResolved(Creature target, int hpLoss)
        {
            if (hpLoss <= 0)
            {
                return;
            }

            foreach (SlipperyPower slippery in _slipperyCharges.Keys.ToArray())
            {
                if (slippery.Owner == target && _slipperyCharges[slippery] > 0)
                {
                    _slipperyCharges[slippery]--;
                }
            }

            foreach (HardenedShellPower shell in _hardenedShellRemaining.Keys.ToArray())
            {
                if (shell.Owner == target)
                {
                    _hardenedShellRemaining[shell] = Math.Max(
                        0m,
                        _hardenedShellRemaining[shell] - hpLoss);
                }
            }

            foreach (BeatingRemnant remnant in _beatingRemnantRemaining.Keys.ToArray())
            {
                if (remnant.Owner.Creature == target)
                {
                    _beatingRemnantRemaining[remnant] = Math.Max(
                        0m,
                        _beatingRemnantRemaining[remnant] - hpLoss);
                }
            }
        }
    }
}
