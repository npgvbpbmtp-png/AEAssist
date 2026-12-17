using System.Numerics;

namespace AEAssist4.Simulation.Caster;

/// <summary>
/// 带预警与判定截止时刻的机制躲避窗口（如分散/分摊/钢铁/月环安全点）。
/// 玩家可在瞬发期或滑步窗内提前移动，也可贪读条至最晚出发时刻；若 <see cref="IsMandatory"/> 为 <c>true</c>，到达最晚出发时刻时即使打断咏唱也会强制跑向安全点。
/// </summary>
public readonly record struct AoEDodgeWindow(
    long TelegraphStartMs,
    long ResolveMs,
    Vector3 SafePositionYalms,
    float SafeRadiusYalms = 1.0f,
    bool IsMandatory = true);

/// <summary>
/// 连续多 GCD 强制走位窗口（如地火、百雷、连续引导泥潭）：期间玩家持续处于 <c>IsMoving = true</c>，
/// 迫使法系/治疗 ACR 规划瞬发资源（三连/即刻/异言/风土神/连咏/白圣等），否则将无法硬读条。
/// </summary>
public readonly record struct ContinuousMovementWindow(
    long StartMs,
    long EndMs,
    float OrbitAngularSpeedRadiansPerSec = 0.65f,
    Vector3? WaypointYalms = null);

/// <summary>
/// 短时贴近目标近战圈的机制窗口（如内圈集合/月环内侧或赤魔近战连段贴近），结束后自动退回常规法系站位。
/// </summary>
public readonly record struct MeleeStepWindow(
    long StartMs,
    long EndMs,
    float PreferredRangeOffsetYalms = 2.0f);

/// <summary>法系/读条职业副本模拟场景配置：描述移速、滑步纪律、AoE 躲避截止、连续走位与可复现走位噪声。</summary>
public sealed record CasterEncounterScenario(string Name)
{
    /// <summary>玩家常态移速（雅尔姆/秒），默认 6.0；设为 0 时玩家完全无法移动。</summary>
    public float MoveSpeedYalmsPerSec { get; init; } = 6.0f;

    /// <summary>无机制约束时相对目标保持的理想远程距离（雅尔姆，碰撞箱外缘口径）。</summary>
    public float PreferredRangeYalms { get; init; } = 15.0f;

    /// <summary>统计远程射程覆盖率与触发追击的最大施法射程（雅尔姆，默认 25.0）。</summary>
    public float MaxCastRangeYalms { get; init; } = 25.0f;

    /// <summary>目标跳出 <see cref="MaxCastRangeYalms"/> 时是否自动追回射程内（适用于 M2S 等大位移时间轴）。</summary>
    public bool KeepWithinCastRange { get; init; } = true;

    /// <summary>为 <c>true</c>（默认）时，玩家会在读条末段滑步窗内提前起步以兼顾读条与走位；为 <c>false</c> 时必须等读条结束才移动。</summary>
    public bool UseSlidecast { get; init; } = true;

    /// <summary>
    /// 理想状态下玩家开始滑步的剩余读条提前量（毫秒，默认 450ms，位于 <see cref="SimulatedCombatWorld.SlidecastWindowMs"/> 500ms 内）。
    /// 配合非理想 <see cref="Imperfection"/> 时，钟形抖动偶发超过 500ms 会复现真人“滑步抢早断读条”。
    /// </summary>
    public long SlidecastLeadMs { get; init; } = 450;

    /// <summary>机制预警出现后的玩家基础反应延迟（毫秒），默认 200ms。</summary>
    public long ReactionDelayMs { get; init; } = 200;

    /// <summary>计算最晚出发时刻时预留的安全裕量（毫秒），防止卡判定帧踩中 AoE。</summary>
    public long DodgeSafetyMarginMs { get; init; } = 250;

    /// <summary>走位与滑步噪声的确定性随机种子（同一种子逐帧 100% 可复现）。</summary>
    public ulong MovementSeed { get; init; } = 1;

    /// <summary>玩家不完美走位噪声配置（复用根级 <see cref="MovementImperfectionProfile"/>，默认零噪声）。</summary>
    public MovementImperfectionProfile Imperfection { get; init; } = MovementImperfectionProfile.Ideal;

