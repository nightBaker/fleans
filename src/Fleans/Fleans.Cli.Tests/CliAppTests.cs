using System.Text.Json;

namespace Fleans.Cli.Tests;

[TestClass]
public class CliAppTests
{
    private TestBpmn.TempDir _dir = null!;
    private FakeApi _api = null!;
    private StringWriter _out = null!;
    private StringWriter _err = null!;
    private Dictionary<string, string> _env = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = new TestBpmn.TempDir();
        _api = new FakeApi();
        _out = new StringWriter();
        _err = new StringWriter();
        _env = new Dictionary<string, string> { ["FLEANS_SERVER"] = "http://fleans.test/api" };
    }

    [TestCleanup]
    public void Cleanup() => _dir.Dispose();

    private readonly List<TimeSpan> _waits = new();

    private Task<int> Run(params string[] args) =>
        CliApp.RunAsync(args, _out, _err, name => _env.GetValueOrDefault(name), _api, _dir.Path,
            (wait, _) => { _waits.Add(wait); return Task.CompletedTask; });

    /// <summary>Three processes: one the server lacks, one it runs older, one it runs as is.</summary>
    private void ThreeProcesses()
    {
        _dir.Write("processes/new.bpmn", TestBpmn.Process("new-process"));
        _dir.Write("processes/changed.bpmn", TestBpmn.Process("changed-process"));
        var same = TestBpmn.Process("same-process");
        _dir.Write("processes/same.bpmn", same);
        _api.Latest["changed-process"] = (3, BpmnFile.Hash(TestBpmn.Process("changed-process", executable: true) + "\n<!-- older -->"));
        _api.Latest["same-process"] = (2, BpmnFile.Hash(same));
    }

    private List<string> Deployed() => _api.Requests
        .Where(r => r.PathAndQuery == "/api/Definitions/deploy")
        .Select(r => r.Body!)
        .ToList();

    [TestMethod]
    public async Task Plan_ClassifiesEachFileByItsHash_AndDeploysNothing()
    {
        ThreeProcesses();

        var exit = await Run("plan", "processes");

        Assert.AreEqual(CliApp.Success, exit, _err.ToString());
        var output = _out.ToString();
        StringAssert.Contains(output, "~ changed-process  processes/changed.bpmn  v3 -> new version");
        StringAssert.Contains(output, "+ new-process  processes/new.bpmn  new process");
        StringAssert.Contains(output, "= same-process  processes/same.bpmn  v2, no changes");
        StringAssert.Contains(output, "Plan: 1 to create, 1 to update, 1 unchanged.");
        Assert.IsTrue(_api.Requests.All(r => r.Method == HttpMethod.Get));
    }

    [TestMethod]
    public async Task Plan_WithDetailedExitCode_Returns2OnlyWhenSomethingChanged()
    {
        var xml = TestBpmn.Process("same-process");
        _dir.Write("same.bpmn", xml);
        _api.Latest["same-process"] = (1, BpmnFile.Hash(xml));

        Assert.AreEqual(CliApp.Success, await Run("plan", "--detailed-exitcode"));

        _dir.Write("other.bpmn", TestBpmn.Process("other-process"));
        Assert.AreEqual(CliApp.ChangesPending, await Run("plan", "--detailed-exitcode"));
    }

    [TestMethod]
    public async Task Plan_AsksForTheLatestVersionsInBatchesOf100()
    {
        for (var i = 0; i < 150; i++)
            _dir.Write($"p{i:D3}.bpmn", TestBpmn.Process($"process-{i:D3}"));

        Assert.AreEqual(CliApp.Success, await Run("plan"), _err.ToString());

        var reads = _api.Requests.Where(r => r.PathAndQuery.StartsWith("/api/Definitions/latest?", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(2, reads.Count);
        Assert.AreEqual(100, reads[0].PathAndQuery.Split('&').Length);
        Assert.AreEqual(50, reads[1].PathAndQuery.Split('&').Length);
    }

    [TestMethod]
    public async Task Apply_DeploysOnlyTheNewAndChangedFiles()
    {
        ThreeProcesses();

        var exit = await Run("apply", "processes");

        Assert.AreEqual(CliApp.Success, exit, _err.ToString());
        var deployed = Deployed();
        Assert.AreEqual(2, deployed.Count);
        Assert.IsTrue(deployed.Any(b => b.Contains("changed-process")));
        Assert.IsTrue(deployed.Any(b => b.Contains("new-process")));
        StringAssert.Contains(_out.ToString(), "changed-process: deployed v4");
        StringAssert.Contains(_out.ToString(), "new-process: deployed v1");
        StringAssert.Contains(_out.ToString(), "Applied 2 of 2 change(s).");
    }

    [TestMethod]
    public async Task Apply_WhenNothingChanged_CallsNoDeploy()
    {
        var xml = TestBpmn.Process("same-process");
        _dir.Write("same.bpmn", xml);
        _api.Latest["same-process"] = (1, BpmnFile.Hash(xml));

        Assert.AreEqual(CliApp.Success, await Run("apply"));

        Assert.AreEqual(0, Deployed().Count);
        StringAssert.Contains(_out.ToString(), "Nothing to apply.");
    }

    [TestMethod]
    public async Task Apply_WhenTheServerRequiresApprovals_SubmitsRequestsNamingTheCommit()
    {
        ThreeProcesses();
        _api.ApprovalsRequired = true;
        _env["GITHUB_SHA"] = "abc123";
        _env["GITHUB_REPOSITORY"] = "acme/processes";

        var exit = await Run("apply", "processes");

        Assert.AreEqual(CliApp.Success, exit, _err.ToString());
        Assert.AreEqual(1, Deployed().Count, "after the first 409 the rest go straight to requests");
        var submitted = _api.Requests.Where(r => r.PathAndQuery == "/api/Deployments/requests").ToList();
        Assert.AreEqual(2, submitted.Count);
        StringAssert.Contains(submitted[0].Body!,
            "\"comment\":\"fleans apply: processes/changed.bpmn at abc123 (https://github.com/acme/processes)\"");
        StringAssert.Contains(submitted[0].Body!, "\"requestedBy\":\"fleans-cli\"");
        StringAssert.Contains(_out.ToString(), "waits for review (0 of 2 approvals)");
    }

    [TestMethod]
    public async Task Apply_WhenTheSameRequestIsAlreadyOpen_SaysSo()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.ApprovalsRequired = true;
        _api.RequestAlreadyOpen = true;

        Assert.AreEqual(CliApp.Success, await Run("apply", "--comment", "release 1.2"));

        StringAssert.Contains(_out.ToString(), "order-process: already waiting for review in request");
        StringAssert.Contains(_api.Requests.Last().Body!, "\"comment\":\"release 1.2\"");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Apply_WhenAnApprovedDeployFails_ReportsFailureAndContinuesWithOtherFiles(bool detailed)
    {
        ThreeProcesses();
        _api.FailedDeployKey = "changed-process";

        var exit = detailed
            ? await Run("apply", "processes", "--deploy-disabled", "--detailed-exitcode")
            : await Run("apply", "processes", "--deploy-disabled");

        Assert.AreEqual(CliApp.Failure, exit);
        StringAssert.Contains(_err.ToString(), "changed-process");
        StringAssert.Contains(_err.ToString(), "Invalid expression");
        StringAssert.Contains(_out.ToString(), "new-process: request");
        StringAssert.Contains(_out.ToString(), "0 applied, 1 pending, 1 failed");
    }

    [TestMethod]
    public async Task Apply_WithDetailedExitCode_ReturnsThreeForPendingReview()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.RequestAlreadyOpen = true;

        var exit = await Run("apply", "--deploy-disabled", "--detailed-exitcode");

        Assert.AreEqual(3, exit);
        StringAssert.Contains(_out.ToString(), "0 applied, 1 pending, 0 failed");
    }

    [TestMethod]
    public async Task Apply_DeployDisabled_GoesThroughARequest_WhichCarriesTheFlag()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));

        Assert.AreEqual(CliApp.Success, await Run("apply", "--deploy-disabled"), _err.ToString());

        Assert.AreEqual(0, Deployed().Count);
        StringAssert.Contains(_api.Requests.Last().Body!, "\"deployDisabled\":true");
    }

    [TestMethod]
    public async Task Apply_WithClientCredentials_SendsTheIssuedTokenAndNoRequester()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _env["FLEANS_CLIENT_SECRET"] = "s3cret";

        var exit = await Run("apply", "--deploy-disabled", "--token-url", "http://fleans.test/token", "--client-id", "gitops");

        Assert.AreEqual(CliApp.Success, exit, _err.ToString());
        var tokenCalls = _api.Requests.Where(r => r.PathAndQuery == "/token").ToList();
        Assert.AreEqual(1, tokenCalls.Count, "one token per run");
        StringAssert.Contains(tokenCalls[0].Body!, "client_secret=s3cret");
        Assert.IsTrue(_api.Requests.Where(r => r.PathAndQuery.StartsWith("/api/", StringComparison.Ordinal))
            .All(r => r.Authorization == "Bearer issued-token"));
        StringAssert.Contains(_api.Requests.Last().Body!, "\"requestedBy\":null");
    }

    [TestMethod]
    public async Task Apply_WhenADeployConflictIsNotAboutApprovals_ReportsItAndSubmitsNoRequest()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.DeployConflicts = true;

        Assert.AreEqual(CliApp.Failure, await Run("apply"));

        StringAssert.Contains(_err.ToString(), "error: order-process (p.bpmn): HTTP 409: The request conflicts with the current state.");
        Assert.IsFalse(_api.Requests.Any(r => r.PathAndQuery == "/api/Deployments/requests"));
    }

    [TestMethod]
    public async Task Apply_WhenRateLimited_WaitsAsTheServerAsks_AndRetries()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.Throttled = 2;

        Assert.AreEqual(CliApp.Success, await Run("apply"), _err.ToString());

        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3) }, _waits);
        StringAssert.Contains(_out.ToString(), "order-process: deployed v1");
    }

    [TestMethod]
    public async Task Apply_WhenStillRateLimitedAfterTheLastRetry_Fails()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.Throttled = 100;

        Assert.AreEqual(CliApp.Failure, await Run("apply"));

        Assert.AreEqual(FleansApiClient.MaxRetries, _waits.Count);
        StringAssert.Contains(_err.ToString(), "HTTP 429");
    }

    [TestMethod]
    public async Task Apply_WithAnInvalidFile_TouchesNoServer()
    {
        _dir.Write("good.bpmn", TestBpmn.Process("order-process"));
        _dir.Write("bad.bpmn", "<definitions>");

        Assert.AreEqual(CliApp.Failure, await Run("apply"));

        Assert.AreEqual(0, _api.Requests.Count);
        StringAssert.Contains(_err.ToString(), "error: bad.bpmn: not valid XML");
    }

    [TestMethod]
    public async Task Validate_NeedsNoServer()
    {
        _env.Clear();
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));

        Assert.AreEqual(CliApp.Success, await Run("validate"));

        StringAssert.Contains(_out.ToString(), "ok  order-process  p.bpmn");
        Assert.AreEqual(0, _api.Requests.Count);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("deploy")]
    [DataRow("apply --force")]
    [DataRow("plan --server")]
    public async Task UnknownCommandsAndOptions_AreUsageErrors(string commandLine)
    {
        Assert.AreEqual(CliApp.UsageError, await Run(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        StringAssert.Contains(_err.ToString(), "Usage: fleans");
    }

    [TestMethod]
    [DataRow("fleans.example.com")]
    [DataRow("ftp://fleans.example.com")]
    public async Task Plan_WithAServerThatIsNotAnHttpAddress_IsAUsageError(string server)
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));

        Assert.AreEqual(CliApp.UsageError, await Run("plan", "--server", server));
        StringAssert.Contains(_err.ToString(), "is not an http:// or https:// address");
        Assert.AreEqual(0, _api.Requests.Count);
    }

    [TestMethod]
    public async Task Plan_WhenTheServerAnswersWithAPageInsteadOfJson_FailsWithAnError()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _api.ServesHtml = true;

        Assert.AreEqual(CliApp.Failure, await Run("plan"));
        StringAssert.Contains(_err.ToString(), "error: could not read the server's versions");
    }

    [TestMethod]
    public async Task Apply_WithARequesterAndAToken_IsAUsageError()
    {
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));
        _env["FLEANS_TOKEN"] = "t";
        _env["FLEANS_REQUESTED_BY"] = "ci-bot";

        Assert.AreEqual(CliApp.UsageError, await Run("apply"));
        StringAssert.Contains(_err.ToString(), "--requested-by");
        Assert.AreEqual(0, _api.Requests.Count);
    }

    [TestMethod]
    public async Task Validate_SkipsBuildOutputAndHiddenFolders()
    {
        var xml = TestBpmn.Process("order-process");
        _dir.Write("processes/order.bpmn", xml);
        _dir.Write("src/App/bin/Debug/processes/order.bpmn", xml);
        _dir.Write("src/App/obj/order.bpmn", xml);
        _dir.Write(".git/order.bpmn", xml);
        _dir.Write("web/node_modules/pkg/order.bpmn", xml);

        Assert.AreEqual(CliApp.Success, await Run("validate"), _err.ToString());
        StringAssert.Contains(_out.ToString(), "1 file(s) valid.");
    }

    [TestMethod]
    public async Task Plan_WithoutAServer_IsAUsageError()
    {
        _env.Clear();
        _dir.Write("p.bpmn", TestBpmn.Process("order-process"));

        Assert.AreEqual(CliApp.UsageError, await Run("plan"));
        StringAssert.Contains(_err.ToString(), "--server");
    }

    [TestMethod]
    public async Task JsonPlan_ReportsActionsAndCurrentVersions()
    {
        ThreeProcesses();

        var exit = await Run("plan", "processes", "--output", "json", "--detailed-exitcode");

        Assert.AreEqual(CliApp.ChangesPending, exit);
        using var document = JsonDocument.Parse(_out.ToString());
        var result = document.RootElement;
        Assert.AreEqual(exit, result.GetProperty("exitCode").GetInt32());
        var workflows = result.GetProperty("workflows").EnumerateArray()
            .ToDictionary(w => w.GetProperty("key").GetString()!);
        Assert.AreEqual("create", workflows["new-process"].GetProperty("action").GetString());
        Assert.AreEqual("update", workflows["changed-process"].GetProperty("action").GetString());
        Assert.AreEqual(3, workflows["changed-process"].GetProperty("currentVersion").GetInt32());
        Assert.AreEqual("unchanged", workflows["same-process"].GetProperty("action").GetString());
    }

    [TestMethod]
    public async Task JsonApply_ReportsPendingAndFailedRequestsInOneDocument()
    {
        ThreeProcesses();
        _api.FailedDeployKey = "changed-process";

        var exit = await Run("apply", "processes", "--output", "json", "--deploy-disabled");

        Assert.AreEqual(CliApp.Failure, exit);
        using var document = JsonDocument.Parse(_out.ToString());
        var summary = document.RootElement.GetProperty("summary");
        Assert.AreEqual(1, summary.GetProperty("pending").GetInt32());
        Assert.AreEqual(1, summary.GetProperty("failed").GetInt32());
        Assert.AreEqual(1, summary.GetProperty("unchanged").GetInt32());
        var failed = document.RootElement.GetProperty("workflows").EnumerateArray()
            .Single(w => w.GetProperty("status").GetString() == "failed");
        Assert.AreEqual("Invalid expression", failed.GetProperty("error").GetString());
        Assert.AreNotEqual(Guid.Empty, failed.GetProperty("requestId").GetGuid());
    }

    [TestMethod]
    public async Task JsonApply_ReportsDeployedVersionWithoutCredentialsOrXml()
    {
        _dir.Write("order.bpmn", TestBpmn.Process("order-process"));
        _env["FLEANS_TOKEN"] = "private-token";

        var exit = await Run("apply", "--output", "json");

        Assert.AreEqual(CliApp.Success, exit);
        using var document = JsonDocument.Parse(_out.ToString());
        var workflow = document.RootElement.GetProperty("workflows")[0];
        Assert.AreEqual("deployed", workflow.GetProperty("status").GetString());
        Assert.AreEqual(1, workflow.GetProperty("deployedVersion").GetInt32());
        Assert.DoesNotContain("private-token", _out.ToString());
        Assert.IsFalse(workflow.TryGetProperty("xml", out _));
    }

    [TestMethod]
    [DataRow("validate", false)]
    [DataRow("plan", true)]
    public async Task JsonErrors_AreMachineReadable(string command, bool serverError)
    {
        _dir.Write("order.bpmn", serverError ? TestBpmn.Process("order-process") : "<broken>");
        _api.ServesHtml = serverError;

        var exit = await Run(command, "--output", "json");

        Assert.AreEqual(CliApp.Failure, exit);
        using var document = JsonDocument.Parse(_out.ToString());
        Assert.AreEqual(1, document.RootElement.GetProperty("errors").GetArrayLength());
        Assert.IsFalse(string.IsNullOrEmpty(_err.ToString()));
    }

    [TestMethod]
    public async Task UnsupportedOutputFormat_IsRejectedBeforeDeployment()
    {
        Assert.AreEqual(CliApp.UsageError, await Run("apply", "--output", "yaml"));
        Assert.IsEmpty(_api.Requests);
    }

    [TestMethod]
    public async Task MarkdownPlan_ShowsActionsAndCurrentVersion()
    {
        ThreeProcesses();
        var exit = await Run("plan", "--output", "markdown", "--detailed-exitcode");
        Assert.AreEqual(CliApp.ChangesPending, exit);
        var report = _out.ToString();
        Assert.Contains("## Fleans Deployment Plan", report);
        Assert.Contains("Create: 1 · Update: 1 · Unchanged: 1", report);
        Assert.Contains("| update | v3 |", report);
        Assert.IsEmpty(Deployed());
    }

    [TestMethod]
    public async Task MarkdownApply_DistinguishesPendingAndFailed()
    {
        ThreeProcesses();
        _api.FailedDeployKey = "changed-process";
        var exit = await Run("apply", "--output", "markdown", "--deploy-disabled");
        Assert.AreEqual(CliApp.Failure, exit);
        Assert.Contains("Deployed: 0 · Pending: 1 · Failed: 1", _out.ToString());
        Assert.Contains("Invalid expression", _out.ToString());
        Assert.Contains("| pending |", _out.ToString());
    }

    [TestMethod]
    public async Task MarkdownValidate_QuotesTableCells()
    {
        _dir.Write("example.bpmn", TestBpmn.Process("a|b`c"));
        Assert.AreEqual(CliApp.Success, await Run("validate", "--output", "markdown"));
        Assert.Contains(@"`` a\|b`c ``", _out.ToString());
        Assert.IsEmpty(_api.Requests);
    }

    [TestMethod]
    public async Task MarkdownValidate_IncludesInvalidFile()
    {
        _dir.Write("invalid.bpmn", "<broken>");
        Assert.AreEqual(CliApp.Failure, await Run("validate", "--output", "markdown"));
        Assert.Contains("Errors: 1", _out.ToString());
        Assert.Contains("invalid.bpmn", _out.ToString());
        Assert.Contains("invalid.bpmn", _err.ToString());
    }
}
