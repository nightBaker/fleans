using System.Dynamic;
using Fleans.Domain;

namespace Fleans.Domain.Events;

// ── Pending-external-event durability (issue #657) ──────────────────────────
//
// WorkflowInstance maintains an in-memory queue of external events (child
// completed/failed/escalation, signal delivery) drained on a grain timer. On a
// forced deactivation the queue — and the TaskCompletionSources awaiting drain —
// are lost. These events persist that queue via the JournaledGrain event log so
// it survives reactivation, and add an op-id ledger so caller-retried operations
// are not double-applied.
//
// The payload hierarchy mirrors the in-memory PendingExternalEvent records but
// drops the (non-serializable) TaskCompletionSource. Fresh TCSes are minted on
// reactivation; retried callers short-circuit via the AppliedOperations ledger.

/// <summary>An external event was enqueued for later draining. Persisted so the queue survives deactivation.</summary>
[GenerateSerializer, Alias("ev.PendingEventEnqueued")]
public record PendingEventEnqueued(
    [property: Id(0)] string OpKey,
    [property: Id(1)] PendingExternalEventPayload Payload) : WorkflowEvent;

/// <summary>A previously-enqueued external event was drained (processed + applied). Removes it from PendingOperations.</summary>
[GenerateSerializer, Alias("ev.PendingEventDrained")]
public record PendingEventDrained(
    [property: Id(0)] string OpKey) : WorkflowEvent;

/// <summary>
/// Records the durable outcome of a caller-retried operation in the dedup ledger
/// (AppliedOperations). Result is non-null only for value-returning ops (escalation).
/// </summary>
[GenerateSerializer, Alias("ev.PendingEventApplied")]
public record PendingEventApplied(
    [property: Id(0)] string OpKey,
    [property: Id(1)] PendingEventResult? Result) : WorkflowEvent;

/// <summary>A message was consumed. Its receipt is retained for the caller's bounded retry window.</summary>
[GenerateSerializer, Alias("ev.MessageDeliveryApplied")]
public record MessageDeliveryApplied([property: Id(0)] Guid OperationId) : WorkflowEvent;

// ── Serializable payload hierarchy (mirrors PendingExternalEvent, minus the TCS) ──

[GenerateSerializer]
public abstract record PendingExternalEventPayload;

[GenerateSerializer]
public sealed record PendingChildCompletedPayload(
    [property: Id(0)] string ParentActivityId,
    [property: Id(1)] ExpandoObject ChildVariables,
    [property: Id(2)] Guid ChildWorkflowInstanceId) : PendingExternalEventPayload;

[GenerateSerializer]
public sealed record PendingChildFailedPayload(
    [property: Id(0)] string ParentActivityId,
    [property: Id(1)] string ExceptionMessage,
    [property: Id(2)] Guid ChildWorkflowInstanceId) : PendingExternalEventPayload;

[GenerateSerializer]
public sealed record PendingSignalDeliveryPayload(
    [property: Id(0)] string ActivityId,
    [property: Id(1)] Guid HostActivityInstanceId) : PendingExternalEventPayload;

[GenerateSerializer]
public sealed record PendingBoundarySignalFiredPayload(
    [property: Id(0)] string BoundaryActivityId,
    [property: Id(1)] Guid HostActivityInstanceId) : PendingExternalEventPayload;

[GenerateSerializer]
public sealed record PendingChildEscalationRaisedPayload(
    [property: Id(0)] Guid ChildWorkflowInstanceId,
    [property: Id(1)] string HostActivityId,
    [property: Id(2)] string EscalationCode,
    [property: Id(3)] ExpandoObject Variables,
    [property: Id(4)] Guid EscalationInstanceId) : PendingExternalEventPayload;

/// <summary>
/// Serializable wrapper for the durable outcome of a value-returning pending op.
/// Currently only the escalation path returns a value.
/// </summary>
[GenerateSerializer]
public sealed record PendingEventResult(
    [property: Id(0)] EscalationHandledResult EscalationResult);
