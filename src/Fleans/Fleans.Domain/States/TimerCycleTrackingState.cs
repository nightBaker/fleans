using Fleans.Domain.Activities;

namespace Fleans.Domain.States;

[GenerateSerializer]
public class TimerCycleTrackingState
{
    [Id(0)] public Guid HostActivityInstanceId { get; private set; }
    [Id(1)] public string TimerActivityId { get; private set; } = string.Empty;
    [Id(2)] public TimerType TimerType { get; private set; }
    [Id(3)] public string TimerExpression { get; private set; } = string.Empty;
    [Id(4)] public Guid WorkflowInstanceId { get; private set; }

    /// <summary>
    /// The due time of the tick that last fired this timer, so a redelivered tick of the same
    /// repetition is ignored (#1137). Lives in the snapshot only (no EF column).
    /// </summary>
    [Id(5)] public DateTimeOffset? FiredDueAt { get; private set; }

    public TimerCycleTrackingState(
        Guid hostActivityInstanceId, string timerActivityId, TimerDefinition definition, Guid workflowInstanceId,
        DateTimeOffset? firedDueAt = null)
    {
        HostActivityInstanceId = hostActivityInstanceId;
        TimerActivityId = timerActivityId;
        TimerType = definition.Type;
        TimerExpression = definition.Expression;
        WorkflowInstanceId = workflowInstanceId;
        FiredDueAt = firedDueAt;
    }

    private TimerCycleTrackingState() { }

    public TimerDefinition ToTimerDefinition() => new(TimerType, TimerExpression);

    public void UpdateFrom(TimerDefinition definition, DateTimeOffset? firedDueAt)
    {
        TimerType = definition.Type;
        TimerExpression = definition.Expression;
        FiredDueAt = firedDueAt;
    }

    /// <summary>
    /// True once the timer is due no more for its host: a one-shot timer that fired, or a bounded
    /// cycle that fired its last repetition (#1136, #1137).
    /// </summary>
    public bool IsSpent() => TimerType != TimerType.Cycle || ToTimerDefinition().IsExhaustedCycle();

    /// <summary>A migration mapped the element to another id (#1069).</summary>
    internal void RenameActivity(string activityId) => TimerActivityId = activityId;
}
