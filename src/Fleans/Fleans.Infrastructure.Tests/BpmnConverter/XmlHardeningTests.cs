using System.Text;
using System.Xml;

namespace Fleans.Infrastructure.Tests.BpmnConverter;

[TestClass]
public class XmlHardeningTests : BpmnConverterTestBase
{
    [TestMethod]
    public async Task ConvertFromXml_DocumentWithDtd_IsRefused()
    {
        // Arrange — an internal entity is enough: any DTD is refused.
        var xml = CreateSimpleBpmnXml("p", "s", "e", "f").Replace(
            "<definitions",
            "<!DOCTYPE definitions [<!ENTITY a \"aaaa\">]>\n<definitions");

        // Act & Assert
        await Assert.ThrowsAsync<XmlException>(
            () => _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(xml))));
    }

    [TestMethod]
    public async Task ConvertFromXml_DocumentOverTheSizeLimit_IsRefused()
    {
        // Arrange
        var xml = CreateSimpleBpmnXml("p", "s", "e", "f") + new string(' ', Bpmn.BpmnConverter.MaxBpmnChars);

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _converter.ConvertFromXmlAsync(new MemoryStream(Encoding.UTF8.GetBytes(xml))));
        Assert.Contains("too large", ex.Message);
    }
}
