using Fleans.Application;
using Fleans.Application.QueryModels;
using System.Security.Claims;
using Fleans.Application.Bpmn;
using Fleans.Domain;
using Fleans.Mcp.Tools;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Fleans.Mcp.Tests;

[TestClass]
public class InstanceToolsTests
{
    /// <summary>An <see cref="McpAccess"/> whose caller holds exactly <paramref name="allowedPolicies"/>.</summary>
    internal static McpAccess Access(params string[] allowedPolicies)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => allowedPolicies.Contains(call.Arg<string>())
                ? AuthorizationResult.Success()
                : AuthorizationResult.Failed());
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(new DefaultHttpContext());
        return new McpAccess(accessor, authorization);
    }

    [TestMethod]
    public async Task ReadTools_WithoutTheViewerRole_AreDenied()
    {
        // Arrange — a deployer may not read instances (#1177)
        var queryService = Substitute.For<IWorkflowQueryService>();
        var access = Access(FleansPolicies.RequireDeploy);

        // Act
        await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => InstanceTools.GetInstanceState(access, queryService, Guid.NewGuid().ToString()));
        await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => InstanceTools.ListInstances(access, queryService, "order-process"));
        await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => WorkflowTools.ListDefinitions(access, queryService));

        // Assert
        Assert.IsEmpty(queryService.ReceivedCalls());
    }

    [TestMethod]
    public async Task DeployWorkflow_WithoutTheDeployRole_IsDenied()
    {
        // Arrange — an operator may read but not deploy (#1177)
        var converter = Substitute.For<IBpmnConverter>();
        var commandService = Substitute.For<IWorkflowCommandService>();

        // Act
        var ex = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => WorkflowTools.DeployWorkflow(Access(FleansPolicies.RequireOperator, FleansPolicies.RequireViewer), converter, commandService, "<bpmn/>"));

        // Assert
        Assert.Contains("Access denied", ex.Message);
        Assert.IsEmpty(converter.ReceivedCalls());
        Assert.IsEmpty(commandService.ReceivedCalls());
    }

    [TestMethod]
    public async Task ListInstances_PassesBusinessIdThroughAsAnExactMatchFilter()
    {
        // Arrange
        var queryService = Substitute.For<IWorkflowQueryService>();
        queryService.GetInstancesByKey(default!, default!, default!, default)
            .ReturnsForAnyArgs(new PagedResult<WorkflowInstanceInfo>([], 0, 1, 50));

        // Act — `,` and `|` would split a Sieve filters term
        await InstanceTools.ListInstances(Access(FleansPolicies.RequireViewer), queryService, "order-process", businessId: "ACME, Inc|42");

        // Assert
        await queryService.Received(1).GetInstancesByKey("order-process", Arg.Any<PageRequest>(), ProcessScope.All, "ACME, Inc|42");
    }

    [TestMethod]
    public async Task GetInstanceState_UnknownInstance_SaysNotFound()
    {
        // Arrange
        var queryService = Substitute.For<IWorkflowQueryService>();
        queryService.GetStateSnapshot(default, default!).ReturnsForAnyArgs((InstanceStateSnapshot?)null);
        var id = Guid.NewGuid().ToString();

        // Act
        var ex = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => InstanceTools.GetInstanceState(Access(FleansPolicies.RequireViewer), queryService, id));

        // Assert — not wrapped as a failure to read
        Assert.AreEqual($"Workflow instance not found: {id}", ex.Message);
    }

    [TestMethod]
    public async Task DeployWorkflow_DeploysTheParsedDefinition_AndReturnsItsVersion()
    {
        // Arrange
        var definition = new WorkflowDefinition { WorkflowId = "order", Activities = [], SequenceFlows = [] };
        var converter = Substitute.For<IBpmnConverter>();
        converter.ConvertFromXmlAsync("<bpmn/>").Returns(definition);
        var commandService = Substitute.For<IWorkflowCommandService>();
        commandService.DeployWorkflow(definition, "<bpmn/>", ProcessScope.All)
            .Returns(new ProcessDefinitionSummary("order:3:x", "order", 3, DateTimeOffset.UtcNow, 0, 0));

        // Act
        var json = await WorkflowTools.DeployWorkflow(Access(FleansPolicies.RequireDeploy), converter, commandService, "<bpmn/>");

        // Assert
        using var result = System.Text.Json.JsonDocument.Parse(json);
        Assert.AreEqual("order", result.RootElement.GetProperty("ProcessDefinitionKey").GetString());
        Assert.AreEqual(3, result.RootElement.GetProperty("Version").GetInt32());
    }

    [TestMethod]
    public async Task DeployWorkflow_InvalidBpmn_TellsTheClientWhy_AndDeploysNothing()
    {
        // Arrange
        var converter = Substitute.For<IBpmnConverter>();
        converter.ConvertFromXmlAsync("<bpmn/>")
            .Returns(Task.FromException<WorkflowDefinition>(new InvalidOperationException("no start event")));
        var commandService = Substitute.For<IWorkflowCommandService>();

        // Act
        var ex = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(
            () => WorkflowTools.DeployWorkflow(Access(FleansPolicies.RequireDeploy), converter, commandService, "<bpmn/>"));

        // Assert
        Assert.Contains("no start event", ex.Message);
        Assert.IsEmpty(commandService.ReceivedCalls());
    }
}
