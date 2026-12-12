using System.Diagnostics;

namespace Fleans.ExternalTasks.Sdk;

/// <summary>
/// Tracing of the worker: one <c>fleans.task.execute</c> span (kind Server) per task the handler
/// runs, a child of the engine's <c>fleans.task.dispatch</c> span when the engine sent its trace
/// context. Calls the handler makes (HTTP, gRPC, databases) become children of it. Add
/// <see cref="ActivitySourceName"/> to the host's OpenTelemetry tracing to export it
/// (<c>tracing.AddSource(ExternalTaskDiagnostics.ActivitySourceName)</c>).
/// </summary>
public static class ExternalTaskDiagnostics
{
    public const string ActivitySourceName = "Fleans.ExternalTasks";

    /// <summary>The BPMN process id (process definition key), e.g. <c>payment_v3</c>.</summary>
    public const string ProcessIdTag = "fleans.process_id";

    /// <summary>The version of the process definition, e.g. <c>4</c>.</summary>
    public const string ProcessVersionTag = "fleans.process_version";

    /// <summary>The custom task's type, e.g. <c>payment.charge</c>.</summary>
    public const string TaskTypeTag = "fleans.task_type";

    /// <summary>The BPMN element id of the task, e.g. <c>Activity_Charge</c>.</summary>
    public const string ActivityIdTag = "fleans.activity_id";

    /// <summary>The workflow instance id.</summary>
    public const string ProcessInstanceIdTag = "fleans.process_instance_id";

    internal static readonly ActivitySource ActivitySource = new(
        ActivitySourceName, typeof(ExternalTaskDiagnostics).Assembly.GetName().Version?.ToString());

    /// <summary>
    /// <c>null</c> when nothing listens to <see cref="ActivitySourceName"/>. The span is a child of
    /// the engine's span when <paramref name="traceParent"/> holds its W3C context, else a root: never
    /// of whatever is ambient in the worker (the long-lived Subscribe call, for example).
    /// </summary>
    internal static Activity? StartExecute(
        string processId, int? processVersion, string taskType, string activityId, string processInstanceId,
        string? traceParent)
    {
        ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parent);
        var ambient = Activity.Current;
        Activity.Current = null;
        Activity? activity;
        try
        {
            activity = ActivitySource.StartActivity("fleans.task.execute", ActivityKind.Server, parent);
        }
        finally
        {
            // StartActivity made the new span current; without one, keep the ambient context as it was.
            if (Activity.Current is null)
                Activity.Current = ambient;
        }
        if (activity is null)
            return null;
        activity.SetTag(ProcessIdTag, processId);
        if (processVersion is { } version)
            activity.SetTag(ProcessVersionTag, version);
        activity.SetTag(TaskTypeTag, taskType);
        activity.SetTag(ActivityIdTag, activityId);
        activity.SetTag(ProcessInstanceIdTag, processInstanceId);
        return activity;
    }
}
