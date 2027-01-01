using Fleans.Application.Grains;
using Fleans.Domain.Effects;
using Microsoft.Extensions.Logging;

namespace Fleans.Application.Effects;

public partial class UserTaskEffectHandler : IEffectHandler
{
    private readonly ILogger<UserTaskEffectHandler> _logger;

    public UserTaskEffectHandler(ILogger<UserTaskEffectHandler> logger)
    {
        _logger = logger;
    }

    public bool CanHandle(IInfrastructureEffect effect) =>
        effect is RegisterUserTaskEffect or CompleteUserTaskPersistenceEffect or UpdateUserTaskClaimEffect
            or RedefineUserTaskEffect;

    public async Task HandleAsync(IInfrastructureEffect effect, IEffectContext context)
    {
        switch (effect)
        {
            case RegisterUserTaskEffect regTask:
                // No need to persist the instance first: UserTasks has no foreign key to the
                // asynchronously projected WorkflowInstances row (#861).
                try
                {
                    await context.GrainFactory.CallWithRetry<IUserTaskGrain>(
                        regTask.ActivityInstanceId,
                        GrainFactoryRetryExtensions.UserTaskRegistrationOpId(regTask.ActivityInstanceId),
                        grain => grain.Register(
                            regTask.WorkflowInstanceId,
                            regTask.ProcessDefinitionKey,
                            regTask.ActivityId,
                            regTask.Assignee,
                            regTask.CandidateGroups,
                            regTask.CandidateUsers,
                            regTask.ExpectedOutputVariables),
                        maxAttempts: 3);
                }
                catch (Exception ex)
                {
                    LogUserTaskRegistrationFailed(regTask.ActivityInstanceId, ex);
                    await DiscardUserTask(regTask.ActivityInstanceId, context);
                    await context.ProcessFailureEffects(regTask.ActivityId, regTask.ActivityInstanceId, ex);
                }
                break;

            case CompleteUserTaskPersistenceEffect completeTask:
                try
                {
                    var completeGrain = context.GrainFactory.GetGrain<IUserTaskGrain>(completeTask.ActivityInstanceId);
                    await completeGrain.MarkCompleted(completeTask.FinalState);
                }
                catch (Exception ex)
                {
                    LogUserTaskCompletionPersistenceFailed(completeTask.ActivityInstanceId, ex);
                }
                break;

            case RedefineUserTaskEffect redefine:
                // The instance's own state already holds the new assignment and decides claims;
                // this row is the read model the task lists show. A failure leaves it stale and
                // must not fail an activity that keeps waiting correctly: log only.
                try
                {
                    await context.GrainFactory.GetGrain<IUserTaskGrain>(redefine.ActivityInstanceId).Redefine(
                        redefine.ActivityId, redefine.Assignee, redefine.CandidateGroups,
                        redefine.CandidateUsers, redefine.ExpectedOutputVariables);
                }
                catch (Exception ex)
                {
                    LogUserTaskRedefineFailed(redefine.ActivityInstanceId, ex);
                }
                break;
            case UpdateUserTaskClaimEffect claimUpdate:
                try
                {
                    var claimGrain = context.GrainFactory.GetGrain<IUserTaskGrain>(claimUpdate.ActivityInstanceId);
                    await claimGrain.UpdateClaim(claimUpdate.ClaimedBy, claimUpdate.TaskState);
                }
                catch (Exception ex)
                {
                    LogUserTaskClaimUpdateFailed(claimUpdate.ActivityInstanceId, ex);
                }
                break;

            default:
                throw new InvalidOperationException($"Unexpected effect type in {nameof(UserTaskEffectHandler)}: {effect.GetType().Name}");
        }
    }

    // A failed attempt may still have committed the row (lost reply, commit-then-throw).
    // Remove it before failing the activity so GET /UserTasks never lists a task for a failed
    // activity. Cleanup-path: log-only. The grain is non-reentrant, so this runs after any
    // still-queued Register call.
    private async Task DiscardUserTask(Guid activityInstanceId, IEffectContext context)
    {
        try
        {
            await context.GrainFactory.GetGrain<IUserTaskGrain>(activityInstanceId).Discard();
        }
        catch (Exception ex)
        {
            LogUserTaskDiscardFailed(activityInstanceId, ex);
        }
    }

    [LoggerMessage(EventId = 1240, Level = LogLevel.Warning,
        Message = "User task registration persistence failed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskRegistrationFailed(Guid activityInstanceId, Exception exception);

    [LoggerMessage(EventId = 1241, Level = LogLevel.Warning,
        Message = "User task completion persistence failed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskCompletionPersistenceFailed(Guid activityInstanceId, Exception exception);

    [LoggerMessage(EventId = 1242, Level = LogLevel.Warning,
        Message = "User task claim update persistence failed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskClaimUpdateFailed(Guid activityInstanceId, Exception exception);

    [LoggerMessage(EventId = 1243, Level = LogLevel.Warning,
        Message = "Discarding user task after failed registration failed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskDiscardFailed(Guid activityInstanceId, Exception exception);

    [LoggerMessage(EventId = 1244, Level = LogLevel.Warning,
        Message = "User task read-model update after an instance migration failed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskRedefineFailed(Guid activityInstanceId, Exception exception);
}