    /// <summary>带预警与判定时刻的 AoE 躲避窗口列表。</summary>
    public IReadOnlyList<AoEDodgeWindow> DodgeWindows { get; init; } = [];

    /// <summary>连续强制走位窗口列表（地火/连续引导）。</summary>
    public IReadOnlyList<ContinuousMovementWindow> ContinuousMovements { get; init; } = [];

    /// <summary>短时进近战圈窗口列表。</summary>
    public IReadOnlyList<MeleeStepWindow> MeleeSteps { get; init; } = [];
}

/// <summary>常用的法系/读条职业副本预设场景（完全职业无关，适用于黑魔/召唤/赤魔/绘灵与治疗职业）。</summary>
public static class CasterEncounterPresets
{
    /// <summary>纯射程追击场景：仅在目标跳出 25m 施法射程时利用滑步/瞬发追回（适用于 M2S 等多位移轴）。</summary>
    public static CasterEncounterScenario RangeChase { get; } = new("caster-range-chase")
    {
        KeepWithinCastRange = true,
        UseSlidecast = true,
        ReactionDelayMs = 0
    };

    /// <summary>高难滑步与 AoE 躲避压力场景（6.5 分钟）：周期出现 8–12m 安全点预警，检验滑步贪读条与瞬发衔接。</summary>
    public static CasterEncounterScenario SlidecastDodgeGauntlet { get; } = new("caster-slidecast-dodge-gauntlet")
    {
        KeepWithinCastRange = true,
        UseSlidecast = true,
        ReactionDelayMs = 200,
        DodgeWindows =
        [
            new(20_000, 24_500, new Vector3(10f, 0f, -10f)),
            new(55_000, 59_500, new Vector3(-10f, 0f, -10f)),
            new(95_000, 99_000, new Vector3(0f, 0f, -14f)),
            new(135_000, 139_500, new Vector3(12f, 0f, -6f)),
            new(175_000, 179_500, new Vector3(-12f, 0f, -6f)),
            new(215_000, 219_000, new Vector3(8f, 0f, -12f)),
            new(255_000, 259_500, new Vector3(-8f, 0f, -12f)),
            new(295_000, 299_500, new Vector3(11f, 0f, -8f)),
            new(340_000, 344_500, new Vector3(-11f, 0f, -8f))
        ]
    };

    /// <summary>重度连续走位场景（6.5 分钟）：结合 AoE 躲避与周期 4–5.5 秒地火/泥潭连续移动，重点检验法系瞬发资源留存与防断读条。</summary>
    public static CasterEncounterScenario HeavyMovementMechanics { get; } = new("caster-heavy-movement")
    {
        KeepWithinCastRange = true,
        UseSlidecast = true,
        ReactionDelayMs = 200,
        DodgeWindows =
        [
            new(24_000, 28_500, new Vector3(10f, 0f, -10f)),
            new(112_000, 116_500, new Vector3(-10f, 0f, -10f)),
            new(202_000, 206_500, new Vector3(11f, 0f, -8f)),
            new(292_000, 296_500, new Vector3(-11f, 0f, -8f))
        ],
        ContinuousMovements =
        [
            new(52_000, 56_500, OrbitAngularSpeedRadiansPerSec: 0.65f),
            new(142_000, 147_500, OrbitAngularSpeedRadiansPerSec: -0.65f),
            new(232_000, 237_000, OrbitAngularSpeedRadiansPerSec: 0.70f),
            new(322_000, 327_500, OrbitAngularSpeedRadiansPerSec: -0.70f)
        ]
    };

    /// <summary>带确定性随机种子的不完美走位法系场景（支持多种子评估滑步抖动、偶发停顿与迟滞躲避下的鲁棒性）。</summary>
    public static CasterEncounterScenario ImperfectCaster(ulong seed, MovementImperfectionProfile? imperfection = null) =>
        HeavyMovementMechanics with
        {
            Name = $"caster-imperfect-s{seed}",
            MovementSeed = seed,
            Imperfection = imperfection ?? MovementImperfectionProfile.SavageRaider
        };
}
