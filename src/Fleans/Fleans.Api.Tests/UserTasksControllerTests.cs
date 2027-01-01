using System.Dynamic;
using Fleans.Api.Authorization;
using Fleans.Api.Controllers;
using Fleans.Application;
using Fleans.Application.DTOs;
using Fleans.Application.QueryModels;
using Fleans.ServiceDefaults.DTOs;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleans.Api.Tests;

[TestClass]
public class UserTasksControllerTests
{
    private static readonly Guid WorkflowInstanceId = Guid.NewGuid();
    private static readonly Guid TaskId = Guid.NewGuid();

    private IWorkflowCommandService _commands = null!;
    private IWorkflowQueryService _queries = null!;

    [TestInitialize]
    public void Setup()
    {
        _commands = Substitute.For<IWorkflowCommandService>();
        _queries = Substitute.For<IWorkflowQueryService>();
        _queries.GetUserTask(TaskId, Arg.Any<ProcessScope>()).Returns(new UserTaskResponse(
            WorkflowInstanceId, TaskId, "ApproveTask", "alice", [], [], null, "Created",
            DateTimeOffset.UtcNow, null, "orders"));
    }

    [TestMethod]
    public async Task Claim_Jwt_BodyUserIdOfAnotherUser_Returns403_AndDoesNotClaim()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.ClaimTask(TaskId, new ClaimTaskRequest("alice"));

