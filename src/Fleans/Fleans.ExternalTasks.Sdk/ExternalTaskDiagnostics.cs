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

    /// <summary><c>null</c> when nothing listens to <see cref="ActivitySourceName"/>.</summary>
    internal static Activity? StartExecute(ExternalTaskContext context, string? traceParent)
    {
        ActivityContext.TryParse(traceParent, traceState: null, out var parent);
        var activity = ActivitySource.StartActivity("fleans.task.execute", ActivityKind.Server, parent);
        if (activity is null)
            return null;
        activity.SetTag(ProcessIdTag, context.WorkflowId);
        if (context.ProcessVersion is { } version)
            activity.SetTag(ProcessVersionTag, version);
        activity.SetTag(TaskTypeTag, context.TaskType);
        activity.SetTag(ActivityIdTag, context.ActivityId);
        activity.SetTag(ProcessInstanceIdTag, context.WorkflowInstanceId.ToString("D"));
        return activity;
    }
}
