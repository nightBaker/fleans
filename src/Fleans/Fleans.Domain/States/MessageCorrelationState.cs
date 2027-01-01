namespace Fleans.Domain.States;

[GenerateSerializer]
public enum MessageSubscriptionStatus
{
    Empty,
    Subscribed,
    Delivering
}

[GenerateSerializer]
public record PendingMessageIntent(
    [property: Id(0)] MessageSubscription Subscription);

[GenerateSerializer]
public class MessageCorrelationState
{
    [Id(0)] public string Key { get; set; } = string.Empty;
    [Id(1)] public string? ETag { get; set; }
    [Id(2)] public MessageSubscription? Subscription { get; set; }
    [Id(3)] public MessageSubscriptionStatus Status { get; set; } = MessageSubscriptionStatus.Empty;
    [Id(4)] public PendingMessageIntent? Pending { get; set; }
    // Set before a delivery call and kept when it fails: the next delivery may find the message
    // already applied by the attempt that failed, and must still report it delivered (#847).
    [Id(5)] public bool DeliveryAttempted { get; set; }
    // The operation id of a delivery that failed after its instance applied it and moved the
    // subscription on to the subscriber it buffered: a repeat of it is acknowledged, not delivered
    // to that subscriber (#1171). Cleared by the next delivery.
    [Id(6)] public string? AppliedOperationId { get; set; }
}

[GenerateSerializer]
public record MessageSubscription(
    [property: Id(0)] Guid WorkflowInstanceId,
    [property: Id(1)] string ActivityId,
    [property: Id(2)] Guid HostActivityInstanceId,
    [property: Id(3)] string CorrelationKey)
{
    [Id(4)] public string MessageName { get; init; } = string.Empty;

    /// <summary>The subscribing instance's business id; a send that names one must match it (#1238).</summary>
    [Id(5)] public string? BusinessId { get; init; }

    /// <summary>The process of the subscribing instance (#1269).</summary>
    [Id(6)] public string ProcessDefinitionKey { get; init; } = string.Empty;
}
