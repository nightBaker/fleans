using System.Security.Claims;
using Fleans.Application;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleans.ServiceDefaults.Tests;

/// <summary>Process roles (#1269): which processes a caller may touch, and the policies that accept them.</summary>
[TestClass]
public class ProcessAccessTests
{
    private static readonly string[] GlobalPolicies =
    [
        FleansPolicies.RequireAdmin, FleansPolicies.RequireOperator, FleansPolicies.RequireUser,
        FleansPolicies.RequireDeploy, FleansPolicies.RequireDebug, FleansPolicies.RequireWorker,
        FleansPolicies.RequireStart, FleansPolicies.RequireViewer,
    ];

    private readonly CapturingLoggerProvider _logs = new();

    [TestMethod]
    [DataRow("viewer:orders", "orders", true)]
    [DataRow("viewer:orders", "orders-eu", false)]
    [DataRow("viewer:orders", "Orders", false)]
    [DataRow("viewer:orders-*", "orders-eu", true)]
    [DataRow("viewer:orders-*", "orders", false)]
    [DataRow("viewer:orders-*", "Orders-eu", false)]
    [DataRow("viewer:*", "anything", true)]
    [DataRow("viewer:team:orders", "team:orders", true)]
    [DataRow("viewer:billing viewer:orders", "orders", true)]
    public void Grant_MatchesKeys(string claimValue, string key, bool expected)
    {
        var scope = Access().ScopeOf(Caller(processRoles: [claimValue]), FleansPolicies.RequireViewer);

        Assert.AreEqual(expected, scope.Contains(key));
        Assert.IsEmpty(_logs.Warnings);
    }

    [TestMethod]
    [DataRow("orders")]
    [DataRow("viewer:")]
    [DataRow(":orders")]
    [DataRow("viewer:or*ders")]
    [DataRow("viewer:**")]
    [DataRow("Viewer:orders")]
    [DataRow("user:orders")]
    [DataRow("worker:orders")]
    [DataRow("owner:orders")]
    public void InvalidGrant_GrantsNothing_AndIsReportedOnce(string claimValue)
    {
        var access = Access();
        var caller = Caller(processRoles: [claimValue]);

        var scopes = GlobalPolicies.Select(policy => access.ScopeOf(caller, policy)).ToList();

        Assert.IsTrue(scopes.All(s => s.IsNone));
        Assert.HasCount(1, _logs.Warnings);
        Assert.Contains(claimValue, _logs.Warnings[0]);
    }

    [TestMethod]
    public void MixedGrants_ScopeEachOperationOnItsOwn()
    {
        var access = Access();
        var caller = Caller(processRoles: ["operator:orders-*", "viewer:billing"]);

        var read = access.ScopeOf(caller, FleansPolicies.RequireViewer);
        var start = access.ScopeOf(caller, FleansPolicies.RequireStart);
        var admin = access.ScopeOf(caller, FleansPolicies.RequireAdmin);

        Assert.IsTrue(read.Contains("orders-eu") && read.Contains("billing"));
        Assert.IsTrue(start.Contains("orders-eu"));
        Assert.IsFalse(start.Contains("billing"));
        Assert.IsTrue(admin.IsNone);
    }

    [TestMethod]
    [DataRow(FleansRoles.Admin, "RequireAdmin,RequireOperator,RequireUser,RequireDeploy,RequireDebug,RequireStart,RequireViewer")]
    [DataRow(FleansRoles.Operator, "RequireOperator,RequireUser,RequireStart,RequireViewer")]
    [DataRow(FleansRoles.Viewer, "RequireViewer")]
    [DataRow(FleansRoles.Starter, "RequireStart")]
    [DataRow(FleansRoles.Deployer, "RequireDeploy")]
    [DataRow(FleansRoles.Debugger, "RequireDebug")]
    public async Task ProcessRole_PassesOnlyTheProcessVariants(string role, string expectedPolicies)
    {
        // Arrange
        await using var services = Services();
        var caller = Caller(processRoles: [$"{role}:orders"]);

        // Act
        var global = await Passing(services, caller, GlobalPolicies);
        var ofProcess = await Passing(services, caller, ProcessVariants);

        // Assert — an endpoint that was not converted keeps refusing; the worker service has no variant
        Assert.IsEmpty(global);
        CollectionAssert.AreEquivalent(expectedPolicies.Split(',').Select(p => p + "OfProcess").ToList(), ofProcess);
    }

