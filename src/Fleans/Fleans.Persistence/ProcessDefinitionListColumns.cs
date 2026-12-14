using System.Security.Cryptography;
using System.Text;
using Fleans.Domain;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Fleans.Persistence;

/// <summary>
/// The ProcessDefinitions shadow columns that list endpoints and version fingerprints read (#1224):
/// the activity and sequence-flow counts and the SHA-256 of the BPMN XML. Each writer of a definition
/// row calls <see cref="Write"/> with the row's entry before it saves: the repository (the deploy
/// path) and the process-definition grain storage. <c>BpmnSha256</c> is required, so a writer that
/// forgets fails on insert.
/// </summary>
internal static class ProcessDefinitionListColumns
{
    /// <summary>Lowercase hex SHA-256 of the XML's UTF-8 bytes — the fingerprint <c>GET /Definitions/latest</c> returns.</summary>
    public static string Sha256(string? bpmnXml) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bpmnXml ?? "")));

    public static void Write(EntityEntry<ProcessDefinition> entry)
    {
        var definition = entry.Entity;
        entry.Property<int>(FleanModelConfiguration.ActivityCount).CurrentValue = definition.Workflow.Activities.Count;
        entry.Property<int>(FleanModelConfiguration.SequenceFlowCount).CurrentValue = definition.Workflow.SequenceFlows.Count;
        entry.Property<string>(FleanModelConfiguration.BpmnSha256).CurrentValue = Sha256(definition.BpmnXml);
    }
}
