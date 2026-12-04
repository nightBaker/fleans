using Fleans.Application.LifecycleEvents;
using Fleans.Application.Deployments;
using Fleans.Application.Effects;
using Fleans.Application.ExternalTasks;
using Fleans.Application.ExternalTasks.Grpc;
using Fleans.Application.Grains;
using Fleans.Application.InstanceMigration;
using Fleans.Application.Projections;
using Fleans.Application.StartEvents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Runtime;

namespace Fleans.Application
{
    public static class ApplicationDependencyInjection
    {
        public static void AddApplication(this IServiceCollection services)
        {
            services.AddOptions<WorkflowVariablesOptions>()
                .BindConfiguration(WorkflowVariablesOptions.SectionName)
                .Validate(o => o.MaxSizeBytes > 0, "Fleans:Variables:MaxSizeBytes must be greater than 0.")
                .ValidateOnStart();

            services.AddOptions<WorkerEvaluatorOptions>()
                .BindConfiguration(WorkerEvaluatorOptions.SectionName)
                .Validate(o => o.EvaluatorKeyCount > 0, "Fleans:Worker:EvaluatorKeyCount must be greater than 0.")
                .Validate(o => o.ScriptResultTimeout > TimeSpan.Zero, "Fleans:Worker:ScriptResultTimeout must be greater than 0.")
                .ValidateOnStart();

            services.AddOptions<SignalCorrelationOptions>()
                .BindConfiguration(SignalCorrelationOptions.SectionName)
                .Validate(o => o.BucketCount > 0, "Fleans:Signals:BucketCount must be greater than 0.")
                .Validate(o => o.DeliveryConcurrency > 0, "Fleans:Signals:DeliveryConcurrency must be greater than 0.")
                .ValidateOnStart();

            services.AddOptions<TimerDeliveryOptions>()
                .BindConfiguration(TimerDeliveryOptions.SectionName)
                .Validate(o => o.DeliveryConcurrency > 0, "Fleans:Timers:DeliveryConcurrency must be greater than 0.")
                .ValidateOnStart();
            services.AddSingleton<TimerDeliveryLimiter>();

            services.AddOptions<DeploymentApprovalOptions>()
                .BindConfiguration(DeploymentApprovalOptions.SectionName)
                .Validate(o => o.RequiredApprovals >= 0, "Fleans:Deployments:RequiredApprovals can't be negative.")
                .ValidateOnStart();

            services.AddOptions<WorkflowInstanceOptions>()
                .BindConfiguration(WorkflowInstanceOptions.SectionName)
                .Validate(o => o.IdleCollectionAge > TimeSpan.FromMinutes(1),
                    "Fleans:Instances:IdleCollectionAge must be longer than Orleans' collection quantum (1 minute).")
                .ValidateOnStart();
            // Waiting instances leave memory after IdleCollectionAge instead of Orleans' 15 minutes.
            services.AddOptions<GrainCollectionOptions>()
                .Configure<IOptions<WorkflowInstanceOptions>>((collection, instances) =>
                    collection.ClassSpecificCollectionAge[typeof(WorkflowInstance).FullName!] = instances.Value.IdleCollectionAge);
            services.AddOptions<ProjectorOptions>()
                .BindConfiguration(ProjectorOptions.SectionName)
                .Validate(o => o.MaxBatchSize is >= 1 and <= ProjectorOptions.MaxBatchSizeLimit,
                    $"Fleans:Projector:MaxBatchSize must be between 1 and {ProjectorOptions.MaxBatchSizeLimit}.")
                .Validate(o => o.MaxBatchDelayMs >= 0, "Fleans:Projector:MaxBatchDelayMs can't be negative.")
                .Validate(o => o.MaxConcurrentBatches >= 1, "Fleans:Projector:MaxConcurrentBatches must be at least 1.")
                .Validate(o => o.BucketCount is >= 1 and <= ProjectorOptions.MaxBucketCount,
                    $"Fleans:Projector:BucketCount must be between 1 and {ProjectorOptions.MaxBucketCount}.")
                .Validate(o => o.MaxConcurrentReplays is >= 1 and <= ProjectorOptions.MaxConcurrentReplaysLimit,
                    $"Fleans:Projector:MaxConcurrentReplays must be between 1 and {ProjectorOptions.MaxConcurrentReplaysLimit}.")
                .ValidateOnStart();

            services.AddOptions<ExternalTaskOptions>()
                .BindConfiguration(ExternalTaskOptions.SectionName)
                .Validate(o => o.HeartbeatInterval > TimeSpan.Zero, "Fleans:ExternalTasks:HeartbeatInterval must be positive.")
                .Validate(o => o.WorkerTimeout > o.HeartbeatInterval,
                    "Fleans:ExternalTasks:WorkerTimeout must exceed Fleans:ExternalTasks:HeartbeatInterval.")
                .Validate(o => o.ExecutionTimeout > TimeSpan.Zero, "Fleans:ExternalTasks:ExecutionTimeout must be positive.")
                .ValidateOnStart();
            // The gRPC worker connections this process holds (Fleans.Api's ExternalTaskWorkerGrpcService).
            services.AddSingleton<ExternalTaskWorkerConnections>();
            // Who may run which task types (#1168); Fleans.Api replaces it when authentication is on.
            services.TryAddSingleton<IExternalTaskWorkerAccess, AllowAnyExternalTaskWorker>();

            services.AddOptions<LifecycleEventOptions>()
                .BindConfiguration(LifecycleEventOptions.SectionName)
                .Validate(o => o.MaxSubscribers > 0, "Fleans:LifecycleEvents:MaxSubscribers must be greater than 0.")
                .Validate(o => o.RefreshInterval > TimeSpan.Zero, "Fleans:LifecycleEvents:RefreshInterval must be positive.")
                .Validate(o => o.HeartbeatInterval > TimeSpan.Zero, "Fleans:LifecycleEvents:HeartbeatInterval must be positive.")
                .Validate(o => o.SubscriberTimeout > o.HeartbeatInterval,
                    "Fleans:LifecycleEvents:SubscriberTimeout must exceed Fleans:LifecycleEvents:HeartbeatInterval.")
                .Validate(o => o.MaxQueuedEvents >= 1, "Fleans:LifecycleEvents:MaxQueuedEvents must be at least 1.")
                .ValidateOnStart();
            // Silo side: sends each instance's public lifecycle events to the subscribers (#1166).
            services.AddSingleton<LifecycleEventFanout>();
            services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp => sp.GetRequiredService<LifecycleEventFanout>());

