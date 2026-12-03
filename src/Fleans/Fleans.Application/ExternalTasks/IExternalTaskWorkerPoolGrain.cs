using Fleans.Application.CustomTasks;
using Fleans.Application.Grains;
using Orleans.Concurrency;

namespace Fleans.Application.ExternalTasks;

/// <summary>
/// The connected workers implementing one external-task type, keyed by
/// <see cref="ExternalTaskWorkerPoolGrain.KeyFor"/>(task type). In memory only: the worker gRPC
/// service renews every membership on each heartbeat, so a reactivated pool refills within one
/// <c>Fleans:ExternalTasks:HeartbeatInterval</c>.
/// </summary>
public interface IExternalTaskWorkerPoolGrain : IGrainWithStringKey
{
    /// <summary>
    /// Adds or renews the worker behind <paramref name="connectionId"/>, which receives
    /// <paramref name="variables"/> with the tasks of this type. <c>false</c> refuses it: a live worker
    /// of the same <paramref name="version"/> declares different parameters. A worker without a version
    /// is never refused, so a plugin that hasn't adopted versions can still roll out without downtime.
    /// <paramref name="owner"/> is the authenticated identity of the connection (#1168): only it may
    /// report the tasks dispatched to this worker. <c>null</c> without authentication.
    /// </summary>
    Task<bool> Join(string connectionId, IExternalTaskWorker worker, VariableSelection variables,
        string? version = null, CustomTaskParameterSchema? schema = null, string? owner = null);

    /// <summary>Removes the worker behind <paramref name="connectionId"/>; no-op when absent.</summary>
    Task Leave(string connectionId);

    /// <summary>The workers renewed within <c>Fleans:ExternalTasks:WorkerTimeout</c>.</summary>
    [ReadOnly]
    Task<List<ExternalTaskPoolWorker>> GetWorkers();
}

/// <summary>A worker in a pool, and what it declared for the pool's task type.</summary>
[GenerateSerializer]
public sealed record ExternalTaskPoolWorker(
    [property: Id(0)] IExternalTaskWorker Worker,
    [property: Id(1)] VariableSelection Variables,
    [property: Id(2)] string? Version = null,
    [property: Id(3)] CustomTaskParameterSchema? ParameterSchema = null,
    [property: Id(4)] string? Owner = null);

/// <summary>
/// An external task's outcome, reported by a worker to the <see cref="ExternalTaskDispatcherGrain"/>
/// waiting for it. The calls interleave with that grain's stream delivery, which is what awaits them.
/// </summary>
public interface IExternalTaskDispatcherGrain : IGrainWithStringKey
{
    /// <summary>
    /// <paramref name="caller"/> is the reporting worker's authenticated identity (<c>null</c> without
    /// authentication); a task dispatched to a worker with an identity accepts only that identity (#1168).
    /// </summary>
    [AlwaysInterleave]
    Task<ExternalTaskReportResult> Complete(Guid dispatchId, System.Dynamic.ExpandoObject result, string? caller);

    /// <inheritdoc cref="Complete"/>
    [AlwaysInterleave]
    Task<ExternalTaskReportResult> Fail(Guid dispatchId, string code, string message, string? caller);

    /// <summary>
    /// The worker took the task; its outcome comes through the REST API. Same caller rule as
    /// <see cref="Complete"/>.
    /// </summary>
    [AlwaysInterleave]
    Task<ExternalTaskReportResult> Defer(Guid dispatchId, string? caller);

    /// <summary>
    /// The worker that got <paramref name="dispatchId"/> disconnected before reporting: stop
    /// waiting and let the stream redeliver the task. No-op when it was already settled.
    /// </summary>
    [AlwaysInterleave]
    Task Abandon(Guid dispatchId);

    /// <summary>
    /// The engine cancelled the activity (#786) — an interrupting boundary event, an event
    /// sub-process, a terminate end event, the instance being cancelled: stop waiting for
    /// <paramref name="dispatchId"/> and tell its worker to cancel the handler's token. No-op when
    /// the grain no longer waits for it. One-way, so the instance never waits on this grain.
    /// </summary>
    [AlwaysInterleave, OneWay]
    Task Cancel(Guid dispatchId);
}

/// <summary>What became of a worker's report to an <see cref="IExternalTaskDispatcherGrain"/>.</summary>
[GenerateSerializer]
public enum ExternalTaskReportResult
{
    /// <summary>The waiting dispatch took the outcome.</summary>
    Accepted,

    /// <summary>The grain no longer waits for the dispatch: cancelled, timed out, abandoned or already reported.</summary>
    NotWaiting,

    /// <summary>The task was dispatched to another authenticated identity; the report is ignored.</summary>
    WrongCaller,
}
