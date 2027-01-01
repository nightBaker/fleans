using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using NSubstitute;

namespace Fleans.Domain.Tests;

public abstract class BoundaryEventDomainTestBase
{
    protected abstract Activity CreateBoundaryEvent(string boundaryId, string attachedToId);

    [TestMethod]
    public async Task ExecuteAsync_ShouldCompleteImmediately()
    {
        var boundary = CreateBoundaryEvent("b1", "task1");
        var recovery = new TaskActivity("recovery");
        var definition = ActivityTestHelper.CreateWorkflowDefinition(
            [boundary, recovery],
            [new SequenceFlow("seq1", boundary, recovery)]);
        var workflowContext = ActivityTestHelper.CreateWorkflowContext(definition);
        var (activityContext, _) = ActivityTestHelper.CreateActivityContext("b1");

        var commands = await boundary.ExecuteAsync(workflowContext, activityContext, definition);

        await activityContext.Received(1).Execute();
        await activityContext.Received(1).Complete();
    }

    [TestMethod]
    public async Task GetNextActivities_ShouldReturnTarget_ViaSequenceFlow()
    {
        var boundary = CreateBoundaryEvent("b1", "task1");
        var recovery = new TaskActivity("recovery");
        var definition = ActivityTestHelper.CreateWorkflowDefinition(
            [boundary, recovery],
            [new SequenceFlow("seq1", boundary, recovery)]);
        var workflowContext = ActivityTestHelper.CreateWorkflowContext(definition);
        var (activityContext, _) = ActivityTestHelper.CreateActivityContext("b1");

        var nextActivities = await boundary.GetNextActivities(workflowContext, activityContext, definition);

        Assert.AreEqual(1, nextActivities.Count);
        Assert.AreEqual("recovery", nextActivities[0].NextActivity.ActivityId);
    }
}
