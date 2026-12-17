namespace AEAssist4.Simulation;

// 咏唱完成、移动打断与滑步统计：`SimulatedCombatWorld` 的这一部分。
// 纯只读记账，不改变任何既有动作结算、冷却或读条打断规则，重置伤害账目时同步归零。
public sealed partial class SimulatedCombatWorld
{
    private bool _movedDuringActiveSlidecast;

    /// <summary>本场发起的读条动作总次数（含最终完成与中途打断）。</summary>
    public int CastStarts { get; private set; }

    /// <summary>本场完整结算的读条次数。</summary>
    public int CastCompletions { get; private set; }

    /// <summary>本场中途被打断的读条总次数（含移动、锁行动、死亡、目标失效或主动取消）。</summary>
    public int CastInterruptions { get; private set; }

    /// <summary>本场在滑步窗（<see cref="SlidecastWindowMs"/>）之外移动导致的读条打断次数。</summary>
    public int MovementCastInterruptions { get; private set; }

    /// <summary>本场在最后 <see cref="SlidecastWindowMs"/> 滑步窗内开始移动并顺利完成的读条次数。</summary>
    public int SlidecastCompletions { get; private set; }

    /// <summary>本场因读条被打断而白费的累计已读条时长（毫秒）。</summary>
    public long CastCancelledMs { get; private set; }

    /// <summary>读条完成率（无读条发起时返回 1.0）。</summary>
    public double CastCompletionRate => CastStarts > 0 ? (double)CastCompletions / CastStarts : 1.0;

    private void OnCastStarted()
    {
        CastStarts++;
        _movedDuringActiveSlidecast = false;
    }

    private void OnCastCompleted()
    {
        CastCompletions++;
        if (_movedDuringActiveSlidecast || _player.IsMoving)
            SlidecastCompletions++;
        _movedDuringActiveSlidecast = false;
    }

    private void OnCastCancelled(long totalCastMs, long remainingMs, bool byMovement)
    {
        CastInterruptions++;
        if (byMovement)
            MovementCastInterruptions++;
        CastCancelledMs += Math.Max(0L, totalCastMs - Math.Max(0L, remainingMs));
        _movedDuringActiveSlidecast = false;
    }

    private void NoteSlidecastMovementIfApplicable(bool playerIsMoving)
    {
        if (_castingActionId != 0 && playerIsMoving && _castRemainingMs <= SlidecastWindowMs)
            _movedDuringActiveSlidecast = true;
    }

    private void ResetCastTelemetry()
    {
        CastStarts = 0;
        CastCompletions = 0;
        CastInterruptions = 0;
        MovementCastInterruptions = 0;
        SlidecastCompletions = 0;
        CastCancelledMs = 0;
        _movedDuringActiveSlidecast = false;
    }
}
