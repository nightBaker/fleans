using Fleans.Api.Authorization;
using Fleans.Api.Controllers;
using Fleans.Application;
using Fleans.Application.Bpmn;
using Fleans.Application.Deployments;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.States;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;

namespace Fleans.Api.Tests;

[TestClass]
public class DeploymentsControllerTests
{
    private static readonly Guid RequestId = Guid.NewGuid();

    private IWorkflowCommandService _commands = null!;
    private IWorkflowQueryService _queries = null!;

    [TestInitialize]
    public void Setup()
    {
        _commands = Substitute.For<IWorkflowCommandService>();
        _queries = Substitute.For<IWorkflowQueryService>();
        _commands.SubmitDeployment(default!, default!, default, default, default!)
            .ReturnsForAnyArgs(ci => new DeploymentSubmission(Request(requestedBy: ci.ArgAt<string>(1)), AlreadyOpen: false));
        _commands.ApproveDeployment(default, default!, default!, default, default!)
            .ReturnsForAnyArgs(_ => Request());
    }

    [TestMethod]
    public async Task Submit_Jwt_NoBodyRequester_SubmitsAsTokenUser()
    {
        var controller = JwtController(tokenUser: "alice");

        var result = await controller.Submit(new SubmitDeploymentRequest("<bpmn/>", "adds a timer"));

        var created = Assert.IsInstanceOfType<CreatedAtRouteResult>(result);
        var dto = Assert.IsInstanceOfType<DeploymentRequestDto>(created.Value);
        Assert.AreEqual("alice", dto.RequestedBy);
        Assert.AreEqual("Pending", dto.Status);
        await _commands.Received(1).SubmitDeployment("<bpmn/>", "alice", "adds a timer", false, ProcessScope.All);
    }

