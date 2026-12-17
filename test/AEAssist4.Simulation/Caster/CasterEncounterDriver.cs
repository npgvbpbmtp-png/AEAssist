using System.Numerics;
using AEAssist4.CombatRoutine.Contracts;
using AEAssist4.Jobs;

namespace AEAssist4.Simulation.Caster;

/// <summary>
/// 职业无关的法系/读条职业副本交互驱动器：配合 <see cref="SimulatedCombatWorld"/> 模拟
/// 500ms 滑步贪读条、AoE 最晚出发截止、连续走位机制（地火/引导）、短时进近战圈、25m 射程追击与可复现走位噪声。
/// </summary>
public sealed class CasterEncounterDriver
{
    private const float ArrivalThresholdYalms = 0.05f;
    // 冲刺（Sprint）移速倍率（战斗中 +30%）。
    private const float SprintSpeedMultiplier = 1.3f;

    private readonly SimulatedCombatWorld _world;
    private readonly CasterEncounterScenario _scenario;
    private readonly bool[] _dodgeResolved;
    private readonly long[] _dodgeReactionDelayMs;
    private DeterministicSimRng _rng;

    private int _lastObservedCastStarts;
    private long _currentSlidecastLeadMs;
    private float _currentSpeedFactor = 1f;
    private float _currentGoalNoiseX;
    private float _currentGoalNoiseZ;
    private int _activeDodgeIndex = -1;
    private long _hesitateUntilMs = -1;
    private bool _chasingRange;

    /// <summary>已统计的可输出步数（目标可选中且玩家未被锁行动）。</summary>
    public int ActiveTicks { get; private set; }

    /// <summary>可输出步中玩家处于最大施法射程内的步数。</summary>
    public int InRangeTicks { get; private set; }

    /// <summary>可输出步中玩家处于移动状态的步数。</summary>
    public int MovingTicks { get; private set; }

    /// <summary>已结算的 AoE 躲避机制总次数。</summary>
    public int AoEDodgeAttempts { get; private set; }

    /// <summary>在判定截止前抵达安全点的次数。</summary>
    public int AoEDodgeSuccesses { get; private set; }

    /// <summary>在判定截止前未能抵达安全点的次数。</summary>
    public int AoEDodgeFailures { get; private set; }

    /// <summary>远程施法射程覆盖率（无有效步时为 1.0）。</summary>
    public double InRangeRatio => ActiveTicks > 0 ? (double)InRangeTicks / ActiveTicks : 1.0;

    /// <summary>移动占比（无有效步时为 0.0）。</summary>
    public double MovingRatio => ActiveTicks > 0 ? (double)MovingTicks / ActiveTicks : 0.0;

    /// <summary>AoE 机制躲避成功率（无机制结算时为 1.0）。</summary>
    public double AoEDodgeSuccessRate => AoEDodgeAttempts > 0 ? (double)AoEDodgeSuccesses / AoEDodgeAttempts : 1.0;

    /// <summary>绑定模拟世界与法系副本场景。</summary>
    public CasterEncounterDriver(SimulatedCombatWorld world, CasterEncounterScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(scenario);
        if (!float.IsFinite(scenario.MoveSpeedYalmsPerSec) || scenario.MoveSpeedYalmsPerSec < 0f)
            throw new ArgumentOutOfRangeException(nameof(scenario), "MoveSpeedYalmsPerSec must be finite and non-negative.");
        if (!float.IsFinite(scenario.PreferredRangeYalms) || scenario.PreferredRangeYalms < 0f)
            throw new ArgumentOutOfRangeException(nameof(scenario), "PreferredRangeYalms must be finite and non-negative.");
        if (!float.IsFinite(scenario.MaxCastRangeYalms) || scenario.MaxCastRangeYalms <= 0f)
            throw new ArgumentOutOfRangeException(nameof(scenario), "MaxCastRangeYalms must be finite and positive.");
        if (scenario.SlidecastLeadMs is < 0 or > 1_000)
            throw new ArgumentOutOfRangeException(nameof(scenario), "SlidecastLeadMs must be within [0, 1000].");
        if (scenario.ReactionDelayMs < 0)
            throw new ArgumentOutOfRangeException(nameof(scenario), "ReactionDelayMs must be non-negative.");
        if (scenario.DodgeSafetyMarginMs < 0)
            throw new ArgumentOutOfRangeException(nameof(scenario), "DodgeSafetyMarginMs must be non-negative.");
        scenario.Imperfection.Validate();

        _world = world;
        _scenario = scenario;
        _rng = new DeterministicSimRng(scenario.MovementSeed);
        _currentSlidecastLeadMs = scenario.SlidecastLeadMs;

        var dodgeCount = scenario.DodgeWindows.Count;
        _dodgeResolved = new bool[dodgeCount];
        _dodgeReactionDelayMs = new long[dodgeCount];
        for (var i = 0; i < dodgeCount; i++)
            _dodgeReactionDelayMs[i] = SampleReactionDelayMs();

        if (!scenario.Imperfection.IsIdeal)
            SampleSegmentEfficiency();
    }

