using Fleans.Domain.Activities;

namespace Fleans.Domain.Tests;

[TestClass]
public class BoundaryErrorEventDomainTests : BoundaryEventDomainTestBase
{
    protected override Activity CreateBoundaryEvent(string boundaryId, string attachedToId)
        => new BoundaryErrorEvent(boundaryId, attachedToId, "PaymentFailed");
}
