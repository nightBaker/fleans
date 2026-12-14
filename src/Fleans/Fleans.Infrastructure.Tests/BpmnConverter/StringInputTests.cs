using System.Text;
using System.Xml;
using Fleans.Application.Bpmn;

namespace Fleans.Infrastructure.Tests.BpmnConverter;

[TestClass]
public class StringInputTests : BpmnConverterTestBase
{
    [TestMethod]
    [DataRow("")]
    [DataRow("\uFEFF")]
    public async Task StringAndStream_PreserveUnicodeAndHandleBom(string prefix)
    {
        var xml = prefix + CreateSimpleBpmnXml("заявка📄", "начало", "конец", "путь");
        var expected = await _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        IBpmnConverter converter = _converter;
        var actual = await converter.ConvertFromXmlAsync(xml);

        Assert.AreEqual(expected.WorkflowId, actual.WorkflowId);
        CollectionAssert.AreEqual(expected.Activities.Select(a => a.ActivityId).ToArray(),
            actual.Activities.Select(a => a.ActivityId).ToArray());
        Assert.AreEqual(expected.SequenceFlows.Count(), actual.SequenceFlows.Count());
    }

    [TestMethod]
    public async Task StringInput_MatchesUtf8ReplacementForUnpairedSurrogates()
    {
        var xml = CreateSimpleBpmnXml("a\uD800b", "start", "end", "flow");
        var expected = await _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        IBpmnConverter converter = _converter;
        var actual = await converter.ConvertFromXmlAsync(xml);
        Assert.AreEqual(expected.WorkflowId, actual.WorkflowId);
    }

    [TestMethod]
    [DataRow("<broken>")]
    [DataRow("<!DOCTYPE definitions><definitions/>")]
    public async Task StringInput_RejectsInvalidXmlAndDtd(string xml)
    {
        IBpmnConverter converter = _converter;
        await Assert.ThrowsExactlyAsync<XmlException>(async () => await converter.ConvertFromXmlAsync(xml));
    }

    [TestMethod]
    public async Task StringInput_EnforcesTheSameSizeLimit()
    {
        IBpmnConverter converter = _converter;
        var xml = new string('x', Bpmn.BpmnConverter.MaxBpmnChars + 1);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await converter.ConvertFromXmlAsync(xml));
    }
}