            services.AddOptions<InstanceMigrationOptions>()
                .BindConfiguration(InstanceMigrationOptions.SectionName)
                .Validate(o => o.MaxBatchSize >= 1, "Fleans:Migration:MaxBatchSize must be at least 1.")
                .Validate(o => o.MaxParallelism >= 1, "Fleans:Migration:MaxParallelism must be at least 1.")
                .ValidateOnStart();
            services.AddSingleton<IInstanceMigrationService, InstanceMigrationService>();

            services.AddSingleton<IWorkflowCommandService, WorkflowCommandService>();
            services.AddSingleton<ICompensationLogService, CompensationLogService>();
            services.AddSingleton<WorkflowDefinitionCache>();
            services.AddSingleton<WorkflowExpressionValidator>();
            services.AddSingleton<ProjectionBatcher>();
            services.AddSingleton<ProjectionReplaySlots>();
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<StartEventSubscriptionCache>();
            services.AddSingleton<StartEventLauncher>();

            services.AddSingleton<EffectDispatcher>();
            services.AddSingleton<IEffectHandler, TimerEffectHandler>();
            services.AddSingleton<IEffectHandler, MessageEffectHandler>();
            services.AddSingleton<IEffectHandler, SignalEffectHandler>();
            services.AddSingleton<IEffectHandler, UserTaskEffectHandler>();
            services.AddSingleton<IEffectHandler, WorkflowLifecycleEffectHandler>();
            services.AddSingleton<IEffectHandler, CustomTaskEffectHandler>();
        }
    }
}
