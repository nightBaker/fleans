namespace Fleans.ServiceDefaults.DTOs;

/// <summary>
/// <paramref name="Correlated"/>: the message went to a running instance, named in
/// <paramref name="WorkflowInstanceIds"/> (#1250); otherwise the ids are the instances message start
/// events created.
/// </summary>
public record SendMessageResponse(bool Delivered, List<Guid>? WorkflowInstanceIds = null, bool Correlated = false);