    /// <summary>
    /// 推进一次法系移动、滑步与机制躲避步（建议在 <see cref="SimulatedCombatWorld.Advance"/> 之后、帧评估之前调用）。
    /// </summary>
    /// <param name="stepMs">本步推进时长（毫秒，必须大于 0）。</param>
    /// <param name="wantsMeleeRange">
    /// 可选外部信号：为 <c>true</c> 时（如赤魔准备打魔三连）指示驱动器在无强制躲避时短暂贴近近战圈。
    /// </param>
    public void Step(long stepMs, bool wantsMeleeRange = false)
    {
        if (stepMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(stepMs), "stepMs must be positive.");

        var elapsedMs = _world.CombatElapsedMs;
        ObserveActiveCastForSlidecastSampling();
        ResolveDueDodges(elapsedMs);

        var player = _world.Player;
        if (_world.IsPlayerActionLocked || player.IsDead)
        {
            SetPlayerStationary();
            return;
        }

        EntitySnapshot target = default;
        var hasTarget = _world.CurrentTargetObjectId is { } targetId
            && _world.TryReadLiveEntity(targetId, out target)
            && target.IsTargetable == true
            && target.PositionYalms is not null;

        var targetPos = hasTarget ? target.PositionYalms!.Value : Vector3.Zero;
        var targetHitbox = hasTarget ? (target.HitboxRadiusYalms ?? 0f) : 0f;

        var playerPos = player.PositionYalms;
        var nextPos = playerPos;
        var isMoving = false;

        var sprintMultiplier = _world.HasPlayerStatus(SharedCombatFacts.SprintStatusId) ? SprintSpeedMultiplier : 1f;
        var effectiveSpeed = _scenario.MoveSpeedYalmsPerSec <= 0f
            ? 0f
            : MathF.Max(0.1f, _scenario.MoveSpeedYalmsPerSec * _currentSpeedFactor * sprintMultiplier);
        var maxStep = effectiveSpeed * (stepMs / 1000f);

        var activeContinuous = FindActiveContinuousMovement(elapsedMs);
        var activeDodgeIdx = FindActiveDodgeIndex(elapsedMs);
        var activeMeleeStep = FindActiveMeleeStep(elapsedMs);

        if (activeDodgeIdx != _activeDodgeIndex)
        {
            _activeDodgeIndex = activeDodgeIdx;
            if (activeDodgeIdx >= 0)
                SampleTransitionNoise(elapsedMs);
        }

        if (activeContinuous is { } continuous)
        {
            // 连续强制走位窗口（地火/连续引导）：强制持续移动，期间无法硬读条。
            if (maxStep > 0f)
            {
                if (continuous.WaypointYalms is { } waypoint)
                {
                    (nextPos, isMoving) = MoveToward(playerPos, waypoint, maxStep, forceMovingOnArrival: false);
                }
                else
                {
                    var center = hasTarget ? targetPos : Vector3.Zero;
                    var dx = playerPos.X - center.X;
                    var dz = playerPos.Z - center.Z;
                    var radius = MathF.Max(targetHitbox + player.HitboxRadiusYalms + 4f, MathF.Sqrt((dx * dx) + (dz * dz)));
                    var currentAngle = Geometry.TryBearing(center, playerPos, out var bearing) ? bearing : MathF.PI;
                    var nextAngle = NormalizeRadians(currentAngle + (continuous.OrbitAngularSpeedRadiansPerSec * (stepMs / 1000f)));
                    var orbitTarget = new Vector3(
                        center.X + (MathF.Sin(nextAngle) * radius),
                        playerPos.Y,
                        center.Z + (MathF.Cos(nextAngle) * radius));
                    (nextPos, _) = MoveToward(playerPos, orbitTarget, maxStep, forceMovingOnArrival: true);
                    isMoving = true;
                }
            }
        }
        else if (activeDodgeIdx >= 0)
        {
            var dodge = _scenario.DodgeWindows[activeDodgeIdx];
            var reactionDelay = _dodgeReactionDelayMs[activeDodgeIdx];
            if (elapsedMs >= dodge.TelegraphStartMs + reactionDelay)
            {
                var goalPos = new Vector3(
                    dodge.SafePositionYalms.X + _currentGoalNoiseX,
                    dodge.SafePositionYalms.Y,
                    dodge.SafePositionYalms.Z + _currentGoalNoiseZ);
                var distToSafe = HorizontalDistance(playerPos, dodge.SafePositionYalms);
                var distToGoal = HorizontalDistance(playerPos, goalPos);

                if (distToSafe > dodge.SafeRadiusYalms || distToGoal > ArrivalThresholdYalms)
                {
                    var requiredTravelMs = effectiveSpeed > 0f
                        ? (long)Math.Ceiling((MathF.Max(0f, distToSafe - (dodge.SafeRadiusYalms * 0.5f)) / effectiveSpeed) * 1000f) + _scenario.DodgeSafetyMarginMs
                        : long.MaxValue;
                    var mustDepartNow = dodge.IsMandatory && (elapsedMs + requiredTravelMs >= dodge.ResolveMs);
                    var isCasting = _world.CastingActionId != 0;
                    var canSlidecast = _scenario.UseSlidecast
                        && isCasting
                        && _world.CastRemainingMs is { } rem
                        && rem <= _currentSlidecastLeadMs;
                    var hesitating = !mustDepartNow && elapsedMs < _hesitateUntilMs;

                    if (!hesitating && maxStep > 0f && (!isCasting || canSlidecast || mustDepartNow))
                        (nextPos, isMoving) = MoveToward(playerPos, goalPos, maxStep, forceMovingOnArrival: false);
                }
            }
        }
        else if (hasTarget)
        {
            var curHitboxDist = MathF.Max(0f, HorizontalDistance(playerPos, targetPos) - (player.HitboxRadiusYalms + targetHitbox));
            var isCasting = _world.CastingActionId != 0;
            var canSlidecast = _scenario.UseSlidecast
                && isCasting
                && _world.CastRemainingMs is { } rem
                && rem <= _currentSlidecastLeadMs;

            if (activeMeleeStep is { } meleeStep || wantsMeleeRange)
            {
                var meleeOffset = activeMeleeStep?.PreferredRangeOffsetYalms ?? 2.0f;
                if (curHitboxDist > meleeOffset + 0.25f && maxStep > 0f && (!isCasting || canSlidecast))
                {
                    var goal = PointAtDistanceFromTarget(targetPos, playerPos, targetHitbox + player.HitboxRadiusYalms + meleeOffset);
                    (nextPos, isMoving) = MoveToward(playerPos, goal, maxStep, forceMovingOnArrival: false);
                }
            }
            else if (_scenario.KeepWithinCastRange && maxStep > 0f)
            {
                // 目标跳出最大射程时开始追击，回到射程内留出 2m 安全裕量后停步（迟滞防贴边反复断读条）。
                var resumeCastDist = MathF.Min(_scenario.MaxCastRangeYalms, MathF.Max(2f, _scenario.MaxCastRangeYalms - 2f));
                if (curHitboxDist > _scenario.MaxCastRangeYalms)
                    _chasingRange = true;
                else if (curHitboxDist <= resumeCastDist + 0.1f)
                    _chasingRange = false;

                if (_chasingRange && (!isCasting || canSlidecast))
                {
                    var goal = PointAtDistanceFromTarget(targetPos, playerPos, targetHitbox + player.HitboxRadiusYalms + resumeCastDist);
                    (nextPos, isMoving) = MoveToward(playerPos, goal, maxStep, forceMovingOnArrival: false);
                }
            }
        }

        var faceToTarget = hasTarget && Geometry.TryBearing(nextPos, targetPos, out var faceBearing)
            ? faceBearing
            : player.FacingRadians;
        _world.SetPlayer(player with
        {
            PositionYalms = nextPos,
            FacingRadians = faceToTarget,
            IsMoving = isMoving
        });

        if (hasTarget)
        {
            ActiveTicks++;
            if (isMoving)
                MovingTicks++;

            var finalHitboxDist = MathF.Max(0f, HorizontalDistance(nextPos, targetPos) - (player.HitboxRadiusYalms + targetHitbox));
            if (finalHitboxDist <= _scenario.MaxCastRangeYalms)
                InRangeTicks++;
        }
    }

