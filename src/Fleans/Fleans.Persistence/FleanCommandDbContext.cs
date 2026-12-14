using Fleans.Domain;
using Fleans.Domain.States;
using Microsoft.EntityFrameworkCore;

namespace Fleans.Persistence;

public class FleanCommandDbContext : DbContext
{
    public DbSet<WorkflowInstanceState> WorkflowInstances => Set<WorkflowInstanceState>();
    public DbSet<ActivityInstanceEntry> WorkflowActivityInstanceEntries => Set<ActivityInstanceEntry>();
    public DbSet<WorkflowVariablesState> WorkflowVariableStates => Set<WorkflowVariablesState>();
    public DbSet<ConditionSequenceState> WorkflowConditionSequenceStates => Set<ConditionSequenceState>();
    public DbSet<ProcessDefinition> ProcessDefinitions => Set<ProcessDefinition>();
    public DbSet<TimerStartEventSchedulerState> TimerSchedulers => Set<TimerStartEventSchedulerState>();
    public DbSet<MessageCorrelationState> MessageCorrelations => Set<MessageCorrelationState>();
    public DbSet<MessageSubscription> MessageSubscriptions => Set<MessageSubscription>();
    public DbSet<SignalCorrelationState> SignalCorrelations => Set<SignalCorrelationState>();
    public DbSet<MessageStartEventListenerState> MessageStartEventListeners => Set<MessageStartEventListenerState>();
    public DbSet<SignalSubscription> SignalSubscriptions => Set<SignalSubscription>();
    public DbSet<SignalStartEventListenerState> SignalStartEventListeners => Set<SignalStartEventListenerState>();
    public DbSet<MessageStartEventRegistration> MessageStartEventRegistrations => Set<MessageStartEventRegistration>();
    public DbSet<SignalStartEventRegistration> SignalStartEventRegistrations => Set<SignalStartEventRegistration>();
    public DbSet<UserTaskState> UserTasks => Set<UserTaskState>();
    public DbSet<ConditionalStartEventListenerState> ConditionalStartEventListeners => Set<ConditionalStartEventListenerState>();
    public DbSet<ConditionalStartEntryState> ConditionalStartEventRegistryEntries => Set<ConditionalStartEntryState>();
    public DbSet<CustomTaskCatalogRowState> CustomTaskCatalogEntries => Set<CustomTaskCatalogRowState>();
    public DbSet<CustomTaskPrivateAccessState> CustomTaskPrivateAccess => Set<CustomTaskPrivateAccessState>();
    public DbSet<DeploymentRequestState> DeploymentRequests => Set<DeploymentRequestState>();
    public DbSet<MessageDeduplicationState> MessageDeduplications => Set<MessageDeduplicationState>();

    public FleanCommandDbContext(DbContextOptions<FleanCommandDbContext> options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        FleanModelConfiguration.Configure(modelBuilder);
    }

    // Both overloads of each end here, so every save fills the definitions' list columns (#1224).
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ProcessDefinitionListColumns.Fill(ChangeTracker);
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ProcessDefinitionListColumns.Fill(ChangeTracker);
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}
