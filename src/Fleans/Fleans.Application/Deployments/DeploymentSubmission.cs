using Fleans.Domain.States;

namespace Fleans.Application.Deployments;

/// <summary>What submitting a deployment request returned.</summary>
/// <param name="Request">The new request, or the open one that already holds the same BPMN XML.</param>
/// <param name="AlreadyOpen">True when an open request with the same XML and deploy-disabled flag was
/// returned and nothing was created (#1230): a sync that runs before approval doesn't pile up requests.</param>
public sealed record DeploymentSubmission(DeploymentRequestState Request, bool AlreadyOpen);
