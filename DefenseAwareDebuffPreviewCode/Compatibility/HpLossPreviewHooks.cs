using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;

namespace DefenseAwareDebuffPreview.Compatibility;

internal sealed class HpLossPreviewHooks
{
    internal delegate decimal Modifier(AbstractModel model, Creature target, decimal amount,
        ValueProp props, Creature? dealer, CardModel? cardSource);

    public static readonly HpLossPreviewHooks Current = new(false);
    public static readonly HpLossPreviewHooks NextTurn = new(true);

    public Modifier BeforeOsty { get; }
    public Modifier BeforeOstyLate { get; }
    public Modifier AfterOsty { get; }
    public Modifier AfterOstyLate { get; }

    private HpLossPreviewHooks(bool nextTurn)
    {
        BeforeOsty = Bind(nameof(AbstractModel.ModifyHpLostBeforeOsty), nextTurn);
        BeforeOstyLate = Bind(nameof(AbstractModel.ModifyHpLostBeforeOstyLate), nextTurn);
        AfterOsty = Bind(nameof(AbstractModel.ModifyHpLostAfterOsty), nextTurn);
        AfterOstyLate = Bind(nameof(AbstractModel.ModifyHpLostAfterOstyLate), nextTurn);
    }

    private static Modifier Bind(string name, bool nextTurn)
    {
        var method = typeof(AbstractModel).GetMethod(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException(typeof(AbstractModel).FullName, name);
        return method.GetParameters().Length == 5
            ? method.CreateDelegate<Modifier>()
            : BindTimed(method, nextTurn);
    }

    private delegate decimal TimedModifier(AbstractModel model, Creature target, decimal amount,
        ValueProp props, Creature? dealer, CardModel? cardSource, DamagePreviewTiming timing);

    // Older games have no DamagePreviewTiming type. Resolve it only on the 0.115 path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Modifier BindTimed(MethodInfo method, bool nextTurn)
    {
        var modify = method.CreateDelegate<TimedModifier>();
        var timing = nextTurn ? DamagePreviewTiming.Poison : DamagePreviewTiming.Immediate;
        return (model, target, amount, props, dealer, cardSource) =>
            modify(model, target, amount, props, dealer, cardSource, timing);
    }
}
