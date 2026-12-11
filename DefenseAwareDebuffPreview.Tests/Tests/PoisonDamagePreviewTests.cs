using System.Reflection;
using DefenseAwareDebuffPreview.Api;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.ValueProps;
using TestTheSpire;
using Xunit;

namespace DefenseAwareDebuffPreview.Tests.Cases;

public sealed class PoisonDamagePreviewTests : CombatTestSuite
{
    protected override void ConfigureBattle(CombatTestBattleBuilder battle) =>
        battle
            .Player<Ironclad>()
            .AddEnemy<BigDummy>()
            .WithSeed("defense-aware-debuff-preview");

    [Fact]
    public async Task Buffer_is_included_without_being_consumed_by_preview()
    {
        await ExecuteTrackedAction();
        await ApplyPower<PoisonPower>(EnemyAt(0), 10);
        await ApplyPower<BufferPower>(EnemyAt(0), 1);

        PoisonPower poison = Assert.IsType<PoisonPower>(EnemyAt(0).GetPower<PoisonPower>());
        BufferPower buffer = Assert.IsType<BufferPower>(EnemyAt(0).GetPower<BufferPower>());
        int hpBefore = EnemyAt(0).CurrentHp;

        Assert.Equal(VanillaPoisonChecksBuffer ? 0 : 10, poison.CalculateTotalDamageNextTurn());
        Assert.Equal(0, CalculateDefenseAwarePreview(poison));
        Assert.Equal(1, buffer.Amount);
        Assert.Equal(hpBefore, EnemyAt(0).CurrentHp);

        await EndTurn();

        Assert.Equal(hpBefore, EnemyAt(0).CurrentHp);
    }

    [Fact]
    public async Task Intangible_caps_the_preview_and_actual_poison_damage()
    {
        await ExecuteTrackedAction();
        await ApplyPower<PoisonPower>(EnemyAt(0), 10);
        await ApplyPower<IntangiblePower>(EnemyAt(0), 1);

        PoisonPower poison = Assert.IsType<PoisonPower>(EnemyAt(0).GetPower<PoisonPower>());
        int hpBefore = EnemyAt(0).CurrentHp;

        Assert.Equal(1, poison.CalculateTotalDamageNextTurn());
        Assert.Equal(1, CalculateDefenseAwarePreview(poison));

        await EndTurn();

        Assert.Equal(hpBefore - 1, EnemyAt(0).CurrentHp);
    }

    [Fact]
    public async Task Multiple_hits_simulate_consumable_defenses_in_order()
    {
        await ExecuteTrackedAction();
        await ApplyPower<PoisonPower>(EnemyAt(0), 3);
        await ApplyPower<BufferPower>(EnemyAt(0), 1);
        await ApplyPower<AccelerantPower>(Player.Creature, 1);

        PoisonPower poison = Assert.IsType<PoisonPower>(EnemyAt(0).GetPower<PoisonPower>());
        int hpBefore = EnemyAt(0).CurrentHp;

        Assert.Equal(VanillaPoisonChecksBuffer ? 0 : 5, poison.CalculateTotalDamageNextTurn());
        Assert.Equal(2, CalculateDefenseAwarePreview(poison));
        Assert.Equal(1, EnemyAt(0).GetPower<BufferPower>()?.Amount);

        await EndTurn();

        Assert.Equal(hpBefore - 2, EnemyAt(0).CurrentHp);
    }

    [Fact]
    public async Task Preview_uses_hardened_shell_reset_at_next_side_turn_start()
    {
        await ExecuteTrackedAction();
        await ApplyPower<HardenedShellPower>(EnemyAt(0), 20);
        await CreatureCmd.Damage(
            new ThrowingPlayerChoiceContext(),
            EnemyAt(0),
            15m,
            ValueProp.Unblockable | ValueProp.Unpowered,
            null,
            null);
        await ApplyPower<PoisonPower>(EnemyAt(0), 30);

        HardenedShellPower shell = Assert.IsType<HardenedShellPower>(
            EnemyAt(0).GetPower<HardenedShellPower>());
        PoisonPower poison = Assert.IsType<PoisonPower>(EnemyAt(0).GetPower<PoisonPower>());
        int hpBeforePoison = EnemyAt(0).CurrentHp;

        Assert.Equal(5, shell.DisplayAmount);
        Assert.Equal(20, shell.Amount);
        Assert.Equal(20, CalculateDefenseAwarePreview(poison));
        Assert.Equal(20, CalculateHealthBarScopedPreview(poison));
        AssertHealthBarDrawsPoisonDamage(EnemyAt(0), 20);
        Assert.Equal(5, shell.DisplayAmount);
        Assert.Equal(hpBeforePoison, EnemyAt(0).CurrentHp);

        await EndTurn();

        Assert.Equal(hpBeforePoison - 20, EnemyAt(0).CurrentHp);
    }