    /// <summary>生成当前世界的法系/读条模拟综合报告。</summary>
    public CasterEncounterReport BuildReport()
    {
        // 若战斗在判定时刻后结束前有未结算的到期躲避，一并结算。
        ResolveDueDodges(_world.CombatElapsedMs);

        var activeSeconds = _world.ActiveMs > 0 ? _world.ActiveMs / 1000.0 : _world.CombatElapsedMs / 1000.0;
        var rPps = activeSeconds > 0 ? _world.TotalRatedPotency / activeSeconds : 0.0;
        var supportBuffShare = _world.TotalPotency > 0 ? _world.PotencyInSupportWindow / _world.TotalPotency : 0.0;
        return new CasterEncounterReport(
            _scenario.Name,
            activeSeconds,
            rPps,
            _world.TotalPotency,
            _world.CastStarts,
            _world.CastCompletions,
            _world.CastInterruptions,
            _world.MovementCastInterruptions,
            _world.SlidecastCompletions,
            _world.CastCancelledMs,
            AoEDodgeAttempts,
            AoEDodgeSuccesses,
            AoEDodgeFailures,
            InRangeRatio,
            MovingRatio,
            supportBuffShare,
            _world.PartyBuffDamage);
    }

    private void ObserveActiveCastForSlidecastSampling()
    {
        if (_world.CastingActionId == 0)
            return;

        // 每次发起新读条时，按钟形分布采样本次读条的滑步提前量。
        if (_world.CastStarts != _lastObservedCastStarts)
        {
            _lastObservedCastStarts = _world.CastStarts;
            if (_scenario.Imperfection.IsIdeal || _scenario.Imperfection.ReactionJitterMs <= 0)
            {
                _currentSlidecastLeadMs = _scenario.SlidecastLeadMs;
            }
            else
            {
                var jitter = (long)Math.Round(_rng.NextBellFloat() * (_scenario.Imperfection.ReactionJitterMs * 0.75));
                _currentSlidecastLeadMs = Math.Clamp(_scenario.SlidecastLeadMs + jitter, 0L, 1_000L);
            }
        }
    }

