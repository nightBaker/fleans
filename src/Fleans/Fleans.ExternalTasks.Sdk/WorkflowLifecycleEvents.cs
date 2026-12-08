namespace Fleans.ExternalTasks.Sdk;

/// <summary>The workflow lifecycle event types (<c>workflow_lifecycle_events.proto</c>, #1166).</summary>
public enum WorkflowLifecycleEventType
{
    /// <summary>A user task became active.</summary>
    UserTaskCreated = 1,
    /// <summary>A user claimed a user task (<see cref="WorkflowLifecycleEvent.UserId"/>).</summary>
    UserTaskAssigned = 2,
    /// <summary>A user task's claim was released.</summary>
    UserTaskUnassigned = 3,
    /// <summary>A user task was completed; the process moves on.</summary>
    UserTaskCompleted = 4,
    /// <summary>
    /// A user task left without completing: cancelled by an operator, an interrupting boundary or
    /// event sub-process, a terminate end event, or the instance being cancelled.
    /// </summary>
    UserTaskCancelled = 5,
    /// <summary>A user task was failed with a BPMN error.</summary>
    UserTaskFailed = 6,
    /// <summary>The workflow instance completed.</summary>
    WorkflowCompleted = 7,
    /// <summary>The workflow instance failed.</summary>
    WorkflowFailed = 8,
    /// <summary>The workflow instance was cancelled (<see cref="WorkflowLifecycleEvent.Reason"/>).</summary>
    WorkflowCancelled = 9,
}

/// <summary>
/// One workflow lifecycle event. The fields a type does not use are <c>null</c>.
/// <see cref="Sequence"/> increases within an instance: order by it and drop duplicates on
/// <see cref="EventId"/> (<c>"{WorkflowInstanceId}:{Sequence}"</c>).
/// </summary>
/// <param name="ActivityInstanceId">The user task (user-task events) or the failed activity (<see cref="WorkflowLifecycleEventType.WorkflowFailed"/>).</param>
/// <param name="ActivityId">The BPMN element id of <paramref name="ActivityInstanceId"/>.</param>
/// <param name="Assignee">The task's assignee (<see cref="WorkflowLifecycleEventType.UserTaskCreated"/>).</param>
/// <param name="CandidateUsers">The task's candidate users (<see cref="WorkflowLifecycleEventType.UserTaskCreated"/>).</param>
/// <param name="CandidateGroups">The task's candidate groups (<see cref="WorkflowLifecycleEventType.UserTaskCreated"/>).</param>
/// <param name="UserId">The claiming user (<see cref="WorkflowLifecycleEventType.UserTaskAssigned"/>).</param>
/// <param name="ErrorCode">The error (<see cref="WorkflowLifecycleEventType.UserTaskFailed"/>, <see cref="WorkflowLifecycleEventType.WorkflowFailed"/>).</param>
/// <param name="ErrorMessage">The error's message, with <paramref name="ErrorCode"/>.</param>
/// <param name="Reason">Why the instance was cancelled (<see cref="WorkflowLifecycleEventType.WorkflowCancelled"/>).</param>
public sealed record WorkflowLifecycleEvent(
    string EventId,
    WorkflowLifecycleEventType Type,
    Guid WorkflowInstanceId,
    string WorkflowId,
    string? ProcessDefinitionId,
    string? BusinessId,
    DateTimeOffset OccurredAt,
    long Sequence,
    Guid? ActivityInstanceId = null,
    string? ActivityId = null,
    string? Assignee = null,
    IReadOnlyList<string>? CandidateUsers = null,
    IReadOnlyList<string>? CandidateGroups = null,
    string? UserId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? Reason = null);

/// <summary>
/// Receives workflow lifecycle events. Register a subclass with
/// <see cref="WorkflowLifecycleSubscriberServiceCollectionExtensions.AddFleansLifecycleEventSubscriber{THandler}"/>;
/// a new instance is resolved from a fresh DI scope for every call, and events are handled one at
/// a time, in the order the engine sent them.
/// </summary>
/// <remarks>
/// Delivery is <b>at-most-once</b>: events journaled while the subscriber was disconnected or still
/// subscribing are not sent again. <see cref="OnSubscribedAsync"/> runs after every (re)subscribe —
/// re-read the state you depend on through the REST API there.
/// </remarks>
public abstract class WorkflowLifecycleEventHandler
{
    /// <summary>
    /// The subscription is in effect: every event journaled from now on is delivered. Runs on the
    /// first subscribe and after every reconnect, before the events that follow it.
    /// </summary>
    public virtual Task OnSubscribedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Handles one event. An exception is logged and the next event is handled: the event is not
    /// delivered again.
    /// </summary>
    public abstract Task HandleAsync(WorkflowLifecycleEvent lifecycleEvent, CancellationToken cancellationToken);
}

/// <summary>How the lifecycle-event subscriber reaches the engine and what it receives, bound from <c>Fleans:LifecycleEventSubscriber</c>.</summary>
public sealed class WorkflowLifecycleSubscriberOptions
{
    public const string SectionName = "Fleans:LifecycleEventSubscriber";

    /// <summary>The Fleans API base URL, e.g. <c>http://fleans-core:8080</c>. Required.</summary>
    public Uri? EngineUrl { get; set; }

    /// <summary>The name the engine logs this subscriber under; defaults to <c>{machine}-{process id}</c>.</summary>
    public string SubscriberName { get; set; } = $"{Environment.MachineName}-{Environment.ProcessId}".ToLowerInvariant();

    /// <summary>The event types to receive; empty (the default) receives every type.</summary>
    public List<WorkflowLifecycleEventType> EventTypes { get; set; } = [];

    /// <summary>Only the instances of this process key (the BPMN process id); <c>null</c> for every process.</summary>
    public string? WorkflowId { get; set; }

    /// <summary>
    /// Speak gRPC-Web (HTTP/1.1) instead of gRPC (HTTP/2). Default <c>true</c>, as for
    /// <see cref="ExternalTaskWorkerOptions.UseGrpcWeb"/>.
    /// </summary>
    public bool UseGrpcWeb { get; set; } = true;

    /// <summary>
    /// Bearer token sent with every call. <see cref="AccessTokenProvider"/> wins when both are set.
    /// Not together with <see cref="ClientCredentials"/>.
    /// </summary>
    public string? AccessToken { get; set; }

    /// <summary>
    /// Gets the bearer token with a client-credentials grant, as
    /// <see cref="ExternalTaskWorkerOptions.ClientCredentials"/>. Not together with <see cref="AccessToken"/>.
    /// </summary>
    public ClientCredentialsOptions? ClientCredentials { get; set; }

    /// <summary>Supplies a (fresh) bearer token per call. Set from <see cref="ClientCredentials"/> when that is configured; one set in code wins.</summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; set; }

    /// <summary>Pause before re-subscribing after the connection to the engine drops. Default 5 s.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The innermost HTTP handler of the gRPC channel; leave <c>null</c> for the default.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }
}
