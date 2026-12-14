namespace Fleans.Cli;

/// <summary>
/// The command line. Secrets come only from environment variables (<c>FLEANS_TOKEN</c>,
/// <c>FLEANS_CLIENT_SECRET</c>), so they never show in a process list or a CI log.
/// </summary>
internal sealed record CliOptions(
    string Command,
    List<string> Paths,
    string? Server,
    ApiAuth Auth,
    string? Comment,
    string? RequestedBy,
    bool DeployDisabled,
    bool DetailedExitCode,
    string OutputFormat)
{
    public static readonly string[] Commands = ["validate", "plan", "apply"];

    /// <exception cref="UsageException">The arguments don't make a command.</exception>
    public static CliOptions Parse(string[] args, Func<string, string?> env)
    {
        if (args.Length == 0 || !Commands.Contains(args[0]))
            throw new UsageException(args.Length == 0 ? "no command given" : $"unknown command '{args[0]}'");

        var command = args[0];
        var paths = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        bool deployDisabled = false, detailedExitCode = false;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--deploy-disabled":
                    deployDisabled = true;
                    break;
                case "--detailed-exitcode":
                    detailedExitCode = true;
                    break;
                case "--output" or "--server" or "--comment" or "--requested-by" or "--token-url" or "--client-id" or "--scope":
                    if (i + 1 >= args.Length)
                        throw new UsageException($"{arg} needs a value");
                    values[arg] = args[++i];
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        throw new UsageException($"unknown option '{arg}'");
                    paths.Add(arg);
                    break;
            }
        }

        string? Value(string option, string variable) =>
            values.TryGetValue(option, out var v) ? NullIfEmpty(v) : NullIfEmpty(env(variable));

        var auth = new ApiAuth(
            Token: NullIfEmpty(env("FLEANS_TOKEN")),
            TokenUrl: Value("--token-url", "FLEANS_TOKEN_URL"),
            ClientId: Value("--client-id", "FLEANS_CLIENT_ID"),
            ClientSecret: NullIfEmpty(env("FLEANS_CLIENT_SECRET")),
            Scope: Value("--scope", "FLEANS_SCOPE"));
        if (auth.Token is not null && auth.TokenUrl is not null)
            throw new UsageException("set either FLEANS_TOKEN or client credentials (--token-url), not both");
        if (auth.TokenUrl is not null && auth.ClientId is null)
            throw new UsageException("--token-url needs --client-id (or FLEANS_CLIENT_ID)");

        var format = values.GetValueOrDefault("--output", "text");
        if (format is not ("json" or "text" or "markdown"))
            throw new UsageException("--output must be text, json or markdown");

        var options = new CliOptions(command, paths, Value("--server", "FLEANS_SERVER"), auth,
            values.GetValueOrDefault("--comment"), Value("--requested-by", "FLEANS_REQUESTED_BY"),
            deployDisabled, detailedExitCode, format);
        if (command != "validate" && options.Server is null)
            throw new UsageException($"{command} needs --server (or FLEANS_SERVER), the Fleans API address");
        if (options.Server is not null
            && !(Uri.TryCreate(options.Server, UriKind.Absolute, out var server)
                 && (server.Scheme == Uri.UriSchemeHttp || server.Scheme == Uri.UriSchemeHttps)))
            throw new UsageException($"--server '{options.Server}' is not an http:// or https:// address");
        // With a token the API takes the requester from it and refuses a different name.
        if (command == "apply" && options.RequestedBy is not null && auth.IsConfigured)
            throw new UsageException("--requested-by (FLEANS_REQUESTED_BY) is only for an API without authentication; with a token the token's user is the requester");
        return options;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public const string Usage = """
        Usage: fleans <validate|plan|apply> [paths...] [options]

          validate   Check that each .bpmn file holds one deployable process. No server needed.
          plan       Show which processes would get a new version on the server.
          apply      Deploy every new or changed process. Unchanged files are skipped.

        Paths are .bpmn files or directories, searched recursively (hidden folders, bin, obj and
        node_modules are skipped); default: the current directory.

        Options:
          --server <url>          Fleans API address (env FLEANS_SERVER)
          --token-url <url>       OAuth2 token endpoint for client credentials (env FLEANS_TOKEN_URL)
          --client-id <id>        Client id (env FLEANS_CLIENT_ID); the secret comes from FLEANS_CLIENT_SECRET
          --scope <scope>         Scope to request with client credentials (env FLEANS_SCOPE)
          --comment <text>        Note for deployment requests; default names the file and the commit
          --requested-by <user>   Requester when the API has no authentication (env FLEANS_REQUESTED_BY)
          --deploy-disabled       Deploy new versions disabled (no new instances until enabled);
                                  sent as deployment requests, which carry that flag
          --output <format>       text (default), json or markdown
          --detailed-exitcode     plan: exit 2 for changes. apply: exit 3 for pending approvals.

        A bearer token can be given in FLEANS_TOKEN instead of client credentials.
        Exit codes: 0 success, 1 a file or a deploy failed, 2 changes pending (plan --detailed-exitcode),
                    3 approvals pending (apply --detailed-exitcode), 64 usage.
        """;
}

internal sealed class UsageException(string message) : Exception(message);
