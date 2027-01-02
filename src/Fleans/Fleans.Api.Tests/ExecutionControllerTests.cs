using System.Dynamic;
using Fleans.Api.Controllers;
using Fleans.Application;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Fleans.Api.Tests;

/// <summary>Completion and failure of external tasks by activity instance id (#979).</summary>
[TestClass]
public class ExecutionControllerTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();
    private static readonly Guid ActivityInstanceId = Guid.NewGuid();

    private IWorkflowCommandService _commands = null!;
    private ExecutionController _controller = null!;

    [TestInitialize]
    public void Setup()
    {
        _commands = Substitute.For<IWorkflowCommandService>();
        _controller = new ExecutionController(_commands, TestProcessAccess.AuthOff);
    }

    [TestMethod]
    public async Task StartWorkflow_WhenTheStartTimesOut_Answers202WithTheInstanceId()
    {
        // Arrange — the first turn outlasts the grain-call timeout (#1040)
        _commands.StartWorkflow("wide", ProcessScope.All, Arg.Any<ExpandoObject?>(), Arg.Any<string?>())
            .Returns<Guid>(_ => throw new StartOutcomeUnknownException(InstanceId, new TimeoutException()));

        // Act
        var result = await _controller.StartWorkflow(new StartWorkflowRequest("wide"));

        // Assert
        var accepted = Assert.IsInstanceOfType<AcceptedResult>(result);
        Assert.AreEqual(InstanceId, ((StartWorkflowResponse)accepted.Value!).WorkflowInstanceId);
    }

    [TestMethod]
    public async Task StartWorkflow_WithProcessDefinitionId_StartsThatVersion()
    {
        // Arrange — the client pins the version it resolved earlier (#1239)
        const string v1 = "order:1:20260101T000000.0000000Z";
        _commands.StartWorkflowByProcessDefinitionId(v1, ProcessScope.All, "ORDER-1", Arg.Any<ExpandoObject?>())
            .Returns(InstanceId);

        // Act
        var result = await _controller.StartWorkflow(new StartWorkflowRequest(
            null, new() { ["product"] = "loan" }, "ORDER-1", ProcessDefinitionId: v1));

        // Assert
        var ok = Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(InstanceId, ((StartWorkflowResponse)ok.Value!).WorkflowInstanceId);
        await _commands.Received(1).StartWorkflowByProcessDefinitionId(v1, ProcessScope.All, "ORDER-1",
            Arg.Is<ExpandoObject?>(v => Equals(((IDictionary<string, object?>)v!)["product"], "loan")));
        await _commands.DidNotReceiveWithAnyArgs().StartWorkflow(default!, default!, default, default);
    }

    [TestMethod]
    public async Task StartWorkflow_ByProcessDefinitionId_WhenTheStartTimesOut_Answers202WithTheInstanceId()
    {
        // Arrange
        const string v1 = "order:1:20260101T000000.0000000Z";
        _commands.StartWorkflowByProcessDefinitionId(v1, ProcessScope.All, Arg.Any<string?>(), Arg.Any<ExpandoObject?>())
            .Returns<Guid>(_ => throw new StartOutcomeUnknownException(InstanceId, new TimeoutException()));

        // Act
        var result = await _controller.StartWorkflow(new StartWorkflowRequest(null, ProcessDefinitionId: v1));

        // Assert
        var accepted = Assert.IsInstanceOfType<AcceptedResult>(result);
        Assert.AreEqual(InstanceId, ((StartWorkflowResponse)accepted.Value!).WorkflowInstanceId);
    }

    [TestMethod]
    [DataRow(null, null, "WorkflowId or ProcessDefinitionId is required")]
    [DataRow("  ", " ", "WorkflowId or ProcessDefinitionId is required")]
    [DataRow("order", "order:1:20260101T000000.0000000Z", "not both")]
    public async Task StartWorkflow_WithoutExactlyOneOfTheIds_Answers400(
        string? workflowId, string? processDefinitionId, string expectedError)
    {
        // Act
        var result = await _controller.StartWorkflow(
            new StartWorkflowRequest(workflowId, ProcessDefinitionId: processDefinitionId));

        // Assert
        var badRequest = Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        StringAssert.Contains(((ErrorResponse)badRequest.Value!).Error, expectedError);
        await _commands.DidNotReceiveWithAnyArgs().StartWorkflow(default!, default!, default, default);
        await _commands.DidNotReceiveWithAnyArgs().StartWorkflowByProcessDefinitionId(default!, default, default);
    }

    [TestMethod]
    public async Task CompleteActivity_WithActivityInstanceId_CompletesThatInstance()
    {
        // Act
        var result = await _controller.CompleteActivity(
            new CompleteActivityRequest(InstanceId, "charge", new() { ["paymentRef"] = "ch_1" }, ActivityInstanceId));

        // Assert
        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).CompleteActivity(InstanceId, "charge", ActivityInstanceId,
            Arg.Is<ExpandoObject>(v => Equals(((IDictionary<string, object?>)v)["paymentRef"], "ch_1")), ProcessScope.All);
        await _commands.DidNotReceiveWithAnyArgs().CompleteActivity(default, default!, default(ExpandoObject)!, default!);
    }

    [TestMethod]
    [DoNotParallelize] // changes the process time zone
    public async Task CompleteActivity_DateTimeAtTheEndOfTheRange_IsPassedAsWritten()
    {
        // Arrange (#1273)
        using var _ = new Fleans.Domain.Tests.ServerTimeZone("Asia/Almaty");

        // Act
        await _controller.CompleteActivity(
            new CompleteActivityRequest(InstanceId, "charge", new() { ["paidAt"] = "9999-12-31T23:59:59+00:00" }));

        // Assert
        await _commands.Received(1).CompleteActivity(InstanceId, "charge", Arg.Is<ExpandoObject>(v =>
            Equals(((IDictionary<string, object?>)v)["paidAt"], new DateTime(9999, 12, 31, 23, 59, 59))), ProcessScope.All);
    }

    [TestMethod]
    public async Task CompleteActivity_WithoutActivityInstanceId_CompletesByActivityId()
    {
        // Act
        await _controller.CompleteActivity(new CompleteActivityRequest(InstanceId, "charge"));

        // Assert
        await _commands.Received(1).CompleteActivity(InstanceId, "charge", Arg.Any<ExpandoObject>(), ProcessScope.All);
    }

    [TestMethod]
    public async Task FailActivity_PassesTheErrorCodeAndVariables()
    {
        // Act
        var result = await _controller.FailActivity(new FailActivityRequest(
            InstanceId, "charge", ActivityInstanceId, "PAYMENT_DECLINED", "card declined",
            new() { ["reason"] = "insufficient-funds" }));

        // Assert
        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).FailActivity(InstanceId, "charge", ActivityInstanceId,
            "PAYMENT_DECLINED", "card declined",
            Arg.Is<ExpandoObject?>(v => Equals(((IDictionary<string, object?>)v!)["reason"], "insufficient-funds")), ProcessScope.All);
    }

    [TestMethod]
    public async Task FailActivity_WithoutErrorCode_Returns400()
    {
        // Act
        var result = await _controller.FailActivity(new FailActivityRequest(
            InstanceId, "charge", ActivityInstanceId, ""));

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        await _commands.DidNotReceiveWithAnyArgs().FailActivity(default, default!, default, default!, default!, default, default!);
    }

    [TestMethod]
    public async Task FailActivity_WithoutActivityInstanceId_Returns400()
    {
        // Act
        var result = await _controller.FailActivity(new FailActivityRequest(
            InstanceId, "charge", Guid.Empty, "PAYMENT_DECLINED"));

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task SendMessage_Delivered_Returns200_AndPassesTheWholeRequest()
    {
        // Arrange
        var keys = new Dictionary<string, string> { ["signActionId"] = "7" };
        _commands.SendMessage("paid", null, Arg.Any<ExpandoObject>(), ProcessScope.All, "ORDER-1", "key-1", keys)
            .Returns(SendMessageResult.CorrelatedTo(InstanceId));

        // Act
        var result = await _controller.SendMessage(new SendMessageRequest("paid", null, null, "ORDER-1", "key-1", keys));

        // Assert
        var response = (SendMessageResponse)Assert.IsInstanceOfType<OkObjectResult>(result).Value!;
        Assert.IsTrue(response.Delivered);
        Assert.IsTrue(response.Correlated);
        CollectionAssert.AreEqual(new[] { InstanceId }, response.WorkflowInstanceIds);
    }

    [TestMethod]
    public async Task SendMessage_NobodyWaits_Returns404()
    {
        // Arrange
        _commands.SendMessage(default!, default, default!, default!).ReturnsForAnyArgs(new SendMessageResult(Delivered: false));

        // Act
        var result = await _controller.SendMessage(new SendMessageRequest("paid", "o-1", null));

        // Assert
        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
    }

    [TestMethod]
    [DataRow(2, false, true, DisplayName = "Delivered to waiting instances")]
    [DataRow(0, true, true, DisplayName = "Only started an instance")]
    [DataRow(0, false, false, DisplayName = "Nobody waits and nothing starts")]
    public async Task SendSignal_Returns404_OnlyWhenNothingReceivedIt(int delivered, bool started, bool found)
    {
        // Arrange
        _commands.SendSignal("alarm", ProcessScope.All).Returns(new SendSignalResult(delivered, started ? [InstanceId] : []));

        // Act
        var result = await _controller.SendSignal(new SendSignalRequest("alarm"));

        // Assert
        if (!found)
        {
            Assert.IsInstanceOfType<NotFoundObjectResult>(result);
            return;
        }
        var response = (SendSignalResponse)Assert.IsInstanceOfType<OkObjectResult>(result).Value!;
        Assert.AreEqual(delivered, response.DeliveredCount);
        Assert.HasCount(started ? 1 : 0, response.WorkflowInstanceIds!);
    }
}
