using System.Dynamic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fleans.Application.CustomTasks;
using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.States;
using Fleans.Persistence.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Fleans.Persistence;

internal static class FleanModelConfiguration
{
    /// <summary>
    /// Shadow column on WorkflowInstances: the journal version the projected row (and, once
    /// completed, its details) reflects. The projector writes only past it, so a repeated or late
    /// notification never rolls the row back (#861). Persistence-only — the domain state does not
    /// know about it.
    /// </summary>
    public const string ProjectedVersion = "ProjectedVersion";

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkflowInstanceState>(entity =>
        {
            entity.ToTable("WorkflowInstances");
            entity.HasKey(e => e.Id);
            entity.Property<int>(ProjectedVersion);

            entity.HasMany(e => e.Entries)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.VariableStates)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.ConditionSequenceStates)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.ProcessDefinitionId).HasMaxLength(512);

            // #824: filterable via Sieve ("the process for order 123").
            entity.Property(e => e.BusinessId).HasMaxLength(BusinessIdRules.MaxLength);
            entity.HasIndex(e => e.BusinessId);

            // DateTimeOffset columns (CreatedAt / ExecutionStartedAt / CompletedAt) are stored
            // natively in the shared model. Provider packages may override this — e.g. the
            // SQLite provider applies a string converter via its IModelCustomizer because SQLite
            // does not support DateTimeOffset in ORDER BY.

            // The members below are grain state with no read-model columns. The grain restores them
            // from its snapshot (WorkflowSnapshots) and the journal, never from this projection.
            // User tasks are queried from the UserTasks table, written by UserTaskGrain.
            entity.Ignore(e => e.UserTasks);
            entity.Ignore(e => e.CompensationLog);
            entity.Ignore(e => e.ActiveCompensationWalks);
            entity.Ignore(e => e.NextCompensationSequence);
            entity.Ignore(e => e.TransactionOutcomes);
            entity.Ignore(e => e.ScopeHostExecutionScopes);
            entity.Ignore(e => e.PendingOperations);
            entity.Ignore(e => e.AppliedOperations);
            entity.Ignore(e => e.AppliedMessageDeliveries);
            entity.Ignore(e => e.DetachedScopes);
            entity.Ignore(e => e.HasPrunedHistory);
            entity.Ignore(e => e.Migrations);

            entity.HasMany(e => e.TimerCycleTracking)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.ProcessDefinitionId);
            // Retention purge (#862) selects finished instances by CompletedAt, oldest first.
            entity.HasIndex(e => e.CompletedAt);

            entity.HasOne<ProcessDefinition>()
                .WithMany()
                .HasForeignKey(e => e.ProcessDefinitionId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ActivityInstanceEntry>(entity =>
        {
            entity.ToTable("WorkflowActivityInstanceEntries");
            entity.HasKey(e => e.ActivityInstanceId);
            entity.Property<DateTimeOffset>(IReadModelRetention.InstanceCompletedAt);

            entity.Property(e => e.ActivityId).HasMaxLength(256);
            entity.Property(e => e.ActivityType).HasMaxLength(256);
            entity.Property(e => e.ErrorCode).HasMaxLength(256);
            entity.Property(e => e.ErrorMessage).HasMaxLength(2000);
            entity.Property(e => e.CancellationReason).HasMaxLength(2000);
            entity.Ignore(e => e.ErrorState);
            // Grain state only — the activity's io-mapping input scope, restored from the journal.
            entity.Ignore(e => e.InputScopeId);
            entity.Ignore(e => e.ExecutionVariablesId);
            // Grain state only — the dispatch holding a custom task (#818), restored from the journal.
            entity.Ignore(e => e.CustomTaskClaimId);
            entity.Ignore(e => e.CustomTaskClaimUntil);
        });

        modelBuilder.Entity<WorkflowVariablesState>(entity =>
        {
            entity.ToTable("WorkflowVariableStates");
            entity.HasKey(e => e.Id);
            entity.Property<DateTimeOffset>(IReadModelRetention.InstanceCompletedAt);

            // Compared as JSON: without a comparer EF compares the ExpandoObject by reference and
            // rewrites every scope's JSON on each write of a completed instance (#861).
            entity.Property(e => e.Variables)
                .HasColumnName("Variables")
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<ExpandoObject>(v) ?? new ExpandoObject())
                .Metadata.SetValueComparer(
                    new ValueComparer<ExpandoObject>(
                        (a, b) => JsonConvert.SerializeObject(a) == JsonConvert.SerializeObject(b),
                        v => JsonConvert.SerializeObject(v).GetHashCode(),
                        v => JsonConvert.DeserializeObject<ExpandoObject>(JsonConvert.SerializeObject(v)) ?? new ExpandoObject()));
        });

        modelBuilder.Entity<ConditionSequenceState>(entity =>
        {
            entity.ToTable("WorkflowConditionSequenceStates");
            entity.HasKey(e => new { e.GatewayActivityInstanceId, e.ConditionalSequenceFlowId });
            entity.Property<DateTimeOffset>(IReadModelRetention.InstanceCompletedAt);

            entity.Property(e => e.ConditionalSequenceFlowId).HasMaxLength(256);
        });

        modelBuilder.Entity<GatewayForkState>(entity =>
        {
            entity.ToTable("GatewayForks");
            entity.HasKey(e => e.ForkInstanceId);

            entity.Property(e => e.CreatedTokenIds)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<Guid>>(v) ?? new List<Guid>());
        });

        modelBuilder.Entity<ComplexGatewayJoinState>(entity =>
        {
            entity.ToTable("ComplexGatewayJoinStates");
            // One join per gateway and scope instance (#839): the first arriving token names it.
            entity.HasKey(e => new { e.WorkflowInstanceId, e.FirstActivityInstanceId });

            entity.Property(e => e.GatewayActivityId).HasMaxLength(256);
            entity.Property(e => e.ActivationCondition).HasMaxLength(1024);
        });

        modelBuilder.Ignore<ConditionalEventWatcherState>();

        modelBuilder.Entity<WorkflowInstanceState>(entity =>
        {
            entity.HasMany(e => e.GatewayForks)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.ComplexGatewayJoinStates)
                .WithOne()
                .HasForeignKey(e => e.WorkflowInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TimerCycleTrackingState>(entity =>
        {
            entity.ToTable("TimerCycleTracking");
            entity.HasKey(e => new { e.HostActivityInstanceId, e.TimerActivityId });

            entity.Property(e => e.TimerActivityId).HasMaxLength(256);
            entity.Property(e => e.TimerExpression).HasMaxLength(512);
            // Read only by the engine from the snapshot (Orleans binary), never from this table (#1137).
            entity.Ignore(e => e.FiredDueAt);
        });

        modelBuilder.Entity<TimerStartEventSchedulerState>(entity =>
        {
            entity.ToTable("TimerSchedulers");
            entity.HasKey(e => e.Key);

            entity.Property(e => e.Key).HasMaxLength(256);
            entity.Property(e => e.ETag).HasMaxLength(64);
            entity.Property(e => e.ProcessDefinitionId).HasMaxLength(512);
        });

        modelBuilder.Entity<MessageCorrelationState>(entity =>
        {
            entity.ToTable("MessageCorrelations");
            entity.HasKey(e => e.Key);

            entity.Property(e => e.Key).HasMaxLength(MessageCorrelationKey.MaxLength);
            entity.Property(e => e.ETag).HasMaxLength(64);

            entity.Ignore(e => e.Status);
            entity.Ignore(e => e.Pending);

            entity.HasOne(e => e.Subscription)
                .WithOne()
                .HasForeignKey<MessageSubscription>(s => s.MessageName)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageSubscription>(sub =>
        {
            sub.ToTable("MessageSubscriptions");
            sub.HasKey(s => s.MessageName);
            sub.Property(s => s.MessageName).HasMaxLength(MessageCorrelationKey.MaxLength);
            // Unescaped key part of MessageName, so never longer than it.
            sub.Property(s => s.CorrelationKey).HasMaxLength(MessageCorrelationKey.MaxLength);
            sub.Property(s => s.ActivityId).HasMaxLength(256);
        });

        modelBuilder.Entity<SignalCorrelationState>(entity =>
        {
            // One row per bucket of a signal name (SignalCorrelationOptions.BucketCount).
            entity.ToTable("SignalCorrelations");
            entity.HasKey(e => new { e.SignalName, e.Bucket });
            entity.Property(e => e.SignalName).HasMaxLength(512);
            entity.Property(e => e.ETag).HasMaxLength(64);

            // In-memory change set the storage reads to write only the affected rows (#859).
            entity.Ignore(e => e.AddedSubscriptions);
            entity.Ignore(e => e.RemovedSubscriptionKeys);
            entity.Ignore(e => e.SubscriptionsCleared);

            entity.HasMany(e => e.Subscriptions)
                .WithOne()
                .HasForeignKey(s => new { s.SignalName, s.Bucket })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SignalSubscription>(sub =>
        {
            sub.ToTable("SignalSubscriptions");
            // Bucket second: the broadcast clear deletes by (SignalName, Bucket) on the key's prefix.
            sub.HasKey(s => new { s.SignalName, s.Bucket, s.WorkflowInstanceId, s.ActivityId, s.HostActivityInstanceId });
            sub.Property(s => s.SignalName).HasMaxLength(512);
            sub.Property(s => s.ActivityId).HasMaxLength(256);
        });

        // BREAKING CHANGE: MessageStartEventListenerState persistence migrated from JSON
        // ProcessDefinitionKeys column to a separate MessageStartEventRegistrations join table.
        // Existing databases will lose message start event registrations on upgrade.
        // After upgrading, re-deploy all workflows with message start events to re-register.
        modelBuilder.Entity<MessageStartEventListenerState>(entity =>
        {
            entity.ToTable("MessageStartEventListeners");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(512);
            entity.Property(e => e.ETag).HasMaxLength(64);
            entity.Ignore(e => e.ProcessDefinitionKeys);
        });

        modelBuilder.Entity<SignalStartEventListenerState>(entity =>
        {
            entity.ToTable("SignalStartEventListeners");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(512);
            entity.Property(e => e.ETag).HasMaxLength(64);
            entity.Ignore(e => e.ProcessDefinitionKeys);
        });

        modelBuilder.Entity<MessageStartEventRegistration>(entity =>
        {
            entity.ToTable("MessageStartEventRegistrations");
            entity.HasKey(e => new { e.MessageName, e.ProcessDefinitionKey });
            entity.Property(e => e.MessageName).HasMaxLength(512);
            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
        });

        modelBuilder.Entity<SignalStartEventRegistration>(entity =>
        {
            entity.ToTable("SignalStartEventRegistrations");
            entity.HasKey(e => new { e.SignalName, e.ProcessDefinitionKey });
            entity.Property(e => e.SignalName).HasMaxLength(512);
            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
        });

        modelBuilder.Entity<UserTaskState>(entity =>
        {
            entity.ToTable("UserTasks");
            entity.HasKey(e => e.ActivityInstanceId);

            entity.Property(e => e.ActivityId).HasMaxLength(256);
            entity.Property(e => e.Assignee).HasMaxLength(256);
            entity.Property(e => e.ClaimedBy).HasMaxLength(256);
            entity.Property(e => e.ETag).HasMaxLength(64);

            entity.Property(e => e.CandidateGroups)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<string>>(v) ?? new List<string>());

            entity.Property(e => e.CandidateUsers)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<string>>(v) ?? new List<string>());

            entity.Property(e => e.ExpectedOutputVariables)
                .HasConversion(
                    v => v == null ? null : JsonConvert.SerializeObject(v),
                    v => v == null ? null : JsonConvert.DeserializeObject<List<string>>(v));

            // CreatedAt is stored natively; SQLite provider package overrides this with a
            // string converter (see SqliteModelCustomizer).

            // No foreign key to WorkflowInstances: that row is a read model the projector writes
            // asynchronously (#861), and a user task registers in the turn that starts its
            // instance — before the row exists. Grain storage must not depend on the read model.
            entity.HasIndex(e => e.WorkflowInstanceId);
        });

        modelBuilder.Entity<DeploymentRequestState>(entity =>
        {
            entity.ToTable("DeploymentRequests");
            entity.HasKey(e => e.Id);
            entity.Ignore(e => e.Warnings);

            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
            entity.Property(e => e.BpmnXml);
            entity.Property(e => e.RequestedBy).HasMaxLength(256);
            entity.Property(e => e.ClosedBy).HasMaxLength(256);
            entity.Property(e => e.DeployedProcessDefinitionId).HasMaxLength(512);
            entity.Property(e => e.ETag).HasMaxLength(64);

            entity.Property(e => e.Approvals)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<DeploymentApproval>>(v) ?? new List<DeploymentApproval>(),
                    new ValueComparer<List<DeploymentApproval>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.GetHashCode())),
                        v => v.ToList()));

            entity.Property(e => e.ReviewerGroups)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<string>>(v) ?? new List<string>(),
                    new ValueComparer<List<string>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.GetHashCode())),
                        v => v.ToList()));

            // Timestamps are stored natively; SQLite provider package overrides them with a
            // string converter (see SqliteModelCustomizer).

            // The review queue lists open requests newest first.
            entity.HasIndex(e => new { e.Status, e.RequestedAt });
        });

        // One row per message name + idempotency key (#743); expiry purge uses ReceivedAt (#977).
        modelBuilder.Entity<MessageDeduplicationState>(entity =>
        {
            entity.ToTable("MessageDeduplications");
            entity.HasKey(e => e.Key);
            entity.HasIndex(e => e.ReceivedAt);
            entity.Property(e => e.Key).HasMaxLength(MessageCorrelationKey.MaxLength);
            entity.Property(e => e.ETag).HasMaxLength(64);

            entity.Property(e => e.PlannedStarts)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<PlannedStart>>(v) ?? new List<PlannedStart>(),
                    new ValueComparer<List<PlannedStart>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.GetHashCode())),
                        v => v.ToList()));

            entity.Property(e => e.StartedInstanceIds)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<Guid>>(v) ?? new List<Guid>(),
                    new ValueComparer<List<Guid>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.GetHashCode())),
                        v => v.ToList()));

            // ReceivedAt is stored natively; SQLite provider package overrides it with a string
            // converter (see SqliteModelCustomizer).
        });

        modelBuilder.Entity<ProcessDefinition>(entity =>
        {
            entity.ToTable("ProcessDefinitions");
            entity.HasKey(e => e.ProcessDefinitionId);

            entity.Property(e => e.ProcessDefinitionId).HasMaxLength(512);
            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
            entity.Property(e => e.ETag).HasMaxLength(64);
            entity.Property(e => e.BpmnXml);

            entity.HasIndex(e => e.ProcessDefinitionKey);

            entity.Property(e => e.IsActive).HasDefaultValue(true);

            // DeployedAt is stored natively; SQLite provider package overrides this with a
            // string converter (see SqliteModelCustomizer).

            var jsonSettings = new JsonSerializerSettings
            {
                TypeNameHandling = TypeNameHandling.Auto,
                PreserveReferencesHandling = PreserveReferencesHandling.Objects,
                SerializationBinder = new DomainAssemblySerializationBinder()
            };

            entity.Property(e => e.Workflow)
                .HasColumnName("Workflow")
                .HasConversion(
                    v => JsonConvert.SerializeObject(v, jsonSettings),
                    v => JsonConvert.DeserializeObject<WorkflowDefinition>(v, jsonSettings)!)
                .Metadata.SetValueComparer(
                    new ValueComparer<WorkflowDefinition>(
                        (a, b) => JsonConvert.SerializeObject(a, jsonSettings) ==
                                  JsonConvert.SerializeObject(b, jsonSettings),
                        v => JsonConvert.SerializeObject(v, jsonSettings).GetHashCode(),
                        v => JsonConvert.DeserializeObject<WorkflowDefinition>(
                            JsonConvert.SerializeObject(v, jsonSettings), jsonSettings)!));
        });

        modelBuilder.Entity<ConditionalStartEventListenerState>(entity =>
        {
            entity.ToTable("ConditionalStartEventListeners");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(512);
            entity.Property(e => e.ETag).HasMaxLength(64);
            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
            entity.Property(e => e.ActivityId).HasMaxLength(256);
            entity.Property(e => e.ConditionExpression).HasMaxLength(4000);
        });

        modelBuilder.Entity<ConditionalStartEntryState>(entity =>
        {
            entity.ToTable("ConditionalStartEventRegistryEntries");
            entity.HasKey(e => new { e.ProcessDefinitionKey, e.ActivityId });
            entity.Property(e => e.ProcessDefinitionKey).HasMaxLength(256);
            entity.Property(e => e.ActivityId).HasMaxLength(256);
            entity.Property(e => e.ConditionExpression).HasMaxLength(4000);
        });

        modelBuilder.Entity<CustomTaskCatalogRowState>(entity =>
        {
            entity.ToTable("CustomTaskCatalogEntries");
            entity.HasKey(e => new { e.TaskType, e.SiloName });
            entity.Property(e => e.TaskType).HasMaxLength(128);
            entity.Property(e => e.SiloName).HasMaxLength(256);
            entity.Property(e => e.DisplayName).HasMaxLength(256);
            entity.Property(e => e.Category).HasMaxLength(CustomTaskAccessRules.MaxCategoryLength);
            entity.Property(e => e.Version).HasMaxLength(CustomTaskVersions.MaxLength);
            // ParameterSchemaJson is the JSON-serialized CustomTaskParameterSchema; provider
            // default text type (TEXT on SQLite, text on PostgreSQL) handles the size.
        });

        modelBuilder.Entity<CustomTaskPrivateAccessState>(entity =>
        {
            entity.ToTable("CustomTaskPrivateAccess");
            entity.HasKey(e => e.TaskType);
            entity.Property(e => e.TaskType).HasMaxLength(128);
            entity.Property(e => e.AllowedProcessKeys)
                .HasConversion(
                    v => JsonConvert.SerializeObject(v),
                    v => JsonConvert.DeserializeObject<List<string>>(v) ?? new List<string>(),
                    new ValueComparer<List<string>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.GetHashCode())),
                        v => v.ToList()));
        });
    }

    /// <summary>
    /// The journal store's model (<see cref="FleanJournalDbContext"/>): the event batches and the
    /// snapshots, nothing else. Both are keyed by <c>InstanceId</c> first — the shard key of a
    /// distributed journal (Citus) — and every query on them filters by it.
    /// </summary>
    public static void ConfigureJournal(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkflowEventBatchEntity>(entity =>
        {
            entity.ToTable("WorkflowEventBatches");
            // The key is the append's concurrency check — see WorkflowEventBatchEntity.
            entity.HasKey(e => new { e.InstanceId, e.FirstVersion });
            entity.Property(e => e.Payload).IsRequired();
        });

        modelBuilder.Entity<WorkflowSnapshotEntity>(entity =>
        {
            entity.ToTable("WorkflowSnapshots");
            entity.HasKey(e => e.InstanceId);
            entity.Property(e => e.Payload).IsRequired();
        });
    }
}

/// <summary>
/// Restricts TypeNameHandling deserialization for the ProcessDefinitions.Workflow
/// column to types from <see cref="Fleans.Domain"/> and the curated BCL allowlist
/// in <see cref="JsonAssemblyAllowList"/>. The previous "any assembly whose name
/// starts with 'System.'" check allowed classic Newtonsoft gadget types
/// (<c>System.Diagnostics.Process</c> and friends) through; this binder closes
/// that defense-in-depth gap.
/// </summary>
internal sealed class DomainAssemblySerializationBinder : DefaultSerializationBinder
{
    private static readonly Assembly DomainAssembly = typeof(WorkflowDefinition).Assembly;

    public override Type BindToType(string? assemblyName, string typeName)
    {
        var type = base.BindToType(assemblyName, typeName);
        if (type.Assembly != DomainAssembly && !JsonAssemblyAllowList.IsAllowedBclAssembly(type.Assembly))
            throw new JsonSerializationException(
                $"Deserialization of type '{type.FullName}' from assembly '{type.Assembly.FullName}' is not allowed. " +
                $"Only types from '{DomainAssembly.GetName().Name}' and a curated BCL allowlist are permitted.");
        return type;
    }
}
