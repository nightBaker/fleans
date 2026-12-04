using Fleans.Application.CustomTasks;
using System.Dynamic;
using Fleans.Application.ExternalTasks.Protocol;
using Fleans.Application.Grains;
using Fleans.Domain;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Fleans.Application.ExternalTasks.Grpc;

/// <summary>
/// The engine side of the external-task worker protocol (<c>external_task_worker.proto</c>), hosted
/// by Fleans.Api. A <c>Subscribe</c> stream becomes a <see cref="WorkerConnection"/>: an
/// <see cref="IExternalTaskWorker"/> observer joined to the <see cref="IExternalTaskWorkerPoolGrain"/>
/// of each task type the worker announced (and registered in the catalog), renewed on every
/// heartbeat and removed when the stream closes — at which point the tasks the worker had not
/// reported are abandoned, so their dispatchers let the stream redeliver them.
/// <c>CompleteTask</c> / <c>FailTask</c> / <c>DeferTask</c> hand the outcome to the
/// <see cref="IExternalTaskDispatcherGrain"/> named by the task token.
/// <para>
/// Access (#1168): the endpoint's role policy lets a caller in; <see cref="IExternalTaskWorkerAccess"/>
/// then names it and limits the task types it may subscribe to, and a task dispatched to an
/// identity can only be reported by that identity.
/// </para>
/// </summary>
public sealed partial class ExternalTaskWorkerGrpcService : ExternalTaskWorker.ExternalTaskWorkerBase
{
    private const int MaxWorkerNameLength = 256;
    private const int MaxTaskTypeLength = 128;
    private const int MaxTaskTypesPerWorker = 256;
    private const int MaxDisplayIdentityLength = 64;

    private readonly IGrainFactory _grainFactory;
    private readonly ExternalTaskWorkerConnections _connections;
    private readonly IExternalTaskWorkerAccess _access;
    private readonly ExternalTaskOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExternalTaskWorkerGrpcService> _logger;

    public ExternalTaskWorkerGrpcService(
        IGrainFactory grainFactory,
        ExternalTaskWorkerConnections connections,
        IExternalTaskWorkerAccess access,
        IOptions<ExternalTaskOptions> options,
        TimeProvider timeProvider,
        ILogger<ExternalTaskWorkerGrpcService> logger)
    {
        _grainFactory = grainFactory;
        _connections = connections;
        _access = access;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public override async Task Subscribe(
        SubscribeRequest request, IServerStreamWriter<WorkerCommand> responseStream, ServerCallContext context)
    {
        var caller = _access.Resolve(context);
        // The catalog and the logs show who authenticated, not only the name the worker chose.
        var workerName = caller.DisplayName is null
            ? request.WorkerName
            : $"{request.WorkerName} [{Truncate(caller.DisplayName, MaxDisplayIdentityLength)}]";
        var subscriptions = ToSubscriptions(request, workerName);
        var denied = subscriptions.Select(s => s.Registration.TaskType).Where(t => !caller.MayHandle(t)).ToList();
        if (denied.Count > 0)
        {
            var list = string.Join(", ", denied);
            LogSubscribeDenied(workerName, list);
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                $"The caller may not run task types: {list}. Grant them in the token's task-type claim."));
        }
        var connection = new WorkerConnection(workerName, caller.Identity, _timeProvider);
        // Orleans holds observers weakly: `connection` stays referenced until the stream closes.
        var worker = _grainFactory.CreateObjectReference<IExternalTaskWorker>(connection);
        _connections.Add(connection);
        var ct = context.CancellationToken;
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? heartbeats = null;
        try
        {
            try
            {
                await RenewAsync(connection, worker, subscriptions);
            }
            catch (WorkerRefusedException ex)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
            }
            catch (Exception ex)
            {
                LogSubscribeFailed(ex, connection.WorkerName);
                throw new RpcException(new Status(StatusCode.Unavailable, "The engine could not register the worker; retry."));
            }

            LogConnected(connection.WorkerName, connection.ConnectionId, string.Join(", ", subscriptions.Select(s => s.Registration.TaskType)));
            heartbeats = HeartbeatAsync(connection, worker, subscriptions, heartbeatStop.Token);

