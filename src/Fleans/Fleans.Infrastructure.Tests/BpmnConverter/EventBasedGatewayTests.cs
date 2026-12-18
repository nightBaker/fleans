using Fleans.Domain.Activities;
using System.Text;

namespace Fleans.Infrastructure.Tests.BpmnConverter;

[TestClass]
public class EventBasedGatewayTests : BpmnConverterTestBase
{
    [TestMethod]
    public async Task ConvertFromXmlAsync_ShouldParseEventBasedGateway()
    {
        // Arrange
        var bpmnXml = CreateBpmnWithEventBasedGateway("ebg-workflow", "ebg1");

        // Act
        var workflow = await _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(bpmnXml)));

        // Assert — the gateway is parsed with both outgoing flows, each to its catch event
        var gateway = workflow.Activities.OfType<EventBasedGateway>().Single(g => g.ActivityId == "ebg1");
        var targets = workflow.SequenceFlows
            .Where(f => f.Source.ActivityId == gateway.ActivityId)
            .Select(f => f.Target)
            .ToList();
        Assert.HasCount(2, targets);
        Assert.IsTrue(targets.Any(t => t is TimerIntermediateCatchEvent { ActivityId: "timerCatch" }));
        Assert.IsTrue(targets.Any(t => t is MessageIntermediateCatchEvent { ActivityId: "msgCatch" }));
        Assert.HasCount(5, workflow.SequenceFlows);
    }
}
