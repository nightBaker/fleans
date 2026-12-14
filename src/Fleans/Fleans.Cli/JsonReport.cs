using System.Text.Json;

namespace Fleans.Cli;

internal sealed class JsonReport(string command, TextWriter output)
{
    private readonly List<WorkflowResult> _workflows = [];

    public void Add(BpmnFile file, string action, int? currentVersion = null, string? status = null,
        int? deployedVersion = null, Guid? requestId = null, List<string>? warnings = null, string? error = null)
    {
        _workflows.Add(new WorkflowResult(file.ProcessKey, file.DisplayPath, action, currentVersion,
            status, deployedVersion, requestId, warnings ?? [], error));
    }

    public void Write(int exitCode, IReadOnlyList<string>? errors = null)
    {
        var summary = new
        {
            valid = _workflows.Count(w => w.Action == "valid"),
            create = _workflows.Count(w => w.Action == "create"),
            update = _workflows.Count(w => w.Action == "update"),
            unchanged = _workflows.Count(w => w.Action == "unchanged"),
            deployed = _workflows.Count(w => w.Status == "deployed"),
            pending = _workflows.Count(w => w.Status == "pending"),
            failed = _workflows.Count(w => w.Status == "failed"),
        };
        output.WriteLine(JsonSerializer.Serialize(new
        {
            command, exitCode, summary, workflows = _workflows, errors = errors ?? [],
        }, JsonSerializerOptions.Web));
    }

    private sealed record WorkflowResult(string Key, string Path, string Action, int? CurrentVersion,
        string? Status, int? DeployedVersion, Guid? RequestId, List<string> Warnings, string? Error);
}
