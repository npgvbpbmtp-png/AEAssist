using System.Numerics;
using AEAssist4.CombatRoutine.Contracts;
using AEAssist4.CombatRoutine.Ui;
using AEAssist4.Jobs;
using AEAssist4.Simulation;
using AEAssist4.Simulation.Caster;
using AEAssist4.Simulator.Mocks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AEAssist4.CombatRoutine.Tests;

/// <summary>
/// 四大法系官方 ACR（黑魔/召唤/赤魔/绘灵师）接入 <see cref="CasterEncounterDriver"/> 的端到端滑步、躲避 AoE 与连续走位冒烟回归测试。
/// </summary>
[Collection(CoreLoggerSinkCollection.Name)]
public sealed class CasterEncounterSmokeTests
{
    private const ulong PlayerObjectId = 1;
    private const ulong EnemyObjectId = 10;
    private const long StepMs = 100;
    private const long DurationMs = 120_000;
    private static readonly SimulatedCombatStats Level100Stats = new(3100, 2100, 2000);

    [Theory]
    [InlineData("BlackMageAI", "AEAssist.ACR.BlackMageAI::ai.blm", JobId.BlackMage)]
    [InlineData("SummonerAI", "AEAssist.ACR.SummonerAI::ai.smn", JobId.Summoner)]
    [InlineData("RedMageAI", "AEAssist.ACR.RedMageAI::ai.rdm", JobId.RedMage)]
    [InlineData("PictomancerAI", "AEAssist.ACR.PictomancerAI::ai.pct", JobId.Pictomancer)]
    public void FourCastersExecuteSlidecastAndHeavyMovementWithZeroFailures(string folder, string rotationKey, JobId jobId)
    {
        var dodgeReport = RunCasterScenario(folder, rotationKey, jobId, CasterEncounterPresets.SlidecastDodgeGauntlet);
        var heavyReport = RunCasterScenario(folder, rotationKey, jobId, CasterEncounterPresets.HeavyMovementMechanics);

        Assert.True(dodgeReport.AoEDodgeAttempts > 0, $"Expected AoE dodge evaluations for {jobId}.");
        Assert.Equal(dodgeReport.AoEDodgeAttempts, dodgeReport.AoEDodgeSuccesses);
        Assert.True(dodgeReport.RatedPotencyPerSec > 200.0, $"Unexpectedly low rPPS ({dodgeReport.RatedPotencyPerSec:F2}) for {jobId} in Dodge.");

        Assert.True(heavyReport.AoEDodgeAttempts > 0, $"Expected AoE dodge evaluations for {jobId} in Heavy.");
        Assert.Equal(heavyReport.AoEDodgeAttempts, heavyReport.AoEDodgeSuccesses);
        Assert.True(heavyReport.MovingRatio > 0.05, $"Expected measurable movement in Heavy for {jobId}, actual {heavyReport.MovingRatio:P1}.");
        Assert.True(heavyReport.RatedPotencyPerSec > 180.0, $"Unexpectedly low rPPS ({heavyReport.RatedPotencyPerSec:F2}) for {jobId} in Heavy.");
    }

