using System.Numerics;
using AEAssist4.CombatRoutine.Contracts;
using AEAssist4.Framework.MemApi;
using AEAssist4.Jobs;
using AEAssist4.Jobs.BlackMage;
using AEAssist4.Simulation;
using AEAssist4.Simulation.Caster;
using Xunit;

namespace AEAssist4.CombatRoutine.Tests;

/// <summary>
/// 模拟世界读条/滑步/移动打断统计（<see cref="SimulatedCombatWorld.CastStarts"/> 等）
/// 以及职业无关法系副本驱动器（<see cref="CasterEncounterDriver"/>）的宿主单元测试。
/// </summary>
public sealed class SimulatedCasterMovementTests
{
    private const ulong BossId = 10;

    [Fact]
    public void WorldCastTelemetryTracksCompletionSlidecastAndMovementInterruption()
    {
        var world = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));

        // 1. 读条中途在滑步窗外移动 → 记录一次移动打断及白费的已读条时长。
        var start1 = world.TryUseAction(BlackMageActions.Fire.CanonicalId, NativeActionKind.Action, ResolvedActionTarget.ForObjectId(BossId));
        Assert.True(start1.Succeeded, start1.FailureReason);
        Assert.Equal(1, world.CastStarts);

        world.Advance(600);
        world.SetPlayer(world.Player with { IsMoving = true });

        Assert.Equal(0u, world.CastingActionId);
        Assert.Equal(1, world.CastInterruptions);
        Assert.Equal(1, world.MovementCastInterruptions);
        Assert.True(world.CastCancelledMs >= 500, $"Expected CastCancelledMs >= 500, got {world.CastCancelledMs}.");

        // 2. 停步重新起读条，进入最后 500ms 滑步窗后移动 → 顺利完成并计一次滑步完成。
        world.SetPlayer(world.Player with { IsMoving = false });
        world.Advance(100);
        var start2 = world.TryUseAction(BlackMageActions.Fire.CanonicalId, NativeActionKind.Action, ResolvedActionTarget.ForObjectId(BossId));
        Assert.True(start2.Succeeded, start2.FailureReason);

        var castMs = world.CastTotalMs ?? 2_500;
        world.Advance(Math.Max(0, castMs - 400));
        world.SetPlayer(world.Player with { IsMoving = true });
        world.Advance(600);

        Assert.Equal(2, world.CastStarts);
        Assert.Equal(1, world.CastCompletions);
        Assert.Equal(1, world.SlidecastCompletions);
        Assert.Equal(0.5, world.CastCompletionRate, precision: 4);
    }

    [Fact]
    public void CasterDriverGreedsHardcastAndSlidecastsToSafeSpotWithoutInterruption()
    {
        var world = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        // 安全点距离 6m（需要 1.0s 跑动），预警时间 4.0s，足够先贪完一发读条并在最后 450ms 滑步起步。
        var scenario = new CasterEncounterScenario("slidecast-dodge")
        {
            UseSlidecast = true,
            SlidecastLeadMs = 450,
            ReactionDelayMs = 0,
            DodgeSafetyMarginMs = 200,
            DodgeWindows = [new(0, 4_000, new Vector3(6f, 0f, -15f))]
        };
        var driver = new CasterEncounterDriver(world, scenario);

        var cast = world.TryUseAction(BlackMageActions.Fire.CanonicalId, NativeActionKind.Action, ResolvedActionTarget.ForObjectId(BossId));
        Assert.True(cast.Succeeded, cast.FailureReason);

        // 推进整个 4.2s 窗口：读条应通过滑步顺利完成（0 移动打断），并在判定截止前到达安全点。
        for (var i = 0; i < 42; i++)
        {
            world.Advance(100);
            driver.Step(100);
        }

        var report = driver.BuildReport();
        Assert.Equal(1, report.CastCompletions);
        Assert.Equal(0, report.MovementCastInterruptions);
        Assert.Equal(1, report.SlidecastCompletions);
        Assert.Equal(1, report.AoEDodgeAttempts);
        Assert.Equal(1, report.AoEDodgeSuccesses);
        Assert.Equal(0, report.AoEDodgeFailures);
    }

    [Fact]
    public void CasterDriverCancelsCastForMandatoryEmergencyDodgeDeadline()
    {
        var world = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        // 安全点距离 10m（需要 1.67s 跑动），但判定截止仅剩 2.1s，来不及读完 2.5s 火炎 → 必须果断断读条躲避保命。
        var scenario = new CasterEncounterScenario("mandatory-emergency-dodge")
        {
            UseSlidecast = true,
            ReactionDelayMs = 0,
            DodgeSafetyMarginMs = 250,
            DodgeWindows = [new(0, 2_100, new Vector3(10f, 0f, -15f), SafeRadiusYalms: 1.0f, IsMandatory: true)]
        };
        var driver = new CasterEncounterDriver(world, scenario);

        var cast = world.TryUseAction(BlackMageActions.Fire.CanonicalId, NativeActionKind.Action, ResolvedActionTarget.ForObjectId(BossId));
        Assert.True(cast.Succeeded, cast.FailureReason);

        for (var i = 0; i < 25; i++)
        {
            world.Advance(100);
            driver.Step(100);
        }

        var report = driver.BuildReport();
        Assert.Equal(1, report.MovementCastInterruptions);
        Assert.Equal(1, report.AoEDodgeSuccesses);
        Assert.Equal(0, report.AoEDodgeFailures);
    }

    [Fact]
    public void CasterDriverHandlesContinuousMovementAndSprintSpeedBoost()
    {
        var world = CreateBlackMageWorld(new Vector3(0f, 0f, -12f));
        var scenario = new CasterEncounterScenario("continuous-and-sprint")
        {
            ContinuousMovements = [new(0, 2_000, OrbitAngularSpeedRadiansPerSec: 0.8f)]
        };
        var driver = new CasterEncounterDriver(world, scenario);

        for (var i = 0; i < 15; i++)
        {
            world.Advance(100);
            driver.Step(100);
        }

        Assert.True(world.Player.IsMoving);
        Assert.True(driver.MovingRatio > 0.9);

        // 冲刺状态（StatusId = 50）应使奔跑位移严格大于常态速度。
        var normalWorld = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        var sprintWorld = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        var pid = sprintWorld.Player.ObjectId;
        sprintWorld.SetStatuses([new StatusSnapshot(pid, SharedCombatFacts.SprintStatusId, pid, 10_000, null)]);

        var chaseScenario = new CasterEncounterScenario("sprint-check")
        {
            ReactionDelayMs = 0,
            DodgeWindows = [new(0, 3_000, new Vector3(15f, 0f, -15f))]
        };
        var normalDriver = new CasterEncounterDriver(normalWorld, chaseScenario);
        var sprintDriver = new CasterEncounterDriver(sprintWorld, chaseScenario);

        for (var i = 0; i < 10; i++)
        {
            normalWorld.Advance(100);
            normalDriver.Step(100);
            sprintWorld.Advance(100);
            sprintDriver.Step(100);
        }

        Assert.True(
            sprintWorld.Player.PositionYalms.X > normalWorld.Player.PositionYalms.X + 1.0f,
            $"Expected Sprint distance ({sprintWorld.Player.PositionYalms.X:F2}) > Normal ({normalWorld.Player.PositionYalms.X:F2}).");
    }

    [Fact]
    public void CasterDriverChasesOutOfRangeTargetAndRespectsZeroMoveSpeed()
    {
        // Boss 跳到 40m 外（超出 25m 施法射程），法系驱动应自动追回 25m 射程内。
        var world = CreateBlackMageWorld(new Vector3(0f, 0f, -40f));
        var driver = new CasterEncounterDriver(world, CasterEncounterPresets.RangeChase);

        for (var i = 0; i < 50; i++)
        {
            world.Advance(100);
            driver.Step(100);
        }

        Assert.False(world.Player.IsMoving);
        Assert.True(Vector3.Distance(world.Player.PositionYalms, Vector3.Zero) <= 25f);
        Assert.True(driver.InRangeRatio > 0.3);

        // MoveSpeedYalmsPerSec == 0 时玩家必须原地不动，不得抬高为 0.1 yalms/s。
        var frozenWorld = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        var frozenScenario = new CasterEncounterScenario("zero-speed")
        {
            MoveSpeedYalmsPerSec = 0f,
            ReactionDelayMs = 0,
            DodgeWindows = [new(0, 2_000, new Vector3(10f, 0f, -15f))]
        };
        var frozenDriver = new CasterEncounterDriver(frozenWorld, frozenScenario);

        for (var i = 0; i < 22; i++)
        {
            frozenWorld.Advance(100);
            frozenDriver.Step(100);
        }

        Assert.Equal(new Vector3(0f, 0f, -15f), frozenWorld.Player.PositionYalms);
        Assert.False(frozenWorld.Player.IsMoving);
        Assert.Equal(1, frozenDriver.AoEDodgeFailures);
    }

    [Fact]
    public void CasterDriverHandlesMeleeStepAndDeterministicSeedVariance()
    {
        // 短时近战贴近窗口（或 wantsMeleeRange）应把法系带入近战范围。
        var meleeWorld = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
        var meleeScenario = new CasterEncounterScenario("melee-step")
        {
            MeleeSteps = [new(0, 3_000, PreferredRangeOffsetYalms: 2.0f)]
        };
        var meleeDriver = new CasterEncounterDriver(meleeWorld, meleeScenario);
        for (var i = 0; i < 25; i++)
        {
            meleeWorld.Advance(100);
            meleeDriver.Step(100);
        }

        Assert.True(Vector3.Distance(meleeWorld.Player.PositionYalms, Vector3.Zero) <= 4.5f);

        // 同一种子必须逐位一致，不同种子在 ProgRaider 下应产生可观测轨迹差异。
        static (Vector3 Pos, int MovingTicks) RunSeed(ulong seed)
        {
            var world = CreateBlackMageWorld(new Vector3(0f, 0f, -15f));
            var scenario = CasterEncounterPresets.ImperfectCaster(seed, MovementImperfectionProfile.ProgRaider);
            var driver = new CasterEncounterDriver(world, scenario);
            for (var i = 0; i < 300; i++)
            {
                world.Advance(100);
                driver.Step(100);
            }

            return (world.Player.PositionYalms, driver.MovingTicks);
        }

        var runA = RunSeed(42);
        var runB = RunSeed(42);
        var runOther = RunSeed(99);

        Assert.Equal(runA.Pos, runB.Pos);
        Assert.Equal(runA.MovingTicks, runB.MovingTicks);
        Assert.True(
            Vector3.Distance(runA.Pos, runOther.Pos) > 0.01f || runA.MovingTicks != runOther.MovingTicks,
            "Expected distinct caster movement seeds to yield different imperfect trajectories.");
    }

    private static SimulatedCombatWorld CreateBlackMageWorld(Vector3 playerPosition)
    {
        var job = JobCatalog.For(JobId.BlackMage)!;
        var world = new SimulatedCombatWorld();
        world.SetPlayer(SimulatedPlayer.Default with
        {
            Job = JobId.BlackMage,
            Level = 100,
            Role = JobRole.MagicDps,
            PositionYalms = playerPosition,
            FacingRadians = 0f
        });
        world.DeclareRange(job.World.ActionsForLevel(100));
        world.DeclareDamageModifiers([.. job.World.DamageModifiers]);
        world.DeclareRateModifiers([.. job.World.RateModifiers]);
        world.SetGauge(job.World.CreateGaugeModel().GetPayload());
        world.SetEncounter(world.Encounter with { InCombat = true, CombatElapsedMs = 0, DutyState = DutyState.InProgress });

        var boss = new EntitySnapshot(
            BossId,
            DataId: 1001,
            CombatEntityCategory.Hostile,
            Vector3.Zero,
            HitboxRadiusYalms: 1.0f,
            FacingRadians: 0f,
            IsMoving: false,
            IsCasting: false,
            CastActionId: null,
            CastRemainingMs: null,
            IsTargetable: true,
            IsHostile: true,
            IsDead: false,
            InCombat: true,
            CurrentHp: 1_000_000,
            MaxHp: 1_000_000,
            CurrentMp: 10_000,
            MaxMp: 10_000,
            CurrentTargetObjectId: null);
        world.SetEntities([new SimEntity(boss, "SimBoss")]);
        world.SetCurrentTarget(BossId);
        return world;
    }
}
