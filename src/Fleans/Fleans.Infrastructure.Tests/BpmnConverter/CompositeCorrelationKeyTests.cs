using System.Text;

namespace Fleans.Infrastructure.Tests.BpmnConverter;

/// <summary>#1238 — a <c>correlationKey</c> listing several variable names.</summary>
[TestClass]
public class CompositeCorrelationKeyTests : BpmnConverterTestBase
{
    [TestMethod]
    public async Task ConvertFromXmlAsync_CommaSeparatedCorrelationKey_KeepsTheNames()
    {
        // Act
        var workflow = await Convert("= businessId, signActionId");

        // Assert
        Assert.AreEqual("businessId, signActionId", workflow.Messages[0].CorrelationKeyExpression);
    }

    [TestMethod]
    [DataRow("= orderId, orderId", "more than once")]
    [DataRow("= orderId,", "empty name")]
    [DataRow("= a + b, c", "not a plain variable name")]
    public async Task ConvertFromXmlAsync_InvalidCorrelationKeyList_IsRejected(string correlationKey, string expected)
    {
        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Convert(correlationKey));

        // Assert
        StringAssert.Contains(ex.Message, expected);
    }

    private Task<Fleans.Domain.WorkflowDefinition> Convert(string correlationKey)
    {
        var bpmnXml = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL""
             xmlns:fleans=""https://fleans.io/schema/bpmn/1.0"">
  <message id=""msg1"" name=""otpConfirmed"">
    <extensionElements>
      <fleans:subscription correlationKey=""{correlationKey}"" />
    </extensionElements>
  </message>
  <process id=""proc1"">
    <startEvent id=""start"" />
    <intermediateCatchEvent id=""wait"">
      <messageEventDefinition messageRef=""msg1"" />
    </intermediateCatchEvent>
    <endEvent id=""end"" />
    <sequenceFlow id=""f1"" sourceRef=""start"" targetRef=""wait"" />
    <sequenceFlow id=""f2"" sourceRef=""wait"" targetRef=""end"" />
  </process>
</definitions>";
        return _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(bpmnXml)));
    }
}