    private static CasterEncounterReport RunCasterScenario(
        string folder,
        string rotationKey,
        JobId jobId,
        CasterEncounterScenario scenario)
    {
        var jobDef = JobCatalog.For(jobId)!;
        var world = new SimulatedCombatWorld();
        world.DeclareProcSeed(1);
        world.SetPlayer(SimulatedPlayer.Default with
        {
            Job = jobId,
            Level = 100,
            Role = JobRole.MagicDps,
            PositionYalms = new Vector3(0f, 0f, -14f),
            FacingRadians = 0f,
            CurrentMp = 10_000,
            MaxMp = 10_000
        });
        world.SetCombatStats(Level100Stats);
        world.DeclareParty(SimulatedPartySpec.Default);
        world.DeclareRange(jobDef.World.ActionsForLevel(100));
        world.DeclareDamageModifiers([.. jobDef.World.DamageModifiers]);
        world.DeclareRateModifiers([.. jobDef.World.RateModifiers]);
        world.SetGauge(jobDef.World.CreateGaugeModel().GetPayload());
        world.SetEncounter(world.Encounter with { InCombat = true, CombatElapsedMs = 0, DutyState = DutyState.InProgress, IsHighEndDuty = true });

        var boss = new EntitySnapshot(
            EnemyObjectId,
            DataId: 541,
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
            CurrentHp: 10_000_000,
            MaxHp: 10_000_000,
            CurrentMp: 0,
            MaxMp: 0,
            CurrentTargetObjectId: PlayerObjectId,
            IsDummy: true);
        var playerSnap = new EntitySnapshot(
            PlayerObjectId,
            DataId: (uint)jobId,
            CombatEntityCategory.Friendly,
            world.Player.PositionYalms,
            HitboxRadiusYalms: 0.5f,
            FacingRadians: 0f,
            IsMoving: false,
            IsCasting: false,
            CastActionId: null,
            CastRemainingMs: null,
            IsTargetable: true,
            IsHostile: false,
            IsDead: false,
            InCombat: true,
            CurrentHp: 100_000,
            MaxHp: 100_000,
            CurrentMp: 10_000,
            MaxMp: 10_000,
            CurrentTargetObjectId: EnemyObjectId)
        {
            Role = JobRole.MagicDps,
            IsPlayerCharacter = true
        };
        world.SetEntities([new SimEntity(playerSnap, "SimPlayer"), new SimEntity(boss, "SimBoss")]);
        world.SetCurrentTarget(EnemyObjectId);
        world.SetUserTargetObservation(TargetObservationOrigin.User, EnemyObjectId, CombatEntityCategory.Hostile);

        var driver = new CasterEncounterDriver(world, scenario);

        using var directory = new TemporaryDirectory();
        using var host = new MockDalamudHost(world, directory.Path);
        var services = new ServiceCollection();
        services.AddSingleton<IDalamudHost>(host);
        using var core = CoreEntry.Initialize(services, overrides =>
        {
            SimulatorEnvironment.Apply(overrides, world);
            overrides.AddSingleton<ICombatHotkeyInput>(new HeadlessInput());
        });

        var manager = App.Resolve<RotationManager>();
        var packageDir = Path.Combine(RepositoryRoots.OutputRoot(), "Output", RepositoryRoots.Configuration, "ACR", folder);
        manager.SetAcrRootDirectory(Path.GetDirectoryName(packageDir)!);
        manager.ReloadAll([packageDir]);
        Assert.True(manager.SelectRotationByKey(rotationKey), $"Failed to select rotation '{rotationKey}'.");

        var config = App.Resolve<AEAssist4.Config.Configuration>();
        config.Probe.Enabled = false;
        config.TargetSelector.Enabled = false;
        config.TargetSelector.ExcludeTrainingDummies = false;

        var combat = App.Resolve<ICombatRoutineService>();
        combat.IsEnabled = false;
        host.MockFramework.TriggerFrame();
        combat.IsBurstEnabled = true;
        combat.IsAoeEnabled = true;
        combat.IsEnabled = true;

        for (long elapsed = 0; elapsed < DurationMs; elapsed += StepMs)
        {
            world.Advance(StepMs);
            world.SetEncounter(world.Encounter with { CombatElapsedMs = world.CombatElapsedMs });
            driver.Step(StepMs);
            host.MockFramework.TriggerFrame();
            host.MockFramework.TriggerFrame();

            Assert.Equal(0u, world.LastFailureActionId);
        }

        return driver.BuildReport();
    }

    private sealed class HeadlessInput : ICombatHotkeyInput
    {
        private static readonly HashSet<int> EmptyKeys = [];
        public HostInputState Capture(bool isPaused, bool inCombat) =>
            new(IsFocused: true, IsTyping: false, IsPaused: isPaused, InCombat: inCombat,
                PressedKeys: EmptyKeys, Control: false, Shift: false, Alt: false);
    }
}