        AssertForbidden(result);
        await _commands.DidNotReceiveWithAnyArgs().ClaimUserTask(default, default, default!, default!);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("alice", DisplayName = "Body user id matches the token")]
    public async Task Claim_Jwt_NoOrMatchingBodyUserId_ClaimsAsTokenUser(string? bodyUserId)
    {
        var controller = JwtController(tokenUser: "alice");

        var result = await controller.ClaimTask(TaskId, new ClaimTaskRequest(bodyUserId));

        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).ClaimUserTask(
            WorkflowInstanceId, TaskId, "alice", Arg.Any<IReadOnlyList<string>>());
    }

    [TestMethod]
    public async Task Complete_Jwt_BodyUserIdOfAnotherUser_Returns403_AndDoesNotComplete()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.CompleteTask(TaskId, new CompleteTaskRequest("alice", null));

        AssertForbidden(result);
        await _commands.DidNotReceiveWithAnyArgs().CompleteUserTask(default, default, default!, default!);
    }

    [TestMethod]
    public async Task Complete_Jwt_NoBody_CompletesAsTokenUser()
    {
        var controller = JwtController(tokenUser: "alice");

        var result = await controller.CompleteTask(TaskId, null);

        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).CompleteUserTask(
            WorkflowInstanceId, TaskId, "alice", Arg.Any<ExpandoObject>());
    }

    [TestMethod]
    public async Task Claim_NoAuth_UsesBodyUserId()
    {
        var controller = Controller(new BodyUserIdResolver(), new DefaultHttpContext());

        var result = await controller.ClaimTask(TaskId, new ClaimTaskRequest("alice"));

        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).ClaimUserTask(
            WorkflowInstanceId, TaskId, "alice", Arg.Any<IReadOnlyList<string>>());
    }

    [TestMethod]
    public async Task Claim_NoAuth_MissingUserId_Returns400()
    {
        var controller = Controller(new BodyUserIdResolver(), new DefaultHttpContext());

        var result = await controller.ClaimTask(TaskId, new ClaimTaskRequest(null));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        await _commands.DidNotReceiveWithAnyArgs().ClaimUserTask(default, default, default!, default!);
    }

    [TestMethod]
    public async Task Complete_NoAuth_MissingUserId_Returns400()
    {
        var controller = Controller(new BodyUserIdResolver(), new DefaultHttpContext());

        var result = await controller.CompleteTask(TaskId, new CompleteTaskRequest(" ", null));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        await _commands.DidNotReceiveWithAnyArgs().CompleteUserTask(default, default, default!, default!);
    }

    private static void AssertForbidden(IActionResult result)
    {
        var objectResult = Assert.IsInstanceOfType<ObjectResult>(result);
        Assert.AreEqual(StatusCodes.Status403Forbidden, objectResult.StatusCode);
        var error = Assert.IsInstanceOfType<ErrorResponse>(objectResult.Value);
        Assert.DoesNotContain("alice", error.Error);
        Assert.DoesNotContain("bob", error.Error);
    }

    [TestMethod]
    public async Task Unclaim_Jwt_UserWhoDoesNotHoldTheClaim_Returns403()
    {
        TaskClaimedBy("alice");
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.UnclaimTask(TaskId);

        AssertForbidden(result);
        await _commands.DidNotReceiveWithAnyArgs().UnclaimUserTask(default, default);
    }

    [TestMethod]
    [DataRow("alice", false, DisplayName = "The user holding the claim")]
    [DataRow("bob", true, DisplayName = "An operator")]
    public async Task Unclaim_Jwt_ClaimHolderOrOperator_Unclaims(string tokenUser, bool isOperator)
    {
        TaskClaimedBy("alice");
        var controller = JwtController(tokenUser, isOperator);

        var result = await controller.UnclaimTask(TaskId);

        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).UnclaimUserTask(WorkflowInstanceId, TaskId);
    }

    [TestMethod]
    public async Task Fail_Jwt_UserWhoDoesNotHoldTheClaim_Returns403()
    {
        TaskClaimedBy("alice");
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.FailTask(TaskId, new FailTaskRequest("E1", "boom"));

        AssertForbidden(result);
        await _commands.DidNotReceiveWithAnyArgs().FailUserTask(default, default, default!, default!);
    }

    [TestMethod]
    public async Task GetPendingTasks_Jwt_User_ListsOwnTasksOnly()
    {
        var controller = JwtController(tokenUser: "bob");

        await controller.GetPendingTasks();

        await _queries.Received(1).GetPendingUserTasks("bob", null, Arg.Any<PageRequest>(), ProcessScope.All);
    }

    [TestMethod]
    public async Task GetPendingTasks_Jwt_User_AnotherAssignee_Returns403()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.GetPendingTasks(assignee: "alice");

        AssertForbidden(result);
        await _queries.DidNotReceiveWithAnyArgs().GetPendingUserTasks(default, default, default!, default!);
    }

    [TestMethod]
    public async Task GetPendingTasks_Jwt_User_GroupTheyAreNotIn_Returns403()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.GetPendingTasks(candidateGroup: "managers");

        AssertForbidden(result);
        await _queries.DidNotReceiveWithAnyArgs().GetPendingUserTasks(default, default, default!, default!);
    }

    [TestMethod]
    public async Task GetPendingTasks_Jwt_User_OwnGroup_ListsThatGroup()
    {
        var controller = JwtController("bob", groups: ["managers"]);

        await controller.GetPendingTasks(candidateGroup: "managers");

        await _queries.Received(1).GetPendingUserTasks(null, "managers", Arg.Any<PageRequest>(), ProcessScope.All);
    }

    [TestMethod]
    public async Task GetPendingTasks_Jwt_Operator_ListsEverything()
    {
        var controller = JwtController("bob", isOperator: true);

        await controller.GetPendingTasks();

        await _queries.Received(1).GetPendingUserTasks(null, null, Arg.Any<PageRequest>(), ProcessScope.All);
    }

    [TestMethod]
    public async Task GetTask_Jwt_TaskOfAnotherUser_Returns404()
    {
        var controller = JwtController(tokenUser: "bob");

        var result = await controller.GetTask(TaskId);

        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
    }

    [TestMethod]
    [DataRow("alice", false, DisplayName = "The assignee")]
    [DataRow("bob", true, DisplayName = "An operator")]
    public async Task GetTask_Jwt_AssigneeOrOperator_ReturnsTheTask(string tokenUser, bool isOperator)
    {
        var controller = JwtController(tokenUser, isOperator);

        var result = await controller.GetTask(TaskId);

        Assert.IsInstanceOfType<OkObjectResult>(result);
    }

    [TestMethod]
    [DataRow("bob", "", "", true, DisplayName = "Candidate user")]
    [DataRow("", "managers", "", true, DisplayName = "Member of a candidate group")]
    [DataRow("", "Managers", "", false, DisplayName = "Group names are case-sensitive")]
    [DataRow("", "supervisors", "", false, DisplayName = "Member of another group")]
    [DataRow("", "supervisors", "bob", true, DisplayName = "Claim holder")]
    [DataRow("", "", "", true, DisplayName = "Unconstrained task")]
    public async Task GetTask_Jwt_User_SeesOnlyTasksTheyCouldClaimOrHold(
        string candidateUser, string candidateGroup, string claimedBy, bool visible)
    {
        // Arrange — bob is in the managers group and is not an operator
        static string[] List(string value) => value.Length == 0 ? [] : [value];
        _queries.GetUserTask(TaskId, Arg.Any<ProcessScope>()).Returns(new UserTaskResponse(
            WorkflowInstanceId, TaskId, "ApproveTask", null, List(candidateGroup), List(candidateUser),
            claimedBy.Length == 0 ? null : claimedBy, "Created", DateTimeOffset.UtcNow, null, "orders"));
        var controller = JwtController("bob", groups: ["managers"]);

        // Act
        var result = await controller.GetTask(TaskId);

        // Assert
        if (visible)
            Assert.IsInstanceOfType<OkObjectResult>(result);
        else
            Assert.IsInstanceOfType<NotFoundObjectResult>(result);
    }

    [TestMethod]
    public async Task ClaimAndComplete_RejectedByTheEngine_Return409WithItsMessage()
    {
        // Arrange
        _commands.ClaimUserTask(default, default, default!, default!)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("not authorized to claim")));
        _commands.CompleteUserTask(default, default, default!, default!)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("claimed by another user")));
        var controller = JwtController(tokenUser: "alice");

        // Act
        var claim = await controller.ClaimTask(TaskId, null);
        var complete = await controller.CompleteTask(TaskId, null);

        // Assert
        Assert.AreEqual("not authorized to claim", ConflictError(claim));
        Assert.AreEqual("claimed by another user", ConflictError(complete));

        static string ConflictError(IActionResult result) =>
            Assert.IsInstanceOfType<ErrorResponse>(Assert.IsInstanceOfType<ConflictObjectResult>(result).Value).Error;
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Finished task: 200, nothing to do")]
    [DataRow(false, DisplayName = "Unknown task: 404")]
    public async Task FailAndCancel_TaskNotActive_ChangeNothing(bool taskExisted)
    {
        // Arrange — a finished task has left the active registry but its record remains
        _queries.GetUserTask(TaskId, Arg.Any<ProcessScope>()).Returns((UserTaskResponse?)null);
        _queries.UserTaskExists(TaskId, Arg.Any<ProcessScope>()).Returns(taskExisted);
        var controller = JwtController("bob", isOperator: true);

        // Act
        var fail = await controller.FailTask(TaskId, new FailTaskRequest("E1", "boom"));
        var cancel = await controller.CancelTask(TaskId, null);

        // Assert
        foreach (var result in new[] { fail, cancel })
        {
            if (taskExisted)
                Assert.IsInstanceOfType<OkResult>(result);
            else
                Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        }
        await _commands.DidNotReceiveWithAnyArgs().FailUserTask(default, default, default!, default!);
        await _commands.DidNotReceiveWithAnyArgs().CancelUserTask(default, default, default);
    }

    [TestMethod]
    public async Task Fail_Jwt_ClaimHolder_FailsTheTaskWithTheirError()
    {
        TaskClaimedBy("alice");
        var controller = JwtController(tokenUser: "alice");

        var result = await controller.FailTask(TaskId, new FailTaskRequest(ErrorMessage: "boom", ErrorCode: "E1"));

        Assert.IsInstanceOfType<OkResult>(result);
        await _commands.Received(1).FailUserTask(WorkflowInstanceId, TaskId, "E1", "boom");
    }

    // ── Process roles (#1269): the task's process is "orders" ──

    private static bool IsProcesses(ProcessScope scope, string key) => !scope.IsAll && scope.Keys.SequenceEqual([key]);

    [TestMethod]
    [DataRow(null, null, false, DisplayName = "Everything: the tasks of their processes")]
    [DataRow("alice", null, false, DisplayName = "Another assignee: within their processes")]
    [DataRow(null, "supervisors", false, DisplayName = "A group they are not in: within their processes")]
    [DataRow("alice", "managers", false, DisplayName = "Another assignee in their group: within their processes")]
    [DataRow("bob", null, true, DisplayName = "Their own tasks: any process")]
    [DataRow(null, "managers", true, DisplayName = "Their group's tasks: any process")]
    public async Task GetPendingTasks_UserAndProcessOperator_TakesOnePath(string? assignee, string? group, bool ownWork)
    {
        var controller = JwtController("bob", [FleansRoles.User], ["operator:orders"], groups: ["managers"]);

        await controller.GetPendingTasks(assignee, group);

        await _queries.Received(1).GetPendingUserTasks(assignee, group, Arg.Any<PageRequest>(),
            Arg.Is<ProcessScope>(s => ownWork ? s.IsAll : IsProcesses(s, "orders")));
    }

    [TestMethod]
    public async Task GetPendingTasks_ProcessOperatorWithoutUser_StaysInTheirProcesses()
    {
        // Own work in other processes needs the global user role.
        var controller = JwtController("bob", [], ["operator:orders"]);

        await controller.GetPendingTasks(assignee: "bob");

        await _queries.Received(1).GetPendingUserTasks("bob", null, Arg.Any<PageRequest>(),
            Arg.Is<ProcessScope>(s => IsProcesses(s, "orders")));
    }

    [TestMethod]
    [DataRow("operator:orders", true, DisplayName = "Operator of the task's process")]
    [DataRow("operator:billing", false, DisplayName = "Operator of another process")]
    [DataRow("viewer:orders", false, DisplayName = "Viewer of the task's process")]
    public async Task ProcessOperator_HandlesForeignTasksOfTheirProcessesOnly(string grant, bool handles)
    {
        // Arrange — alice holds the claim; bob is a plain user with one grant
        TaskClaimedBy("alice");
        var controller = JwtController("bob", [FleansRoles.User], [grant]);

        // Act
        var unclaim = await controller.UnclaimTask(TaskId);
        var fail = await controller.FailTask(TaskId, new FailTaskRequest("E1", "boom"));

        // Assert
        foreach (var result in new[] { unclaim, fail })
        {
            if (handles)
                Assert.IsInstanceOfType<OkResult>(result);
            else
                AssertForbidden(result);
        }
    }

    [TestMethod]
    public async Task TaskOutsideTheCallersProcesses_AnswersLikeAnUnknownId()
    {
        // Arrange — as the query service answers: absent outside the scope, whatever its state
        _queries.GetUserTask(TaskId, Arg.Is<ProcessScope>(s => !s.Contains("orders"))).Returns((UserTaskResponse?)null);
        _queries.UserTaskExists(TaskId, Arg.Is<ProcessScope>(s => s.Contains("orders"))).Returns(true);
        var controller = JwtController("bob", [], ["operator:billing"]);

        // Act
        IActionResult[] results =
        [
            await controller.GetTask(TaskId),
            await controller.ClaimTask(TaskId, null),
            await controller.UnclaimTask(TaskId),
            await controller.CompleteTask(TaskId, null),
            await controller.FailTask(TaskId, new FailTaskRequest("E1", "boom")),
            await controller.CancelTask(TaskId, null),
        ];

        // Assert
        foreach (var result in results)
        {
            var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(result);
            Assert.AreEqual($"User task '{TaskId}' not found", Assert.IsInstanceOfType<ErrorResponse>(notFound.Value).Error);
        }
        Assert.IsEmpty(_commands.ReceivedCalls());
    }

    [TestMethod]
    public async Task Cancel_UserWhoOperatesAnotherProcess_Returns404_EvenForTheirOwnTask()
    {
        // Arrange — cancelling is an operator action, so only the operator scope counts
        _queries.GetUserTask(TaskId, Arg.Is<ProcessScope>(s => !s.Contains("orders"))).Returns((UserTaskResponse?)null);
        var controller = JwtController("alice", [FleansRoles.User], ["operator:billing"]);

        // Act
        var result = await controller.CancelTask(TaskId, null);

        // Assert
        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.IsEmpty(_commands.ReceivedCalls());
    }

    private void TaskClaimedBy(string user) =>
        _queries.GetUserTask(TaskId, Arg.Any<ProcessScope>()).Returns(new UserTaskResponse(
            WorkflowInstanceId, TaskId, "ApproveTask", null, [], [], user, "Claimed",
            DateTimeOffset.UtcNow, null, "orders"));

    private UserTasksController JwtController(string tokenUser, bool isOperator = false, string[]? groups = null) =>
        JwtController(tokenUser, [isOperator ? FleansRoles.Operator : FleansRoles.User], [], groups);

    private UserTasksController JwtController(
        string tokenUser, string[] roles, string[] processRoles, string[]? groups = null) =>
        Controller(
            UserIdResolverTests.Jwt(),
            UserIdResolverTests.Authenticated(
                [
                    ("preferred_username", tokenUser),
                    .. roles.Select(r => ("roles", r)),
                    .. processRoles.Select(r => (ProcessAccess.DefaultClaim, r)),
                    .. (groups ?? []).Select(g => ("groups", g)),
                ]),
            new JwtUserGroupResolver(new ConfigurationBuilder().Build()),
            TestProcessAccess.ProcessRolesOn);

    private UserTasksController Controller(
        IUserIdResolver userIdResolver, HttpContext httpContext, IUserGroupResolver? groupResolver = null,
        ProcessAccess? access = null) =>
        new(NullLogger<UserTasksController>.Instance, _commands, _queries,
            groupResolver ?? new BodyUserGroupResolver(), userIdResolver, access ?? TestProcessAccess.AuthOff)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
}
