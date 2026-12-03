using System.Security.Claims;
using Fleans.Api.Authorization;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.Extensions.Configuration;

namespace Fleans.Api.Tests;

/// <summary>How a worker token's claims become an identity and task-type grants (#1168).</summary>
[TestClass]
public class JwtExternalTaskWorkerAccessTests
{
    private static JwtExternalTaskWorkerAccess Access(string? taskTypesClaim = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:TaskTypesClaim"] = taskTypesClaim,
        }).Build());

    private static ClaimsPrincipal User(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Bearer"));

    [TestMethod]
    public void Worker_role_may_run_only_its_granted_task_types()
    {
        // Arrange
        var user = User(("roles", FleansRoles.Worker), ("client_id", "billing-worker"),
            ("fleans_task_types", "payments.*"), ("fleans_task_types", "email.send rest:*"));

        // Act
        var caller = Access().Resolve(user)!;

        // Assert
        Assert.AreEqual("billing-worker", caller.Identity);
        Assert.IsTrue(caller.MayHandle("payments.charge"));
        Assert.IsTrue(caller.MayHandle("PAYMENTS.refund"));
        Assert.IsTrue(caller.MayHandle("email.send"));
        Assert.IsTrue(caller.MayHandle("rest:*"));
        Assert.IsTrue(caller.MayHandle("rest:get"));
        Assert.IsFalse(caller.MayHandle("email.sendbulk"));
        Assert.IsFalse(caller.MayHandle("payment"));
        Assert.IsFalse(caller.MayHandle("python"));
    }

    [TestMethod]
    public void Worker_role_without_grants_may_run_nothing()
    {
        var caller = Access().Resolve(User(("roles", FleansRoles.Worker), ("sub", "w")))!;

        Assert.IsFalse(caller.MayHandle("payments.charge"));
        Assert.IsFalse(caller.MayHandle("rest:*"));
    }

    [TestMethod]
    [DataRow(FleansRoles.Operator)]
    [DataRow(FleansRoles.Admin)]
    public void Operator_and_admin_may_run_every_task_type(string role)
    {
        var caller = Access().Resolve(User(("roles", role), ("azp", "ops")))!;

        Assert.AreEqual("ops", caller.Identity);
        Assert.IsTrue(caller.MayHandle("anything"));
        Assert.IsTrue(caller.MayHandle("rest:*"));
    }

    [TestMethod]
    public void Configured_task_types_claim_is_the_one_read()
    {
        var user = User(("roles", FleansRoles.Worker), ("sub", "w"), ("tasks", "a"), ("fleans_task_types", "b"));

        var caller = Access(taskTypesClaim: "tasks").Resolve(user)!;

        Assert.IsTrue(caller.MayHandle("a"));
        Assert.IsFalse(caller.MayHandle("b"));
    }

    [TestMethod]
    public void Star_grant_covers_every_task_type()
    {
        var caller = Access().Resolve(User(("roles", FleansRoles.Worker), ("sub", "w"), ("fleans_task_types", "*")))!;

        Assert.IsTrue(caller.MayHandle("x"));
        Assert.IsTrue(caller.MayHandle("rest:*"));
    }

    [TestMethod]
    public void Tasks_bind_to_the_subject_and_the_catalog_shows_the_client()
    {
        var caller = Access().Resolve(User(("roles", FleansRoles.Worker), ("sub", "service-account-123"), ("azp", "plugins-host")))!;

        Assert.AreEqual("service-account-123", caller.Identity);
        Assert.AreEqual("plugins-host", caller.DisplayName);
    }

    [TestMethod]
    public void Two_users_of_one_client_are_different_identities()
    {
        var alice = Access().Resolve(User(("roles", FleansRoles.Operator), ("sub", "alice"), ("azp", "fleans-cli")))!;
        var bob = Access().Resolve(User(("roles", FleansRoles.Operator), ("sub", "bob"), ("azp", "fleans-cli")))!;

        Assert.AreNotEqual(alice.Identity, bob.Identity);
    }

    [TestMethod]
    public void Token_without_subject_or_client_is_refused()
    {
        var caller = Access().Resolve(User(("roles", FleansRoles.Worker), ("fleans_task_types", "*")));

        Assert.IsNull(caller);
    }
}
