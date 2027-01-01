using Fleans.Domain.Activities;

namespace Fleans.Domain.Tests;

[TestClass]
public class EscalationBoundaryEventDomainTests : BoundaryEventDomainTestBase
{
    protected override Activity CreateBoundaryEvent(string boundaryId, string attachedToId)
        => new EscalationBoundaryEvent(boundaryId, attachedToId, "ESC_001");
}