    [TestMethod]
    public async Task GlobalRole_PassesBothVariants_ForEveryProcess()
    {
        await using var services = Services();
        var caller = Caller(roles: [FleansRoles.Viewer]);

        var passing = await Passing(services, caller, [.. GlobalPolicies, .. ProcessVariants]);

        CollectionAssert.AreEquivalent(
            new[] { FleansPolicies.RequireViewer, FleansPolicies.RequireViewerOfProcess }, passing);
        Assert.AreSame(ProcessScope.All, Access().ScopeOf(caller, FleansPolicies.RequireViewer));
    }

    [TestMethod]
    public async Task SwitchOff_IgnoresTheClaim_AndKeepsGlobalRoles()
    {
        // Arrange — off is the default
        await using var services = Services(enabled: null);
        var access = Access(enabled: null);
        var processOnly = Caller(processRoles: ["admin:*"]);

        // Act
        var passing = await Passing(services, processOnly, [.. GlobalPolicies, .. ProcessVariants]);

        // Assert
        Assert.IsEmpty(passing);
        Assert.IsTrue(access.ScopeOf(processOnly, FleansPolicies.RequireViewer).IsNone);
        Assert.IsTrue(access.ScopeOf(Caller(roles: [FleansRoles.Operator]), FleansPolicies.RequireViewer).IsAll);
    }

    [TestMethod]
    public void ClaimName_IsConfigurable()
    {
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("my_roles", "viewer:orders")], "test"));

        Assert.IsTrue(Access(claim: "my_roles").ScopeOf(caller, FleansPolicies.RequireViewer).Contains("orders"));
        Assert.IsTrue(Access().ScopeOf(caller, FleansPolicies.RequireViewer).IsNone);
    }

    [TestMethod]
    public async Task UnauthenticatedCaller_IsRefused()
    {
        await using var services = Services();
        var caller = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.IsEmpty(await Passing(services, caller, [.. GlobalPolicies, .. ProcessVariants]));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("true")]
    public async Task AuthenticationOff_AllowsEveryone(string? enabled)
    {
        await using var services = Services(enabled, authEnabled: false);
        var caller = new ClaimsPrincipal(new ClaimsIdentity());
        string[] all = [.. GlobalPolicies, .. ProcessVariants];

        CollectionAssert.AreEquivalent(all, await Passing(services, caller, all));
        Assert.IsTrue(Access(enabled, authEnabled: false).ScopeOf(caller, FleansPolicies.RequireAdmin).IsAll);
    }

    private static string[] ProcessVariants =>
        GlobalPolicies.Where(p => p != FleansPolicies.RequireWorker).Select(p => p + "OfProcess").ToArray();

    private static async Task<List<string>> Passing(IServiceProvider services, ClaimsPrincipal caller, string[] policies)
    {
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var passing = new List<string>();
        foreach (var policy in policies)
        {
            if ((await authorization.AuthorizeAsync(caller, policy)).Succeeded)
                passing.Add(policy);
        }
        return passing;
    }

    private static ClaimsPrincipal Caller(string[]? roles = null, string[]? processRoles = null) =>
        new(new ClaimsIdentity(
            [
                .. (roles ?? []).Select(r => new Claim("roles", r)),
                .. (processRoles ?? []).Select(r => new Claim("fleans_process_roles", r)),
            ], "test"));

    private static IConfiguration Configuration(string? enabled, string? claim) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:ProcessRoles:Enabled"] = enabled,
            ["Authentication:ProcessRoles:Claim"] = claim,
        }).Build();

    private ProcessAccess Access(string? enabled = "true", string? claim = null, bool authEnabled = true) =>
        new(Configuration(enabled, claim), authEnabled,
            LoggerFactory.Create(b => b.AddProvider(_logs)).CreateLogger<ProcessAccess>());

    private static ServiceProvider Services(string? enabled = "true", bool authEnabled = true)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddFleansRolePolicies(Configuration(enabled, claim: null), authEnabled);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
