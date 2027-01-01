using Fleans.Domain.Activities;

namespace Fleans.Domain.Tests;

[TestClass]
public class BoundaryTimerEventDomainTests : BoundaryEventDomainTestBase
{
    protected override Activity CreateBoundaryEvent(string boundaryId, string attachedToId)
        => new BoundaryTimerEvent(boundaryId, attachedToId,
            new TimerDefinition(TimerType.Duration, "PT30M"));
}