    private void ResolveDueDodges(long elapsedMs)
    {
        var dodges = _scenario.DodgeWindows;
        var playerPos = _world.Player.PositionYalms;
        for (var i = 0; i < dodges.Count; i++)
        {
            if (_dodgeResolved[i] || elapsedMs < dodges[i].ResolveMs)
                continue;

            _dodgeResolved[i] = true;
            AoEDodgeAttempts++;
            if (HorizontalDistance(playerPos, dodges[i].SafePositionYalms) <= dodges[i].SafeRadiusYalms)
                AoEDodgeSuccesses++;
            else
                AoEDodgeFailures++;
        }
    }

    private int FindActiveDodgeIndex(long elapsedMs)
    {
        var dodges = _scenario.DodgeWindows;
        for (var i = 0; i < dodges.Count; i++)
        {
            var d = dodges[i];
            if (elapsedMs >= d.TelegraphStartMs && elapsedMs < d.ResolveMs)
                return i;
        }

        return -1;
    }

    private ContinuousMovementWindow? FindActiveContinuousMovement(long elapsedMs)
    {
        var windows = _scenario.ContinuousMovements;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (elapsedMs >= w.StartMs && elapsedMs < w.EndMs)
                return w;
        }

        return null;
    }

    private MeleeStepWindow? FindActiveMeleeStep(long elapsedMs)
    {
        var windows = _scenario.MeleeSteps;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (elapsedMs >= w.StartMs && elapsedMs < w.EndMs)
                return w;
        }

        return null;
    }

    private void SetPlayerStationary()
    {
        if (_world.Player.IsMoving)
            _world.SetPlayer(_world.Player with { IsMoving = false });
    }

    private long SampleReactionDelayMs()
    {
        var jitter = _scenario.Imperfection.ReactionJitterMs;
        if (jitter <= 0)
            return _scenario.ReactionDelayMs;

        var offset = (long)Math.Round(_rng.NextBellFloat() * jitter);
        return Math.Max(0L, _scenario.ReactionDelayMs + offset);
    }

    private void SampleTransitionNoise(long elapsedMs)
    {
        var imperfection = _scenario.Imperfection;
        if (imperfection.IsIdeal)
        {
            _currentGoalNoiseX = 0f;
            _currentGoalNoiseZ = 0f;
            return;
        }

        if (imperfection.RadialNoiseYalms > 0f)
        {
            var angle = (float)(_rng.NextUnitDouble() * 2.0 * Math.PI);
            var radius = MathF.Abs(_rng.NextBellFloat()) * imperfection.RadialNoiseYalms;
            _currentGoalNoiseX = MathF.Sin(angle) * radius;
            _currentGoalNoiseZ = MathF.Cos(angle) * radius;
        }
        else
        {
            _currentGoalNoiseX = 0f;
            _currentGoalNoiseZ = 0f;
        }

        SampleSegmentEfficiency();

        if (imperfection.HesitationProbability > 0.0
            && imperfection.HesitationDurationMs > 0
            && _rng.NextUnitDouble() < imperfection.HesitationProbability)
        {
            var duration = (long)Math.Round((0.5 + (_rng.NextUnitDouble() * 0.5)) * imperfection.HesitationDurationMs);
            _hesitateUntilMs = Math.Max(_hesitateUntilMs, elapsedMs + duration);
        }
    }

    private void SampleSegmentEfficiency()
    {
        var variance = _scenario.Imperfection.SpeedVarianceRatio;
        _currentSpeedFactor = variance <= 0f ? 1f : MathF.Max(0.1f, 1f + (_rng.NextBellFloat() * variance));
    }

    private static (Vector3 NextPos, bool IsMoving) MoveToward(Vector3 current, Vector3 target, float maxStep, bool forceMovingOnArrival)
    {
        var dx = target.X - current.X;
        var dz = target.Z - current.Z;
        var dist = MathF.Sqrt((dx * dx) + (dz * dz));
        if (dist <= ArrivalThresholdYalms || maxStep <= 0f)
            return (current, forceMovingOnArrival);

        if (dist <= maxStep)
            return (target, forceMovingOnArrival);

        var scale = maxStep / dist;
        return (new Vector3(current.X + (dx * scale), target.Y, current.Z + (dz * scale)), true);
    }

    private static Vector3 PointAtDistanceFromTarget(Vector3 targetPos, Vector3 playerPos, float desiredCenterDistance)
    {
        var bearing = Geometry.TryBearing(targetPos, playerPos, out var b) ? b : MathF.PI;
        return new Vector3(
            targetPos.X + (MathF.Sin(bearing) * desiredCenterDistance),
            targetPos.Y,
            targetPos.Z + (MathF.Cos(bearing) * desiredCenterDistance));
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    private static float NormalizeRadians(float radians)
    {
        var wrapped = (radians + MathF.PI) % (2f * MathF.PI);
        if (wrapped < 0f)
            wrapped += 2f * MathF.PI;
        return wrapped - MathF.PI;
    }
}
