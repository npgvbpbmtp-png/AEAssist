namespace AEAssist4.Simulation.Caster;

/// <summary>法系/读条职业副本模拟的综合报告：合并读条完成率、移动断读条、滑步次数、机制躲避成功率与世界威力口径。</summary>
public readonly record struct CasterEncounterReport(
    string ScenarioName,
    double ActiveSeconds,
    double RatedPotencyPerSec,
    double TotalPotency,
    int CastStarts,
    int CastCompletions,
    int CastInterruptions,
    int MovementCastInterruptions,
    int SlidecastCompletions,
    long CastCancelledMs,
    int AoEDodgeAttempts,
    int AoEDodgeSuccesses,
    int AoEDodgeFailures,
    double InRangeRatio,
    double MovingRatio,
    double SupportBuffShare,
    double PartyBuffDamage)
{
    /// <summary>读条完成率（无读条发起时返回 1.0）。</summary>
    public double CastCompletionRate => CastStarts > 0 ? (double)CastCompletions / CastStarts : 1.0;

    /// <summary>AoE 机制躲避成功率（无机制窗口时返回 1.0）。</summary>
    public double AoEDodgeSuccessRate => AoEDodgeAttempts > 0 ? (double)AoEDodgeSuccesses / AoEDodgeAttempts : 1.0;
}