    [TestMethod]
    public async Task Submit_WhenAnOpenRequestHoldsTheSameXml_Returns200WithThatRequest()
    {
        // Configure(): re-stubbing through a plain call would run Setup's callback with null arguments.
        _commands.Configure().SubmitDeployment(default!, default!, default, default, default!)
            .ReturnsForAnyArgs(_ => new DeploymentSubmission(Request(requestedBy: "ci-bot"), AlreadyOpen: true));
        var controller = JwtController(tokenUser: "alice");

        var result = await controller.Submit(new SubmitDeploymentRequest("<bpmn/>"));

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result);
        var dto = Assert.IsInstanceOfType<DeploymentRequestDto>(ok.Value);
        Assert.AreEqual(RequestId, dto.Id);
        Assert.AreEqual("ci-bot", dto.RequestedBy);
    }

    [TestMethod]
    public async Task Submit_Jwt_BodyRequesterOfAnotherUser_Returns403_AndSubmitsNothing()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.Submit(new SubmitDeploymentRequest("<bpmn/>", RequestedBy: "alice"));

        var forbidden = Assert.IsInstanceOfType<ObjectResult>(result);
        Assert.AreEqual(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        await _commands.DidNotReceiveWithAnyArgs().SubmitDeployment(default!, default!, default, default, default!);
    }

    [TestMethod]
    public async Task Submit_NoAuth_WithoutRequester_Returns400()
    {
        var controller = BodyController();

        var result = await controller.Submit(new SubmitDeploymentRequest("<bpmn/>"));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        await _commands.DidNotReceiveWithAnyArgs().SubmitDeployment(default!, default!, default, default, default!);
    }

    [TestMethod]
    public async Task Approve_Jwt_ApprovesAsTokenUser()
    {
        var controller = JwtController(tokenUser: "bob", ("groups", "release-managers"));

        // Body groups are ignored under JWT: they come from the token's groups claim.
        var result = await controller.Approve(RequestId,
            new ApproveDeploymentRequest(Comment: "ok", UserGroups: ["admins"]));

        Assert.IsInstanceOfType<OkObjectResult>(result);
        await _commands.Received(1).ApproveDeployment(RequestId, "bob",
            Arg.Is<IReadOnlyList<string>>(g => g.SequenceEqual(new[] { "release-managers" })), "ok", ProcessScope.All);
    }

    [TestMethod]
    public async Task Reject_WithoutReason_Returns400()
    {
        var controller = BodyController();

        var result = await controller.Reject(RequestId, new RejectDeploymentRequest(" ", UserId: "bob"));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        await _commands.DidNotReceiveWithAnyArgs().RejectDeployment(default, default!, default!, default!, default!);
    }

    [TestMethod]
    public async Task Get_UnknownRequest_Returns404()
    {
        var controller = BodyController();

        var result = await controller.Get(RequestId);

        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
    }

    [TestMethod]
    public async Task Deploy_WhenApprovalsAreRequired_Returns409()
    {
        // The direct deploy endpoint must not bypass the review (#900).
        var converter = Substitute.For<IBpmnConverter>();
        converter.ConvertFromXmlAsync("<bpmn/>")
            .Returns(new WorkflowDefinition { WorkflowId = "p", Activities = [], SequenceFlows = [] });
        _commands.DeployWorkflow(default!, default!, default!).ThrowsAsyncForAnyArgs(new DeploymentApprovalRequiredException(2));
        var controller = new DefinitionsController(_commands, _queries, converter, Substitute.For<Fleans.Application.InstanceMigration.IInstanceMigrationService>(), TestProcessAccess.AuthOff);

        var result = await controller.DeployWorkflow(new DeployBpmnRequest("<bpmn/>"));

        await converter.Received(1).ConvertFromXmlAsync("<bpmn/>");
        var conflict = Assert.IsInstanceOfType<ConflictObjectResult>(result);
        var error = Assert.IsInstanceOfType<ErrorResponse>(conflict.Value);
        StringAssert.Contains(error.Error, "/Deployments/requests");
        Assert.AreEqual("approvals-required", error.Code);
    }

    [TestMethod]
    public async Task Deploy_InvalidDocumentOrDefinition_Returns400WithTheReason()
    {
        // Arrange — "<bad/>" fails to parse; "<bpmn/>" parses but the engine refuses the definition
        var converter = Substitute.For<IBpmnConverter>();
        converter.ConvertFromXmlAsync("<bad/>").ThrowsAsync(new System.Xml.XmlException("no process"));
        converter.ConvertFromXmlAsync("<bpmn/>")
            .Returns(new WorkflowDefinition { WorkflowId = "p", Activities = [], SequenceFlows = [] });
        _commands.DeployWorkflow(default!, default!, default!).ThrowsAsyncForAnyArgs(new InvalidOperationException("no start event"));
        var controller = new DefinitionsController(_commands, _queries, converter, Substitute.For<Fleans.Application.InstanceMigration.IInstanceMigrationService>(), TestProcessAccess.AuthOff);

        // Act
        var unparsable = await controller.DeployWorkflow(new DeployBpmnRequest("<bad/>"));
        var refused = await controller.DeployWorkflow(new DeployBpmnRequest("<bpmn/>"));

        // Assert
        Assert.AreEqual("Invalid BPMN: no process", Error(unparsable));
        Assert.AreEqual("Invalid BPMN: no start event", Error(refused));

        static string Error(IActionResult result) =>
            Assert.IsInstanceOfType<ErrorResponse>(Assert.IsInstanceOfType<BadRequestObjectResult>(result).Value).Error;
    }

    [TestMethod]
    public async Task Deploy_InfrastructureFailure_IsNotReportedAsInvalidBpmn()
    {
        // Arrange — an InvalidOperationException subclass: only the exact type is a validation error
        var converter = Substitute.For<IBpmnConverter>();
        converter.ConvertFromXmlAsync("<bpmn/>")
            .Returns(new WorkflowDefinition { WorkflowId = "p", Activities = [], SequenceFlows = [] });
        _commands.DeployWorkflow(default!, default!, default!).ThrowsAsyncForAnyArgs(new ObjectDisposedException("db-host-1"));
        var controller = new DefinitionsController(_commands, _queries, converter, Substitute.For<Fleans.Application.InstanceMigration.IInstanceMigrationService>(), TestProcessAccess.AuthOff);

        // Act & Assert — left to GlobalExceptionHandler, which hides its text
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => controller.DeployWorkflow(new DeployBpmnRequest("<bpmn/>")));
    }

    [TestMethod]
    public async Task ListLatestVersions_PassesDistinctKeys_LatestOnly()
    {
        _queries.GetVersionFingerprints(default!, default, default!).ReturnsForAnyArgs(
            [new ProcessVersionFingerprint("order-process", 3, true, DateTimeOffset.UtcNow, "abc")]);
        var controller = new DefinitionsController(_commands, _queries, Substitute.For<IBpmnConverter>(), Substitute.For<Fleans.Application.InstanceMigration.IInstanceMigrationService>(), TestProcessAccess.AuthOff);

        var result = await controller.ListLatestVersions(["order-process", "order-process"]);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        await _queries.Received(1).GetVersionFingerprints(
            Arg.Is<IReadOnlyCollection<string>>(k => k.SequenceEqual(new[] { "order-process" })), true, ProcessScope.All);
    }

    [TestMethod]
    public async Task ListLatestVersions_TooManyKeys_Returns400()
    {
        var controller = new DefinitionsController(_commands, _queries, Substitute.For<IBpmnConverter>(), Substitute.For<Fleans.Application.InstanceMigration.IInstanceMigrationService>(), TestProcessAccess.AuthOff);

        var result = await controller.ListLatestVersions(Enumerable.Range(0, 101).Select(i => $"p{i}").ToArray());

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    private static DeploymentRequestState Request(string requestedBy = "alice")
    {
        var request = new DeploymentRequestState();
        request.Submit(RequestId, "order-process", "<bpmn/>", requestedBy, null, 2, false, DateTimeOffset.UtcNow);
        return request;
    }

    private DeploymentsController JwtController(string tokenUser, params (string Type, string Value)[] extraClaims) =>
        Controller(UserIdResolverTests.Jwt(),
            UserIdResolverTests.Authenticated([("preferred_username", tokenUser), .. extraClaims]),
            new JwtUserGroupResolver(new ConfigurationBuilder().Build()));

    private DeploymentsController BodyController() =>
        Controller(new BodyUserIdResolver(), new DefaultHttpContext(), new BodyUserGroupResolver());

    private DeploymentsController Controller(IUserIdResolver userIdResolver, HttpContext httpContext,
        IUserGroupResolver groupResolver) =>
        new(NullLogger<DeploymentsController>.Instance, _commands, _queries, userIdResolver, groupResolver, TestProcessAccess.AuthOff)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
}
