using Fleans.Domain.Activities;

namespace Fleans.Domain.Tests;

[TestClass]
public class MessageBoundaryEventDomainTests : BoundaryEventDomainTestBase
{
    protected override Activity CreateBoundaryEvent(string boundaryId, string attachedToId)
        => new MessageBoundaryEvent(boundaryId, attachedToId, "msg_payment");
}
