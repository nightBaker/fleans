using Fleans.Domain.Activities;

namespace Fleans.Domain.Tests;

[TestClass]
public class SignalBoundaryEventDomainTests : BoundaryEventDomainTestBase
{
    protected override Activity CreateBoundaryEvent(string boundaryId, string attachedToId)
        => new SignalBoundaryEvent(boundaryId, attachedToId, "sig_order");
}