    [Fact]
    public async Task Poison_model_preview_is_replaced_only_inside_health_bar_scope()
    {
        await ExecuteTrackedAction();
        await ApplyPower<PoisonPower>(EnemyAt(0), 10);
        await ApplyPower<BufferPower>(EnemyAt(0), 1);
        await ApplyPower<AccelerantPower>(Player.Creature, 1);

        PoisonPower poison = Assert.IsType<PoisonPower>(EnemyAt(0).GetPower<PoisonPower>());
        int hpBefore = EnemyAt(0).CurrentHp;

        Assert.Equal(VanillaPoisonChecksBuffer ? 0 : 19, poison.CalculateTotalDamageNextTurn());
        Assert.Equal(9, CalculateHealthBarScopedPreview(poison));
        Assert.Equal(VanillaPoisonChecksBuffer ? 0 : 19, poison.CalculateTotalDamageNextTurn());
        Assert.Equal(1, EnemyAt(0).GetPower<BufferPower>()?.Amount);
        Assert.Equal(hpBefore, EnemyAt(0).CurrentHp);
    }

    private static bool VanillaPoisonChecksBuffer =>
        typeof(PoisonPower).Assembly.GetType("MegaCrit.Sts2.Core.Entities.Creatures.DamagePreviewTiming") is not null;

    private async Task ExecuteTrackedAction() =>
        await Play(await AddToHand<StrikeIronclad>(), EnemyAt(0));

    private static int CalculateHealthBarScopedPreview(PoisonPower poison)
    {
        Type scopeType = typeof(MainFile).Assembly.GetType(
            "DefenseAwareDebuffPreview.Patches.PoisonHealthBarPreviewScopePatch")
            ?? throw new InvalidOperationException("Poison health-bar preview scope patch was not found.");
        MethodInfo enterScope = scopeType.GetMethod(
            "EnterPreviewScope",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Poison preview scope entry method was not found.");
        MethodInfo exitScope = scopeType.GetMethod(
            "ExitPreviewScope",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Poison preview scope exit method was not found.");

        enterScope.Invoke(null, null);
        try
        {
            return poison.CalculateTotalDamageNextTurn();
        }
        finally
        {
            exitScope.Invoke(null, new object?[] { null });
        }
    }

    private static void AssertHealthBarDrawsPoisonDamage(
        MegaCrit.Sts2.Core.Entities.Creatures.Creature target,
        int expectedDamage)
    {
        using var healthBar = new NHealthBar();
        using var hpForegroundContainer = new Control { Size = new Vector2(300f, 20f) };
        using var hpForeground = new Control();
        using var poisonForeground = new NinePatchRect();
        using var doomForeground = new Control();
        FieldInfo hpForegroundField = typeof(NHealthBar).GetField(
            "_hpForeground",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("NHealthBar HP foreground field was not found.");
        PropertyInfo maxFgWidthProperty = typeof(NHealthBar).GetProperty(
            "MaxFgWidth",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("NHealthBar maximum foreground width was not found.");
        MethodInfo getFgWidth = typeof(NHealthBar).GetMethod(
            "GetFgWidth",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(int)])
            ?? throw new InvalidOperationException("NHealthBar foreground width method was not found.");
        MethodInfo refreshForeground = typeof(NHealthBar).GetMethod(
            "RefreshForeground",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("NHealthBar foreground refresh method was not found.");

        SetPrivateField(healthBar, "_creature", target);
        SetPrivateField(healthBar, "_hpForegroundContainer", hpForegroundContainer);
        hpForegroundField.SetValue(healthBar, hpForeground);
        SetPrivateField(healthBar, "_poisonForeground", poisonForeground);
        SetPrivateField(healthBar, "_doomForeground", doomForeground);
        refreshForeground.Invoke(healthBar, null);

        float maxFgWidth = Assert.IsType<float>(maxFgWidthProperty.GetValue(healthBar));
        float remainingHpWidth = Assert.IsType<float>(getFgWidth.Invoke(
            healthBar,
            [target.CurrentHp - expectedDamage]));

        Assert.Equal(remainingHpWidth - maxFgWidth, hpForeground.OffsetRight, 3);
    }

    private static void SetPrivateField<TValue>(
        NHealthBar healthBar,
        string name,
        TValue value)
    {
        FieldInfo field = typeof(NHealthBar).GetField(
            name,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"NHealthBar field '{name}' was not found.");
        field.SetValue(healthBar, value);
    }

    private static int CalculateDefenseAwarePreview(PoisonPower poison)
    {
        var combatState = poison.Owner.CombatState
            ?? throw new InvalidOperationException("Poison preview test requires combat state.");
        int triggerCount = Math.Min(
            poison.Amount,
            1 + combatState
                .GetOpponentsOf(poison.Owner)
                .Where(creature => creature.IsAlive)
                .Sum(creature => creature.GetPowerAmount<AccelerantPower>()));

        Assert.True(DamageDebuffPreviewApi.TryCalculateTotalHpLoss(
            poison.Owner,
            Enumerable.Range(0, triggerCount)
                .Select(index => (decimal)(poison.Amount - index)),
            ValueProp.Unblockable | ValueProp.Unpowered,
            out int hpLoss,
            DamagePreviewBlockTiming.AfterNextSideTurnStart));

        return hpLoss;
    }
}
