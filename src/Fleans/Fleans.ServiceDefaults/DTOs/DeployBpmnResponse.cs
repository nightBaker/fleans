namespace Fleans.ServiceDefaults.DTOs;

/// <param name="Warnings">What the deploy warned about, such as custom-task inputs it couldn't check.</param>
/// <param name="Unchanged">True when the XML matched the latest version exactly: that version is returned
/// and no new one is created (#1230).</param>
public record DeployBpmnResponse(string ProcessDefinitionKey, int Version, List<string>? Warnings = null, bool Unchanged = false);
