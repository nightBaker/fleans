using System.Security.Cryptography;
using System.Text;
using Fleans.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Fleans.Persistence;

/// <summary>
/// Fills the ProcessDefinitions shadow columns that list endpoints and version fingerprints read
/// (#1224): the activity and sequence-flow counts and the SHA-256 of the BPMN XML. Every write of a
/// definition goes through <see cref="FleanCommandDbContext"/>, which calls <see cref="Fill"/> before
/// it saves, so no save path can store a row without them.
/// </summary>
internal static class ProcessDefinitionListColumns
{
    /// <summary>Lowercase hex SHA-256 of the XML's UTF-8 bytes — the fingerprint <c>GET /Definitions/latest</c> returns.</summary>
    public static string Sha256(string? bpmnXml) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bpmnXml ?? "")));

    public static void Fill(ChangeTracker changeTracker)
    {
        // Without a change scan: SaveChanges runs its own, and the projector saves many entries at
        // once. An added row is Added already; an update of the XML or workflow goes through
        // SetValues (grain storage), which marks the row Modified at once. Enable/Disable, which a
        // scan would find, change neither the counts nor the XML, and a definition's lists are
        // never edited in place (persistence.md, "The definition is not part of the state").
        var autoDetect = changeTracker.AutoDetectChangesEnabled;
        changeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in changeTracker.Entries<ProcessDefinition>())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified))
                    continue;

                var definition = entry.Entity;
                SetIfChanged(entry, FleanModelConfiguration.ActivityCount, definition.Workflow.Activities.Count);
                SetIfChanged(entry, FleanModelConfiguration.SequenceFlowCount, definition.Workflow.SequenceFlows.Count);
                SetIfChanged(entry, FleanModelConfiguration.BpmnSha256, Sha256(definition.BpmnXml));
            }
        }
        finally
        {
            changeTracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    // An enable/disable leaves the counts and hash as they are, so the UPDATE stays one column.
    private static void SetIfChanged<T>(EntityEntry<ProcessDefinition> entry, string column, T value)
    {
        var property = entry.Property<T>(column);
        if (!EqualityComparer<T>.Default.Equals(property.CurrentValue, value))
            property.CurrentValue = value;
    }
}