            await foreach (var command in connection.Commands.ReadAllAsync(ct))
                await responseStream.WriteAsync(command, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The worker closed the stream, or this process is shutting down.
        }
        finally
        {
            await heartbeatStop.CancelAsync();
            if (heartbeats is not null)
                await heartbeats;
            _connections.Remove(connection);
            await DisconnectAsync(connection, subscriptions);
            _grainFactory.DeleteObjectReference<IExternalTaskWorker>(worker);
        }
    }

    public override async Task<CompleteTaskResponse> CompleteTask(CompleteTaskRequest request, ServerCallContext context)
    {
        var (activityInstanceId, dispatchId) = ParseToken(request.TaskToken);
        var result = ParseJsonObject(request.ResultJson, "result_json");

        var caller = _access.Resolve(context).Identity;
        var report = await _grainFactory.GetGrain<IExternalTaskDispatcherGrain>(activityInstanceId.ToString("D"))
            .Complete(dispatchId, result, caller);
        return Reported(report, request.TaskToken) ? new CompleteTaskResponse() : throw NotWaiting(request.TaskToken);
    }

    public override async Task<FailTaskResponse> FailTask(FailTaskRequest request, ServerCallContext context)
    {
        var (activityInstanceId, dispatchId) = ParseToken(request.TaskToken);
        var code = string.IsNullOrEmpty(request.Code) ? "500" : request.Code;

        var caller = _access.Resolve(context).Identity;
        var report = await _grainFactory.GetGrain<IExternalTaskDispatcherGrain>(activityInstanceId.ToString("D"))
            .Fail(dispatchId, code, request.Message, caller);
        return Reported(report, request.TaskToken) ? new FailTaskResponse() : throw NotWaiting(request.TaskToken);
    }

    public override async Task<DeferTaskResponse> DeferTask(DeferTaskRequest request, ServerCallContext context)
    {
        var (activityInstanceId, dispatchId) = ParseToken(request.TaskToken);

        var caller = _access.Resolve(context).Identity;
        var report = await _grainFactory.GetGrain<IExternalTaskDispatcherGrain>(activityInstanceId.ToString("D"))
            .Defer(dispatchId, caller);
        return Reported(report, request.TaskToken) ? new DeferTaskResponse() : throw NotWaiting(request.TaskToken);
    }

    /// <summary>
    /// Releases the task on this process unless the report came from the wrong identity — the
    /// real worker still holds it then. Throws <c>PermissionDenied</c> for the wrong identity.
    /// </summary>
    private bool Reported(ExternalTaskReportResult report, string taskToken)
    {
        if (report == ExternalTaskReportResult.WrongCaller)
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                "The task was dispatched to another worker identity; only it can report the outcome."));
        _connections.Release(taskToken);
        return report == ExternalTaskReportResult.Accepted;
    }

    private async Task RenewAsync(
        WorkerConnection connection, IExternalTaskWorker worker, IReadOnlyList<Subscription> subscriptions)
    {
        var catalog = _grainFactory.GetGrain<ICustomTaskCatalogGrain>(0);
        foreach (var (registration, variables) in subscriptions)
        {
            var wildcard = IsWildcard(registration.TaskType);
            // A wildcard has no versions and no contract: it never conflicts.
            var joined = await _grainFactory.GetGrain<IExternalTaskWorkerPoolGrain>(ExternalTaskWorkerPoolGrain.KeyFor(registration.TaskType))
                .Join(connection.ConnectionId, worker, variables,
                    wildcard ? null : registration.Version,
                    wildcard ? null : registration.ParameterSchema,
                    connection.Owner);
            if (!joined)
            {
                throw new WorkerRefusedException(
                    $"Task type '{registration.TaskType}' version {registration.Version}: a connected worker of this version declares different parameters. " +
                    "Give the plugin a new version, or stop the other worker.");
            }
            if (!wildcard)
                await catalog.RegisterWorker(registration);
        }
    }

    /// <summary>
    /// The connection can't join a pool. Subscribe refuses the whole stream, since one stream carries
    /// all of a host's task types; a renewal keeps trying on the next heartbeat.
    /// </summary>
    private sealed class WorkerRefusedException(string message) : Exception(message);

    private async Task HeartbeatAsync(
        WorkerConnection connection, IExternalTaskWorker worker, IReadOnlyList<Subscription> subscriptions,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.HeartbeatInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                connection.Heartbeat();
                // A task the dispatcher no longer waits for needs no abandoning.
                connection.ForgetAssignedBefore(_timeProvider.GetUtcNow() - _options.ExecutionTimeout - _options.WorkerTimeout);
                try
                {
                    await RenewAsync(connection, worker, subscriptions);
                }
                catch (Exception ex)
                {
                    LogRenewFailed(ex, connection.WorkerName);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DisconnectAsync(WorkerConnection connection, IReadOnlyList<Subscription> subscriptions)
    {
        var unreported = connection.Close();
        try
        {
            var catalog = _grainFactory.GetGrain<ICustomTaskCatalogGrain>(0);
            foreach (var (registration, _) in subscriptions)
            {
                await _grainFactory.GetGrain<IExternalTaskWorkerPoolGrain>(ExternalTaskWorkerPoolGrain.KeyFor(registration.TaskType))
                    .Leave(connection.ConnectionId);
                if (!IsWildcard(registration.TaskType))
                    await catalog.UnregisterWorker(registration.TaskType, connection.WorkerName);
            }
        }
        catch (Exception ex)
        {
            // The pools and the catalog drop the worker once its renewals stop.
            LogUnregisterFailed(ex, connection.WorkerName);
        }

        foreach (var token in unreported)
        {
            if (!ExternalTaskToken.TryParse(token, out var activityInstanceId, out var dispatchId))
                continue;
            try
            {
                await _grainFactory.GetGrain<IExternalTaskDispatcherGrain>(activityInstanceId.ToString("D")).Abandon(dispatchId);
            }
            catch (Exception ex)
            {
                // The dispatcher's execution timeout redelivers the task.
                LogAbandonFailed(ex, connection.WorkerName);
            }
        }

        LogDisconnected(connection.WorkerName, connection.ConnectionId, unreported.Count);
    }

    /// <summary>One task type of a worker: what the catalog lists, and the variables the worker declared for it.</summary>
    private sealed record Subscription(CustomTaskRegistration Registration, VariableSelection Variables);

    private static List<Subscription> ToSubscriptions(SubscribeRequest request, string workerName)
    {
        if (string.IsNullOrWhiteSpace(request.WorkerName) || request.WorkerName.Length > MaxWorkerNameLength)
            throw InvalidArgument($"worker_name must be 1–{MaxWorkerNameLength} characters.");
        if (request.TaskTypes.Count == 0)
            throw InvalidArgument("task_types must name at least one task type.");
        if (request.TaskTypes.Count > MaxTaskTypesPerWorker)
            throw InvalidArgument($"task_types holds more than {MaxTaskTypesPerWorker} task types.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subscriptions = new List<Subscription>(request.TaskTypes.Count);
        foreach (var taskType in request.TaskTypes)
        {
            if (string.IsNullOrWhiteSpace(taskType.TaskType) || taskType.TaskType.Length > MaxTaskTypeLength)
                throw InvalidArgument($"task_type must be 1–{MaxTaskTypeLength} characters.");
            var star = taskType.TaskType.IndexOf('*');
            if (star >= 0 && (star != taskType.TaskType.Length - 1 || star < 2 || taskType.TaskType[star - 1] != ':'))
                throw InvalidArgument($"task_type '{taskType.TaskType}': a wildcard must have the form '<scheme>:*'.");
            if (!seen.Add(taskType.TaskType))
                throw InvalidArgument($"task_type '{taskType.TaskType}' is listed twice.");

            var category = taskType.HasCategory ? taskType.Category : null;
            var visibility = taskType.Visibility switch
            {
                TaskVisibility.Public => CustomTaskVisibility.Public,
                TaskVisibility.Private => CustomTaskVisibility.Private,
                _ => throw InvalidArgument($"task_type '{taskType.TaskType}' has an unknown visibility."),
            };
            try
            {
                CustomTaskAccessRules.ValidateRegistration(taskType.TaskType, category, visibility, taskType.AllowedProcessKeys);
            }
            catch (ArgumentException ex)
            {
                throw InvalidArgument(ex.Message);
            }

            if (taskType.AllVariables && taskType.VariableNames.Count > 0)
                throw InvalidArgument($"task_type '{taskType.TaskType}' sets both all_variables and variable_names.");
            if (taskType.VariableNames.Any(string.IsNullOrWhiteSpace))
                throw InvalidArgument($"task_type '{taskType.TaskType}' has a blank entry in variable_names.");

            string? version = null;
            if (taskType.HasVersion)
            {
                if (!CustomTaskVersions.TryNormalize(taskType.Version, out var normalized))
                    throw InvalidArgument($"task_type '{taskType.TaskType}': version '{taskType.Version}' is not a semantic version.");
                version = normalized;
            }

            subscriptions.Add(new Subscription(
                new CustomTaskRegistration(
                    taskType.TaskType,
                    taskType.HasDisplayName ? taskType.DisplayName : null,
                    taskType.ParameterSchema is null ? null : ToSchema(taskType.TaskType, taskType.ParameterSchema),
                    workerName,
                    category,
                    visibility,
                    taskType.AllowedProcessKeys.ToList(),
                    version),
                new VariableSelection(taskType.AllVariables, taskType.VariableNames.ToList())));
        }
        return subscriptions;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";

    /// <summary>A <c>scheme:*</c> registration: it receives tasks, but no one can pick it in the editor.</summary>
    private static bool IsWildcard(string taskType) => taskType.EndsWith(":*", StringComparison.Ordinal);

    private static CustomTaskParameterSchema ToSchema(string taskType, ParameterSchema schema)
    {
        var parameters = new List<CustomTaskParameterSpec>(schema.Parameters.Count);
        foreach (var p in schema.Parameters)
        {
            var type = ToParameterType(p.Type);
            CustomTaskParameterType? itemType = p.HasItemType ? ToParameterType(p.ItemType) : null;
            if (type is CustomTaskParameterType.List or CustomTaskParameterType.Map
                && itemType is null or CustomTaskParameterType.List or CustomTaskParameterType.Map)
            {
                throw InvalidArgument(
                    $"Parameter '{p.Name}' of task type '{taskType}' is a {type}: item_type must name a non-collection type.");
            }
            parameters.Add(new CustomTaskParameterSpec(
                p.Name,
                p.HasDisplayName ? p.DisplayName : null,
                type,
                p.Required,
                p.HasDescription ? p.Description : null,
                p.HasDefaultValue ? p.DefaultValue : null,
                itemType));
        }
        return new CustomTaskParameterSchema(parameters);
    }

    private static CustomTaskParameterType ToParameterType(ParameterType type) => type switch
    {
        ParameterType.String => CustomTaskParameterType.String,
        ParameterType.Integer => CustomTaskParameterType.Integer,
        ParameterType.Boolean => CustomTaskParameterType.Boolean,
        ParameterType.Expression => CustomTaskParameterType.Expression,
        ParameterType.MultilineString => CustomTaskParameterType.MultilineString,
        ParameterType.List => CustomTaskParameterType.List,
        ParameterType.Map => CustomTaskParameterType.Map,
        _ => throw InvalidArgument($"Unknown parameter type {(int)type}."),
    };

    private static (Guid ActivityInstanceId, Guid DispatchId) ParseToken(string token) =>
        ExternalTaskToken.TryParse(token, out var activityInstanceId, out var dispatchId)
            ? (activityInstanceId, dispatchId)
            : throw InvalidArgument("task_token is not a token this engine issued.");

    private static ExpandoObject ParseJsonObject(string json, string field)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ExpandoObject();
        try
        {
            return JToken.Parse(json) is JObject
                ? JsonConvert.DeserializeObject<ExpandoObject>(json) ?? new ExpandoObject()
                : throw InvalidArgument($"{field} must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw InvalidArgument($"{field} is not valid JSON: {ex.Message}");
        }
    }

    private static RpcException InvalidArgument(string detail) => new(new Status(StatusCode.InvalidArgument, detail));

    private static RpcException NotWaiting(string token) => new(new Status(StatusCode.FailedPrecondition,
        $"The engine no longer waits for task {token}: it was cancelled, timed out, its worker disconnected, or it was already reported."));

    [LoggerMessage(EventId = 14540, Level = LogLevel.Information,
        Message = "External-task worker '{WorkerName}' connected (connection {ConnectionId}) for task types {TaskTypes}")]
    private partial void LogConnected(string workerName, string connectionId, string taskTypes);

    [LoggerMessage(EventId = 14541, Level = LogLevel.Information,
        Message = "External-task worker '{WorkerName}' disconnected (connection {ConnectionId}); {Unreported} unreported tasks abandoned for redelivery")]
    private partial void LogDisconnected(string workerName, string connectionId, int unreported);

    [LoggerMessage(EventId = 14542, Level = LogLevel.Error,
        Message = "External-task worker '{WorkerName}' could not be registered; its subscription is refused")]
    private partial void LogSubscribeFailed(Exception ex, string workerName);

    [LoggerMessage(EventId = 14543, Level = LogLevel.Warning,
        Message = "Renewing external-task worker '{WorkerName}' failed; retrying on the next heartbeat")]
    private partial void LogRenewFailed(Exception ex, string workerName);

    [LoggerMessage(EventId = 14544, Level = LogLevel.Warning,
        Message = "Unregistering disconnected external-task worker '{WorkerName}' failed; it expires after the worker timeout")]
    private partial void LogUnregisterFailed(Exception ex, string workerName);

    [LoggerMessage(EventId = 14545, Level = LogLevel.Warning,
        Message = "Abandoning a task of disconnected external-task worker '{WorkerName}' failed; the execution timeout redelivers it")]
    private partial void LogAbandonFailed(Exception ex, string workerName);

    [LoggerMessage(EventId = 14546, Level = LogLevel.Warning,
        Message = "External-task worker '{WorkerName}' refused: it may not run task types {TaskTypes}")]
    private partial void LogSubscribeDenied(string workerName, string taskTypes);
}
