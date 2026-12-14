using System.Text.Json;

namespace Fleans.Cli;

internal sealed class CliReport(string command, TextWriter output, string format)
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
        if (format == "markdown")
        {
            var counts = command == "validate" ? $"Valid: {summary.valid}"
                : $"Create: {summary.create} · Update: {summary.update} · Unchanged: {summary.unchanged}";
            if (command == "apply")
                counts += $" · Deployed: {summary.deployed} · Pending: {summary.pending} · Failed: {summary.failed}";
            WriteMarkdown(exitCode, counts, errors ?? []);
            return;
        }

        output.WriteLine(JsonSerializer.Serialize(new
        {
            command, exitCode, summary, workflows = _workflows, errors = errors ?? [],
        }, JsonSerializerOptions.Web));
    }

    private void WriteMarkdown(int exitCode, string counts, IReadOnlyList<string> errors)
    {
        var title = command switch
        {
            "validate" => "Validation",
            "plan" => "Deployment Plan",
            _ => "Deployment Results",
        };
        output.WriteLine($"## Fleans {title}");
        output.WriteLine();
        if (errors.Count > 0)
            counts += $" · Errors: {errors.Count}";
        output.WriteLine($"{counts} · Exit code: {exitCode}");

        if (_workflows.Count > 0)
        {
            output.WriteLine();
            string[] columns = command switch
            {
                "validate" => ["Process", "File", "Result"],
                "plan" => ["Process", "File", "Action", "Current"],
                _ => ["Process", "File", "Action", "Current", "Result", "Version", "Request"],
            };
            output.WriteLine($"| {string.Join(" | ", columns)} |");
            output.WriteLine($"|{string.Join("|", columns.Select(_ => "---"))}|");
            foreach (var w in _workflows)
            {
                var row = $"| {Code(w.Key)} | {Code(w.Path)} | {w.Action} |";
                if (command != "validate")
                    row += $" {Version(w.CurrentVersion)} |";
                if (command == "apply")
                    row += $" {w.Status ?? "unchanged"} | {Version(w.DeployedVersion)} | {w.RequestId?.ToString() ?? "—"} |";
                output.WriteLine(row);
            }
        }

        output.WriteLine();
        foreach (var error in errors)
            output.WriteLine($"- **Error:** {Code(error)}");
        foreach (var w in _workflows)
        {
            if (w.Error is not null)
                output.WriteLine($"- **Error** {Code(w.Key)}: {Code(w.Error)}");
            foreach (var warning in w.Warnings)
                output.WriteLine($"- **Warning** {Code(w.Key)}: {Code(warning)}");
        }
    }

    private static string Version(int? version) => version is null ? "—" : $"v{version}";

    // Keep file names and server diagnostics inside a single inline code span and table cell.
    private static string Code(string value)
    {
        var fence = new string('`', value.Count(c => c == '`') + 1);
        var text = value.ReplaceLineEndings(" ").Replace("|", @"\|");
        return $"{fence} {text} {fence}";
    }

    private sealed record WorkflowResult(string Key, string Path, string Action, int? CurrentVersion,
        string? Status, int? DeployedVersion, Guid? RequestId, List<string> Warnings, string? Error);
}
