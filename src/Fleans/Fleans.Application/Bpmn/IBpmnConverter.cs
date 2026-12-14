using System.Text;
using Fleans.Domain;

namespace Fleans.Application.Bpmn;

/// <summary>
/// Parses BPMN 2.0 XML into a <see cref="WorkflowDefinition"/>. Implemented by
/// <c>Fleans.Infrastructure.Bpmn.BpmnConverter</c>; the port lives here so silo-side grains
/// (the deployment-request grain deploys stored XML, #900) can parse without referencing
/// Infrastructure.
/// </summary>
public interface IBpmnConverter
{
    Task<WorkflowDefinition> ConvertFromXmlAsync(Stream bpmnXmlStream);

    /// <summary>Accept XML already in memory. Stream-only converters keep their existing behavior.</summary>
    async Task<WorkflowDefinition> ConvertFromXmlAsync(string bpmnXml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bpmnXml));
        return await ConvertFromXmlAsync(stream);
    }
}
