using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleans.E2E.Tests.ApiClient;
using Fleans.E2E.Tests.Infrastructure;
using Fleans.E2E.Tests.PageObjects;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fleans.E2E.Tests.Specs;

// Ports tests/manual/28-api-auth (Scenario B), tests/manual/30-web-auth (Scenario 2) and the
// JWT-groups half of tests/manual/61-usertask-group-claim (#771). Needs FLEANS_E2E_AUTH=true:
// the AppHost then provisions Keycloak with Fleans.Aspire/e2e-auth/fleans-realm.json
// (alice ∈ managers, role admin; bob ∈ no group, role user; carol, role operator; dave, role
// deployer; erin, role viewer) and wires
// Api (JWT bearer) + Web (OIDC) to it. Role specs (#720) assert the realm's `roles` claim end to end;
// the full role-to-endpoint matrix lives in Fleans.Api.Tests/RoleAuthorizationTests.
[TestClass]
[TestCategory("E2E")]
[TestCategory(E2ECategories.Auth)]
public class AuthenticationTests : WorkflowE2ETestBase
{
    [TestInitialize]
    public void RequireAuthTopology()
    {
        if (!AspireFixture.AuthEnabled)
        {
            Assert.Inconclusive("E2E-Auth specs need FLEANS_E2E_AUTH=true (Keycloak + JWT/OIDC topology).");
        }
    }

