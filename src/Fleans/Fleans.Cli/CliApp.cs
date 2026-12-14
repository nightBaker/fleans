namespace Fleans.Cli;

/// <summary>
/// <c>fleans validate | plan | apply</c>: GitOps for BPMN (#1230). The repository is the source of
/// truth; plan compares each file's SHA-256 with the server's latest version of its process, and
/// apply deploys the ones that differ, through a deployment request when the server requires
/// approvals. Running apply again on the same commit changes nothing.
/// </summary>
internal static class CliApp
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int ChangesPending = 2;
    public const int ApprovalPending = 3;
    public const int UsageError = 64;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        Func<string, string?> env, HttpMessageHandler? handler = null, string? workingDirectory = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken ct = default)
    {
        if (args is ["--help" or "-h" or "help"])
        {
            output.WriteLine(CliOptions.Usage);
            return Success;
        }

        CliOptions options;
        try
        {
            options = CliOptions.Parse(args, env);
        }
        catch (UsageException ex)
        {
            error.WriteLine($"fleans: {ex.Message}");
            error.WriteLine(CliOptions.Usage);
            return UsageError;
        }

        var report = options.OutputFormat == "text" ? null : new CliReport(options.Command, output, options.OutputFormat);
        if (report is not null)
            output = TextWriter.Null;

        var (files, errors) = BpmnFileSet.Load(options.Paths, workingDirectory ?? Directory.GetCurrentDirectory());
        foreach (var message in errors)
            error.WriteLine($"error: {message}");
        if (errors.Count > 0)
        {
            report?.Write(Failure, errors);
            return Failure;
        }
        if (files.Count == 0)
        {
            report?.Write(Success);
            output.WriteLine("No .bpmn files found.");
            return Success;
        }

        if (options.Command == "validate")
        {
            foreach (var file in files)
            {
                report?.Add(file, "valid");
                output.WriteLine($"ok  {file.ProcessKey}  {file.DisplayPath}");
            }
            report?.Write(Success);
            output.WriteLine($"{files.Count} file(s) valid.");
            return Success;
        }

        using var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: handler is null)
        {
            BaseAddress = new Uri(options.Server!.EndsWith('/') ? options.Server : options.Server + "/"),
            Timeout = TimeSpan.FromMinutes(2),
        };
        var api = new FleansApiClient(http, options.Auth, delay);

        List<PlanEntry> plan;
        try
        {
            var latest = await api.GetLatestAsync(files.Select(f => f.ProcessKey).ToList(), ct);
            plan = files.Select(f => PlanEntry.For(f, latest.GetValueOrDefault(f.ProcessKey))).ToList();
        }
        catch (Exception ex) when (IsServerError(ex))
        {
            var message = $"could not read the server's versions: {ex.Message}";
            report?.Write(Failure, [message]);
            error.WriteLine($"error: {message}");
            return Failure;
        }

        PrintPlan(plan, output);
        var changes = plan.Where(e => e.Change != Change.None).ToList();

        if (report is not null)
        {
            foreach (var entry in plan)
                if (options.Command == "plan" || entry.Change == Change.None)
                    report.Add(entry.File, entry.Action, entry.Remote?.Version);
        }

        var exitCode = options.Command == "plan"
            ? (options.DetailedExitCode && changes.Count > 0 ? ChangesPending : Success)
            : await ApplyAsync(changes, api, options, env, output, error, report, ct);
        report?.Write(exitCode);
        return exitCode;
    }

    // What a call to the server can fail with: an error answer, no answer, or an answer that is
    // not the API's JSON (an address that points at the Web UI or a proxy page).
    private static bool IsServerError(Exception ex) =>
        ex is FleansApiException or HttpRequestException or TaskCanceledException
            or System.Text.Json.JsonException or NotSupportedException;

    private static void PrintPlan(List<PlanEntry> plan, TextWriter output)
    {
        foreach (var entry in plan)
        {
            var (mark, what) = entry.Change switch
            {
                Change.Create => ("+", "new process"),
                Change.Update => ("~", $"v{entry.Remote!.Version} -> new version"),
                _ => ("=", $"v{entry.Remote!.Version}, no changes"),
            };
            output.WriteLine($"{mark} {entry.File.ProcessKey}  {entry.File.DisplayPath}  {what}");
        }
        output.WriteLine($"Plan: {plan.Count(e => e.Change == Change.Create)} to create, " +
            $"{plan.Count(e => e.Change == Change.Update)} to update, {plan.Count(e => e.Change == Change.None)} unchanged.");
    }

    private static async Task<int> ApplyAsync(List<PlanEntry> changes, FleansApiClient api, CliOptions options,
        Func<string, string?> env, TextWriter output, TextWriter error, CliReport? report, CancellationToken ct)
    {
        if (changes.Count == 0)
        {
            output.WriteLine("Nothing to apply.");
            return Success;
        }

        // Without authentication the API needs a requester name; with it, the token's user is the
        // requester and none is sent (CliOptions refuses --requested-by together with a token).
        var requestedBy = options.Auth.IsConfigured ? null : options.RequestedBy ?? "fleans-cli";
        // POST /Definitions/deploy has no "disabled" flag; a deployment request does, and with no
        // approvals required it deploys at once.
        var viaRequests = options.DeployDisabled;
        var failed = 0;
        var pending = 0;

        foreach (var entry in changes)
        {
            var file = entry.File;
            try
            {
                if (!viaRequests)
                {
                    if (await api.DeployAsync(file.Xml, ct) is { } deployed)
                    {
                        report?.Add(file, entry.Action, entry.Remote?.Version,
                            deployed.Unchanged ? "unchanged" : "deployed", deployed.Version, warnings: deployed.Warnings);
                        output.WriteLine(deployed.Unchanged
                            ? $"{deployed.ProcessDefinitionKey}: already v{deployed.Version}, nothing deployed"
                            : $"{deployed.ProcessDefinitionKey}: deployed v{deployed.Version}");
                        PrintWarnings(deployed.Warnings, output);
                        continue;
                    }
                    // 409: this server deploys only through approved requests; send every remaining file that way.
                    viaRequests = true;
                    output.WriteLine("The server requires deploy approvals: submitting deployment requests.");
                }

                var request = await api.SubmitRequestAsync(file.Xml, options.Comment ?? DefaultComment(file, env),
                    options.DeployDisabled, requestedBy, ct);
                var status = request.DeployError is not null ? "failed"
                    : request.Status == "Deployed" ? "deployed" : "pending";
                report?.Add(file, entry.Action, entry.Remote?.Version, status,
                    request.DeployedVersion, request.Id, request.Warnings, request.DeployError);
                PrintWarnings(request.Warnings, output);
                if (status == "failed")
                {
                    failed++;
                    error.WriteLine($"error: {file.ProcessKey} ({file.DisplayPath}), request {request.Id}: {request.DeployError}");
                    continue;
                }

                if (status == "pending")
                    pending++;
                output.WriteLine(DescribeRequest(request));
            }
            catch (Exception ex) when (IsServerError(ex))
            {
                failed++;
                report?.Add(file, entry.Action, entry.Remote?.Version, "failed", error: ex.Message);
                error.WriteLine($"error: {file.ProcessKey} ({file.DisplayPath}): {ex.Message}");
            }
        }

        if (pending > 0 || failed > 0)
            output.WriteLine($"{changes.Count - failed - pending} applied, {pending} pending, {failed} failed.");
        else
            output.WriteLine($"Applied {changes.Count} of {changes.Count} change(s).");

        if (failed > 0)
            return Failure;
        return options.DetailedExitCode && pending > 0 ? ApprovalPending : Success;
    }

    private static string DescribeRequest(RequestResult request)
    {
        var key = request.ProcessDefinitionKey;
        if (request.Status == "Deployed")
            return $"{key}: deployed v{request.DeployedVersion} (request {request.Id})";
        var approvals = request.Approvals?.Count ?? 0;
        return request.AlreadyOpen
            ? $"{key}: already waiting for review in request {request.Id} ({approvals} of {request.RequiredApprovals} approvals)"
            : $"{key}: request {request.Id} waits for review ({approvals} of {request.RequiredApprovals} approvals)";
    }

    private static void PrintWarnings(List<string>? warnings, TextWriter output)
    {
        foreach (var warning in warnings ?? [])
            output.WriteLine($"  warning: {warning}");
    }

    /// <summary>
    /// What reviewers see as the request's note: the file, and the commit and repository when the
    /// CI system says them (FLEANS_COMMIT / FLEANS_REPOSITORY, else GitHub Actions or GitLab CI variables).
    /// </summary>
    internal static string DefaultComment(BpmnFile file, Func<string, string?> env)
    {
        static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var commit = First(env("FLEANS_COMMIT"), env("GITHUB_SHA"), env("CI_COMMIT_SHA"));
        var github = First(env("GITHUB_REPOSITORY")) is { } repo
            ? $"{First(env("GITHUB_SERVER_URL")) ?? "https://github.com"}/{repo}"
            : null;
        var repository = First(env("FLEANS_REPOSITORY"), github, env("CI_PROJECT_URL"));

        var comment = $"fleans apply: {file.DisplayPath}";
        if (commit is not null)
            comment += $" at {commit}";
        if (repository is not null)
            comment += $" ({repository})";
        return comment;
    }
}

internal enum Change { None, Create, Update }

internal sealed record PlanEntry(BpmnFile File, RemoteVersion? Remote, Change Change)
{
    public string Action => Change switch
    {
        Change.Create => "create",
        Change.Update => "update",
        _ => "unchanged",
    };

    public static PlanEntry For(BpmnFile file, RemoteVersion? remote) => new(file, remote,
        remote is null ? Change.Create
        : string.Equals(remote.BpmnSha256, file.Sha256, StringComparison.OrdinalIgnoreCase) ? Change.None
        : Change.Update);
}