    [TestMethod]
    public async Task Api_WithoutToken_Returns401_HealthStaysAnonymous()
    {
        using var anonymous = KeycloakTokenClient.CreateApiClient(accessToken: null);

        using (var tasks = await anonymous.GetAsync("/UserTasks"))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, tasks.StatusCode);
        }
        using (var deploy = await new FleansApiClient(anonymous).DisableAsync("does-not-matter"))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, deploy.StatusCode);
        }
        using (var garbage = KeycloakTokenClient.CreateApiClient("not-a-jwt"))
        using (var withGarbage = await garbage.GetAsync("/UserTasks"))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, withGarbage.StatusCode);
        }

        using var health = await anonymous.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode, "/health must stay anonymous under JWT auth.");
    }

    [TestMethod]
    public async Task Api_WithValidToken_Returns200()
    {
        var token = await KeycloakTokenClient.GetApiTokenAsync("alice", "alice");
        using var http = KeycloakTokenClient.CreateApiClient(token);

        using var tasks = await http.GetAsync("/UserTasks");
        Assert.AreEqual(HttpStatusCode.OK, tasks.StatusCode);

        var api = new FleansApiClient(http);
        var deployed = await api.DeployAsync(BpmnFixtureLoader.Load("61-usertask-group-claim", "group-claim.bpmn"));
        Assert.AreEqual("group-claim", deployed.ProcessDefinitionKey);
    }

    [TestMethod]
    public async Task Api_WithWrongAudienceToken_Returns401()
    {
        var token = await KeycloakTokenClient.GetTokenAsync(
            KeycloakTokenClient.OtherClientId, KeycloakTokenClient.OtherClientSecret, "alice", "alice");

        // Fixture sanity: the token is otherwise genuine (same issuer, signed by the realm) —
        // only the audience differs, so a 401 isolates audience validation.
        var payload = KeycloakTokenClient.DecodePayload(token);
        Assert.IsFalse(AudienceContains(payload, "fleans-api"), "fleans-e2e-other tokens must not carry aud=fleans-api.");

        using var http = KeycloakTokenClient.CreateApiClient(token);
        using var tasks = await http.GetAsync("/UserTasks");
        Assert.AreEqual(HttpStatusCode.Unauthorized, tasks.StatusCode);
    }

    [TestMethod]
    public async Task UserTaskClaim_UsesJwtGroups_BodySuppliedGroupsIgnored()
    {
        var aliceToken = await KeycloakTokenClient.GetApiTokenAsync("alice", "alice");
        var bobToken = await KeycloakTokenClient.GetApiTokenAsync("bob", "bob");
        using var aliceHttp = KeycloakTokenClient.CreateApiClient(aliceToken);
        using var bobHttp = KeycloakTokenClient.CreateApiClient(bobToken);
        var alice = new FleansApiClient(aliceHttp);
        var bob = new FleansApiClient(bobHttp);

        // Fixture sanity: alice's token carries groups=[managers], bob's carries none.
        Assert.IsTrue(GroupsOf(KeycloakTokenClient.DecodePayload(aliceToken)).Contains("managers"));
        Assert.IsFalse(GroupsOf(KeycloakTokenClient.DecodePayload(bobToken)).Contains("managers"));

        var deployed = await alice.DeployAsync(BpmnFixtureLoader.Load("61-usertask-group-claim", "group-claim.bpmn"));
        var started = await alice.StartAsync(deployed.ProcessDefinitionKey);
        var state = await alice.WaitForStateAsync(
            started.WorkflowInstanceId, s => s.ActiveActivityIds.Contains("ApproveTask"));
        var taskId = state.ActiveActivities.First(a => a.ActivityId == "ApproveTask").ActivityInstanceId;

        // Anti-spoofing: bob's token has no group, but he claims membership in the body.
        // Under JWT the body is ignored, so the claim must be rejected.
        using (var spoofed = await bob.ClaimUserTaskAsync(taskId, "bob", ["managers"]))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, spoofed.StatusCode,
                "Body-supplied groups must be ignored when JWT auth is enabled.");
        }
        var afterSpoof = await alice.GetUserTaskAsync(taskId);
        Assert.IsNotNull(afterSpoof);
        Assert.IsNull(afterSpoof.ClaimedBy, "Rejected claim must not change the task.");

        // alice's token carries groups=[managers]; she sends no body groups at all, so the
        // successful claim proves the groups were resolved from the JWT.
        using (var claim = await alice.ClaimUserTaskAsync(taskId, "alice", userGroups: null))
        {
            Assert.IsTrue(claim.IsSuccessStatusCode,
                $"Claim with groups from the JWT should succeed; got {(int)claim.StatusCode} {await claim.Content.ReadAsStringAsync()}.");
        }
        var claimed = await alice.GetUserTaskAsync(taskId);
        Assert.IsNotNull(claimed);
        Assert.AreEqual("alice", claimed.ClaimedBy);
    }

    [TestMethod]
    public async Task UserTaskClaimAndComplete_UseJwtUserId_BodySuppliedUserIdCannotImpersonate()
    {
        var aliceToken = await KeycloakTokenClient.GetApiTokenAsync("alice", "alice");
        var bobToken = await KeycloakTokenClient.GetApiTokenAsync("bob", "bob");
        using var aliceHttp = KeycloakTokenClient.CreateApiClient(aliceToken);
        using var bobHttp = KeycloakTokenClient.CreateApiClient(bobToken);
        var alice = new FleansApiClient(aliceHttp);
        var bob = new FleansApiClient(bobHttp);

        // Fixture sanity: the default Authentication:UserIdClaim is preferred_username.
        Assert.AreEqual("bob", KeycloakTokenClient.DecodePayload(bobToken).GetProperty("preferred_username").GetString());

        var deployed = await alice.DeployAsync(BpmnFixtureLoader.Load("69-usertask-jwt-user-id", "assignee-claim.bpmn"));
        var started = await alice.StartAsync(deployed.ProcessDefinitionKey);
        var state = await alice.WaitForStateAsync(
            started.WorkflowInstanceId, s => s.ActiveActivityIds.Contains("AssignedTask"));
        var taskId = state.ActiveActivities.First(a => a.ActivityId == "AssignedTask").ActivityInstanceId;

        // #793: bob (valid token) names alice — the task's assignee — in the body. The token is
        // authoritative under JWT, so the mismatch is rejected before reaching the domain.
        using (var spoofed = await bob.ClaimUserTaskAsync(taskId, "alice"))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, spoofed.StatusCode,
                "A body UserId that differs from the token must be rejected under JWT.");
            Assert.DoesNotContain("alice", await spoofed.Content.ReadAsStringAsync());
        }
        // Acting as himself, bob is not the assignee → domain rejection.
        using (var asBob = await bob.ClaimUserTaskAsync(taskId, userId: null))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, asBob.StatusCode);
        }
        var afterSpoof = await alice.GetUserTaskAsync(taskId);
        Assert.IsNotNull(afterSpoof);
        Assert.IsNull(afterSpoof.ClaimedBy, "Rejected claims must not change the task.");

        // alice sends no UserId at all — the claim succeeds as the token's user.
        using (var claim = await alice.ClaimUserTaskAsync(taskId, userId: null))
        {
            Assert.IsTrue(claim.IsSuccessStatusCode,
                $"Claim as the token's user should succeed; got {(int)claim.StatusCode} {await claim.Content.ReadAsStringAsync()}.");
        }
        var claimed = await alice.GetUserTaskAsync(taskId);
        Assert.IsNotNull(claimed);
        Assert.AreEqual("alice", claimed.ClaimedBy);

        // bob can't complete alice's claimed task by naming her either.
        using (var spoofedComplete = await bob.CompleteUserTaskAsync(taskId, "alice"))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, spoofedComplete.StatusCode);
        }
        using (var complete = await alice.CompleteUserTaskAsync(taskId, userId: null))
        {
            Assert.IsTrue(complete.IsSuccessStatusCode,
                $"Complete as the token's user should succeed; got {(int)complete.StatusCode} {await complete.Content.ReadAsStringAsync()}.");
        }
        await alice.WaitForCompletionAsync(started.WorkflowInstanceId);
    }

    [TestMethod]
    public async Task Api_Roles_FromKeycloakRealmRoles_EnforceTheMatrix()
    {
        using var aliceHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("alice", "alice"));
        using var carolHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("carol", "carol"));
        using var bobHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("bob", "bob"));
        var alice = new FleansApiClient(aliceHttp);
        var carol = new FleansApiClient(carolHttp);
        var bpmn = BpmnFixtureLoader.Load("61-usertask-group-claim", "group-claim.bpmn");

        // admin (alice) deploys.
        var deployed = await alice.DeployAsync(bpmn);

        // operator (carol) starts an instance but may not deploy or disable.
        var started = await carol.StartAsync(deployed.ProcessDefinitionKey);
        Assert.AreNotEqual(Guid.Empty, started.WorkflowInstanceId);
        using (var deploy = await carolHttp.PostAsJsonAsync("/Definitions/deploy", new { BpmnXml = bpmn }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, deploy.StatusCode, "operator must not deploy");
        }
        using (var disable = await carol.DisableAsync(deployed.ProcessDefinitionKey))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, disable.StatusCode, "operator must not disable");
        }

        // deployer (dave) deploys without operator, but may not start or disable.
        using (var daveHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("dave", "dave")))
        {
            var redeployed = await new FleansApiClient(daveHttp).DeployAsync(bpmn);
            Assert.AreEqual(deployed.ProcessDefinitionKey, redeployed.ProcessDefinitionKey);
            using var start = await daveHttp.PostAsJsonAsync("/Execution/start", new { WorkflowId = deployed.ProcessDefinitionKey });
            Assert.AreEqual(HttpStatusCode.Forbidden, start.StatusCode, "deployer alone must not start instances");
            using var disable = await new FleansApiClient(daveHttp).DisableAsync(deployed.ProcessDefinitionKey);
            Assert.AreEqual(HttpStatusCode.Forbidden, disable.StatusCode, "deployer must not disable");
        }

        // user (bob) reaches the tasklist only.
        using (var tasks = await bobHttp.GetAsync("/UserTasks"))
        {
            Assert.AreEqual(HttpStatusCode.OK, tasks.StatusCode);
        }
        using (var start = await bobHttp.PostAsJsonAsync("/Execution/start", new { WorkflowId = deployed.ProcessDefinitionKey }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, start.StatusCode, "user must not start instances");
        }
        using (var state = await bobHttp.GetAsync($"/Instances/{started.WorkflowInstanceId}/state"))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, state.StatusCode, "user must not read instance state");
        }
    }

    // #1267 — a viewer reads the operations pages but gets no control that changes anything.
    [TestMethod]
    public async Task Viewer_ReadsApiAndPages_ButGetsNoMutatingControls()
    {
        using var aliceHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("alice", "alice"));
        using var erinHttp = KeycloakTokenClient.CreateApiClient(await KeycloakTokenClient.GetApiTokenAsync("erin", "erin"));
        var alice = new FleansApiClient(aliceHttp);
        var deployed = await alice.DeployAsync(BpmnFixtureLoader.Load("61-usertask-group-claim", "group-claim.bpmn"));
        var started = await alice.StartAsync(deployed.ProcessDefinitionKey);

        using (var state = await erinHttp.GetAsync($"/Instances/{started.WorkflowInstanceId}/state"))
        {
            Assert.AreEqual(HttpStatusCode.OK, state.StatusCode, "viewer reads instance state");
        }
        using (var start = await erinHttp.PostAsJsonAsync("/Execution/start", new { WorkflowId = deployed.ProcessDefinitionKey }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, start.StatusCode, "viewer must not start instances");
        }

        await Page.GotoAsync("/workflows");
        await Assertions.Expect(Page.Locator("#username")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Page.FillAsync("#username", "erin");
        await Page.FillAsync("#password", "erin");
        await Page.ClickAsync("#kc-login");

        // The row and its Instances button prove the grid rendered before the absence checks.
        var grid = Page.GetByTestId("workflows-grid");
        await Assertions.Expect(grid.GetByRole(AriaRole.Button, new() { Name = "Instances", Exact = true }).First).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        foreach (var action in new[] { "Start", "Edit", "Migrate", "Disable" })
            await Assertions.Expect(grid.GetByRole(AriaRole.Button, new() { Name = action, Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByTestId("workflows-start-business-id")).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByTestId("nav-events")).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByTestId("nav-editor")).ToHaveCountAsync(0);

        await Page.GotoAsync($"/process-instance/{started.WorkflowInstanceId}");
        await Assertions.Expect(Page.GetByTestId("instance-refresh")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });

        // A waiting message and a waiting signal: their rows are listed, without Send / Broadcast.
        var suffix = InlineBpmn.UniqueSuffix();
        var (msgName, sigName) = ($"e2e-viewer-msg-{suffix}", $"e2e-viewer-sig-{suffix}");
        await alice.DeployAsync(InlineBpmn.MessageCatch($"e2e-viewer-msgcatch-{suffix}", msgName));
        await alice.DeployAsync(InlineBpmn.SignalCatch($"e2e-viewer-sigcatch-{suffix}", sigName));
        await alice.StartAsync($"e2e-viewer-msgcatch-{suffix}", new() { ["requestId"] = suffix });
        await alice.StartAsync($"e2e-viewer-sigcatch-{suffix}");
        var events = new EventsPage(Page);
        await events.OpenAsync();
        await events.SearchAsync(suffix);
        await events.RefreshUntilCountAsync(events.MessageSubscriptionRow(msgName), 1);
        await events.RefreshUntilCountAsync(events.SignalSubscriptionRow(sigName), 1);
        await Assertions.Expect(Page.GetByTestId("events-send-message")).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByTestId("events-send-signal")).ToHaveCountAsync(0);
    }

    [TestMethod]
    public async Task Web_UserWithoutPageRole_SeesAccessDenied_NotALoginLoop()
    {
        await Page.GotoAsync("/workflows");
        await Assertions.Expect(Page.Locator("#username")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Page.FillAsync("#username", "bob");
        await Page.FillAsync("#password", "bob");
        await Page.ClickAsync("#kc-login");

        // bob holds only `user`: the viewer page is refused without another trip to Keycloak.
        await Assertions.Expect(Page.GetByTestId("access-denied")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        Assert.DoesNotStartWith($"{AspireFixture.KeycloakBaseUri!.Scheme}://{AspireFixture.KeycloakBaseUri.Authority}", Page.Url);
        await Assertions.Expect(Page.GetByTestId("nav-workflows")).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByTestId("nav-editor")).ToHaveCountAsync(0);

        // Settings needs no role.
        await Page.GotoAsync("/settings");
        await Assertions.Expect(Page.GetByTestId("access-denied")).ToHaveCountAsync(0);
    }

    [TestMethod]
    public async Task Web_RedirectsToIssuer_LoginEstablishesSession()
    {
        var keycloak = AspireFixture.KeycloakBaseUri!;

        await Page.GotoAsync("/workflows");

        // Anonymous visit → OIDC challenge → Keycloak login page for the fleans realm.
        // Keycloak may bounce /protocol/openid-connect/auth → /login-actions/authenticate before
        // rendering the form, so match on the realm prefix and then wait for the form itself.
        await WaitForUrlOrExplainAsync(
            new Regex("^" + Regex.Escape($"{keycloak.Scheme}://{keycloak.Authority}/realms/fleans/")));
        Assert.Contains("client_id=fleans-web", Page.Url);
        await Assertions.Expect(Page.Locator("#username")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });

        await Page.FillAsync("#username", "alice");
        await Page.FillAsync("#password", "alice");
        await Page.ClickAsync("#kc-login");

        // Back through /signin-oidc to the deep link, authenticated.
        await WaitForUrlOrExplainAsync(new Regex(@"^https://[^/]+/workflows$"));
        await Assertions.Expect(Page.GetByText("Signed in as alice")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });

        // The session cookie carries across navigations — no second trip to the issuer.
        await Page.GotoAsync("/");
        await Assertions.Expect(Page.GetByText("Signed in as alice")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        Assert.DoesNotStartWith($"{keycloak.Scheme}://{keycloak.Authority}", Page.Url);

        // Culture selection reloads the document and circuit; the OIDC session must survive it.
        var settings = new SettingsPage(Page);
        await settings.OpenAsync();
        await settings.SelectLanguageAsync("ru");
        await Assertions.Expect(Page.GetByText("Вы вошли как alice")).ToBeVisibleAsync();
        await Assertions.Expect(Page.Locator(".orbit-avatar")).ToHaveAttributeAsync("title", "Вы вошли как alice");
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Выйти", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Настройки", Exact = true })).ToBeVisibleAsync();
        await settings.SelectLanguageAsync("en");
        await Assertions.Expect(Page.GetByText("Signed in as alice")).ToBeVisibleAsync();
    }

    // #1015 — the editor's assistant panel forwards the signed-in user's access token to its backend
    // (AssistantTokenHandler reads it from the circuit's HttpContext; SaveTokens is on because the
    // E2E stack configures an assistant endpoint).
    [TestMethod]
    public async Task Web_AssistantPanel_ForwardsTheSignedInUsersAccessToken()
    {
        await Page.GotoAsync("/editor");
        await Assertions.Expect(Page.Locator("#username")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Page.FillAsync("#username", "alice");
        await Page.FillAsync("#password", "alice");
        await Page.ClickAsync("#kc-login");
        await WaitForUrlOrExplainAsync(new Regex(@"^https://[^/]+/editor$"));
        await Page.Locator(".editor-page[data-editor-ready='true']").WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 30_000 });

        var prompt = "token check " + InlineBpmn.UniqueSuffix();
        await Page.GetByTestId("editor-ai-toggle").ClickAsync();
        var panel = Page.GetByTestId("editor-ai-panel");
        await panel.GetByTestId("editor-ai-input").Locator("textarea").FillAsync(prompt);
        await panel.GetByTestId("editor-ai-send").ClickAsync();
        await Assertions.Expect(panel.GetByTestId("editor-ai-proposal")).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });

        var call = TestHttpServer.AssistantRequests.Single(c => c.Body.Contains(prompt, StringComparison.Ordinal));
        Assert.IsNotNull(call.Authorization, "the access token must be forwarded");
        Assert.StartsWith("Bearer ey", call.Authorization, "a JWT access token");
    }

    // #1025 — the Knowledge tab's calls carry the signed-in user's token too, including the capability
    // check that runs right after the first render rather than from a user's click.
    [TestMethod]
    public async Task Web_KnowledgeTab_ForwardsTheSignedInUsersAccessToken()
    {
        TestHttpServer.AssistantHasKnowledge = true;
        try
        {
            await Page.GotoAsync("/knowledge");
            await Assertions.Expect(Page.Locator("#username")).ToBeVisibleAsync(
                new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            await Page.FillAsync("#username", "alice");
            await Page.FillAsync("#password", "alice");
            await Page.ClickAsync("#kc-login");
            await WaitForUrlOrExplainAsync(new Regex(@"^https://[^/]+/knowledge$"));

            await Assertions.Expect(Page.GetByTestId("nav-knowledge")).ToBeVisibleAsync(
                new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            await Assertions.Expect(Page.GetByTestId("knowledge-sources")).ToContainTextAsync("bank/payments");

            var calls = TestHttpServer.KnowledgeCalls;
            Assert.IsTrue(calls.Any(c => c.PathAndQuery == "/assistant/capabilities"), "the capability check");
            Assert.IsTrue(calls.Any(c => c.PathAndQuery.StartsWith("/api/ai/knowledge/sources", StringComparison.Ordinal)), "the sources call");
            foreach (var call in calls)
                Assert.StartsWith("Bearer ey", call.Authorization ?? "", $"{call.PathAndQuery} must carry the access token");
        }
        finally
        {
            TestHttpServer.AssistantHasKnowledge = false;
        }
    }

    /// <summary>WaitForURL that reports where the browser actually ended up on timeout.</summary>
    private async Task WaitForUrlOrExplainAsync(Regex expected)
    {
        try
        {
            await Page.WaitForURLAsync(expected, new PageWaitForURLOptions { Timeout = 30_000 });
        }
        catch (TimeoutException)
        {
            var body = await Page.InnerTextAsync("body");
            Assert.Fail($"Expected URL matching {expected} but browser is at {Page.Url}. Page text: {body[..Math.Min(body.Length, 500)]}");
        }
    }

    private static bool AudienceContains(JsonElement payload, string audience)
    {
        if (!payload.TryGetProperty("aud", out var aud)) return false;
        return aud.ValueKind == JsonValueKind.Array
            ? aud.EnumerateArray().Any(a => a.GetString() == audience)
            : aud.GetString() == audience;
    }

    private static List<string> GroupsOf(JsonElement payload) =>
        payload.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array
            ? groups.EnumerateArray().Select(g => g.GetString()!).ToList()
            : [];
}
