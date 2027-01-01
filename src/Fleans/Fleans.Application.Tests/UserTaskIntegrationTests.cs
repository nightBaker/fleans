using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Errors;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

[TestClass]
public class UserTaskIntegrationTests : WorkflowTestBase
{
    private static IWorkflowDefinition CreateUserTaskWorkflow(
        string? assignee = null,
        List<string>? candidateGroups = null,
        List<string>? candidateUsers = null,
        List<string>? expectedOutputs = null)
    {
        var start = new StartEvent("start");
        var userTask = new UserTask("userTask1", assignee,
            candidateGroups ?? [], candidateUsers ?? [], expectedOutputs);
        var end = new EndEvent("end");

        return new WorkflowDefinition
        {
            WorkflowId = "user-task-workflow",
            Activities = [start, userTask, end],
            SequenceFlows =
            [
                new SequenceFlow("seq1", start, userTask),
                new SequenceFlow("seq2", userTask, end)
            ]
        };
    }

    private async Task<IWorkflowInstanceGrain> StartUserTaskWorkflow(
        string? assignee = null,
        List<string>? candidateGroups = null,
        List<string>? candidateUsers = null,
        List<string>? expectedOutputs = null)
    {
        var workflow = CreateUserTaskWorkflow(assignee, candidateGroups, candidateUsers, expectedOutputs);
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        return grain;
    }

    private static async Task<Guid> ActiveUserTaskId(IWorkflowInstanceGrain grain) =>
        await (await grain.GetActiveActivities()).Single().GetActivityInstanceId();

    // --- Workflow starts with user task active ---

    [TestMethod]
    public async Task StartWorkflow_ShouldLeaveUserTaskActive()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        Assert.IsFalse(snapshot.IsCompleted);
        Assert.HasCount(1, snapshot.ActiveActivities);
        Assert.AreEqual("UserTask", snapshot.ActiveActivities[0].ActivityType);
    }

    [TestMethod]
    public async Task StartWorkflow_UserTaskRightAfterStart_IsRegisteredInTheReadModel()
    {
        // Regression (#863, #861): the start is one turn, so the user task registers before the
        // instance's first append — and long before the projector writes the instance's row.
        // The UserTasks row must not depend on it; no wait for the projector is needed.
        var grain = await StartUserTaskWorkflow(assignee: "john");
        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        var userTaskId = snapshot.ActiveActivities.Single().ActivityInstanceId;

        var task = await QueryService.GetUserTask(userTaskId, ProcessScope.All);

        Assert.IsNotNull(task, "the user task must be in the read model");
        Assert.AreEqual("john", task.Assignee);
    }

    // --- Claim lifecycle ---

    [TestMethod]
    public async Task ClaimUserTask_ShouldSucceed_WhenUserIsAssignee()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);

        // Verify task is still active (not completed yet)
        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        Assert.IsFalse(snapshot.IsCompleted);
        Assert.HasCount(1, snapshot.ActiveActivities);
    }

    // The API answers 409 only for an InvalidOperationException, so the type must survive the grain call.
    [TestMethod]
    [DataRow("john", null, DisplayName = "Another assignee")]
    [DataRow(null, "alice,bob", DisplayName = "Not a candidate user")]
    public async Task ClaimUserTask_ByAnUnauthorizedUser_IsRejected_AndLeavesTheTaskUnclaimed(
        string? assignee, string? candidateUsers)
    {
        // Arrange
        var grain = await StartUserTaskWorkflow(assignee, candidateUsers: candidateUsers?.Split(',').ToList());
        var taskId = await ActiveUserTaskId(grain);

        // Act
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => grain.ClaimUserTask(taskId, "charlie", []));

        // Assert
        var task = await Cluster.GrainFactory.GetGrain<IUserTaskGrain>(taskId).GetState();
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Created, task!.TaskState);
        Assert.IsNull(task.ClaimedBy);
    }

    [TestMethod]
    public async Task ClaimUserTask_ClaimedByAnotherCandidate_IsRejected_AndTheFirstClaimStands()
    {
        // Arrange — both users may claim the task; alice was first
        var grain = await StartUserTaskWorkflow(candidateUsers: ["alice", "bob"]);
        var taskId = await ActiveUserTaskId(grain);
        await grain.ClaimUserTask(taskId, "alice", []);

        // Act
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => grain.ClaimUserTask(taskId, "bob", []));

        // Assert — the task is still alice's, and she can complete it
        var task = await Cluster.GrainFactory.GetGrain<IUserTaskGrain>(taskId).GetState();
        Assert.AreEqual("alice", task!.ClaimedBy);
        await grain.CompleteUserTask(taskId, "alice", new ExpandoObject());
        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsTrue(snapshot!.IsCompleted);
    }

    // --- Unclaim ---

    [TestMethod]
    public async Task UnclaimUserTask_ShouldSucceed_AfterClaim()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);
        await grain.UnclaimUserTask(instanceId);

        // Task should still be active
        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        Assert.IsFalse(snapshot.IsCompleted);
    }

    // --- Complete user task ---

    [TestMethod]
    public async Task CompleteUserTask_ShouldCompleteWorkflow()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);
        await grain.CompleteUserTask(instanceId, "john", new ExpandoObject());

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsCompleted);
    }

    [TestMethod]
    public async Task CompleteUserTask_ShouldFail_WhenNotClaimed()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => grain.CompleteUserTask(instanceId, "john", new ExpandoObject()));

        // The rejected completion leaves the task where it was
        Assert.AreEqual(instanceId, await ActiveUserTaskId(grain));
    }

    [TestMethod]
    public async Task CompleteUserTask_ShouldFail_WhenWrongUser()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => grain.CompleteUserTask(instanceId, "alice", new ExpandoObject()));

        // The rejected completion leaves the task where it was
        Assert.AreEqual(instanceId, await ActiveUserTaskId(grain));
    }

    [TestMethod]
    public async Task CompleteUserTask_ShouldValidateExpectedOutputVariables()
    {
        var grain = await StartUserTaskWorkflow(
            assignee: "john",
            expectedOutputs: ["approval", "comment"]);

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);

        // Complete with missing variables should fail
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => grain.CompleteUserTask(instanceId, "john", new ExpandoObject()));

        // The rejected completion leaves the task where it was
        Assert.AreEqual(instanceId, await ActiveUserTaskId(grain));
    }

    [TestMethod]
    public async Task CompleteUserTask_ShouldSucceed_WithRequiredOutputVariables()
    {
        var grain = await StartUserTaskWorkflow(
            assignee: "john",
            expectedOutputs: ["approval"]);

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);

        dynamic vars = new ExpandoObject();
        vars.approval = "approved";

        await grain.CompleteUserTask(instanceId, "john", vars);

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsCompleted);
    }

    // --- CompleteActivity guard ---

    [TestMethod]
    public async Task CompleteActivity_ShouldThrow_ForUserTask()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await grain.CompleteActivity("userTask1", new ExpandoObject());
        });
    }

    // --- Per-task grain queries ---

    [TestMethod]
    public async Task UserTaskGrain_ShouldTrackPendingTasks()
    {
        var grain = await StartUserTaskWorkflow(
            assignee: "john", candidateGroups: ["managers"]);

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();

        Assert.IsNotNull(taskState);
        Assert.AreEqual("userTask1", taskState.ActivityId);
        Assert.AreEqual("john", taskState.Assignee);
        Assert.IsTrue(taskState.CandidateGroups.Contains("managers"));
    }

    [TestMethod]
    public async Task UserTaskGrain_ShouldMarkCompletedAfterCompletion()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);
        await grain.CompleteUserTask(instanceId, "john", new ExpandoObject());

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();

        Assert.IsNotNull(taskState);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Completed, taskState.TaskState);
    }

    [TestMethod]
    public async Task UserTaskGrain_ShouldReflectClaimState()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        await grain.ClaimUserTask(instanceId, "john", []);

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();

        Assert.IsNotNull(taskState);
        Assert.AreEqual("john", taskState.ClaimedBy);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Claimed, taskState.TaskState);
    }

    [TestMethod]
    public async Task RetriedRegistration_PreservesClaimAndCompletion()
    {
        var workflow = await StartUserTaskWorkflow(assignee: "john");
        var snapshot = await QueryService.GetStateSnapshot(workflow.GetPrimaryKey());
        var activityInstanceId = snapshot!.ActiveActivities.Single().ActivityInstanceId;
        var task = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(activityInstanceId);
        var created = await task.GetState();
        Assert.IsNotNull(created);
        var createdAt = created.CreatedAt;

        await workflow.ClaimUserTask(activityInstanceId, "john", []);
        await task.Register(workflow.GetPrimaryKey(), "process", "userTask1", "john", [], [], null);

        var claimed = await task.GetState();
        Assert.IsNotNull(claimed);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Claimed, claimed.TaskState);
        Assert.AreEqual("john", claimed.ClaimedBy);
        Assert.AreEqual(createdAt, claimed.CreatedAt);

        await workflow.CompleteUserTask(activityInstanceId, "john", new ExpandoObject());
        await task.Register(workflow.GetPrimaryKey(), "process", "userTask1", "john", [], [], null);

        var completed = await task.GetState();
        Assert.IsNotNull(completed);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Completed, completed.TaskState);
        Assert.AreEqual(createdAt, completed.CreatedAt);
        var final = await QueryService.GetStateSnapshot(workflow.GetPrimaryKey());
        Assert.IsTrue(final!.IsCompleted);
        Assert.IsFalse(final.IsFailed);
    }

    // --- FailActivity tests ---

    [TestMethod]
    public async Task FailActivity_GenericException_ShouldSetErrorCode500()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var exception = new Exception("Something went wrong");
        await grain.FailActivity("userTask1", exception);

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);

        var failedActivity = snapshot.CompletedActivities
            .FirstOrDefault(a => a.ActivityId == "userTask1");
        Assert.IsNotNull(failedActivity);
        Assert.IsNotNull(failedActivity.ErrorState);
        Assert.AreEqual("500", failedActivity.ErrorState.Code);
        Assert.AreEqual("Something went wrong", failedActivity.ErrorState.Message);
    }

    [TestMethod]
    public async Task FailActivity_BadRequestException_ShouldSetErrorCode400()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var exception = new BadRequestActivityException("Invalid input");
        await grain.FailActivity("userTask1", exception);

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);

        var failedActivity = snapshot.CompletedActivities
            .FirstOrDefault(a => a.ActivityId == "userTask1");
        Assert.IsNotNull(failedActivity);
        Assert.IsNotNull(failedActivity.ErrorState);
        Assert.AreEqual("400", failedActivity.ErrorState.Code);
        Assert.AreEqual("Invalid input", failedActivity.ErrorState.Message);
    }

    [TestMethod]
    public async Task FailActivity_ShouldTransitionToNextActivity()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var exception = new Exception("Failure");
        await grain.FailActivity("userTask1", exception);

        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.IsNotNull(snapshot);

        // Failed activity should be in completed list and workflow should progress
        var failedEntry = snapshot.CompletedActivities
            .FirstOrDefault(a => a.ActivityId == "userTask1");
        Assert.IsNotNull(failedEntry);

        // User task should no longer be active
        Assert.IsFalse(snapshot.ActiveActivities.Any(a => a.ActivityId == "userTask1"));
    }

    [TestMethod]
    public async Task FailActivity_ShouldMarkTaskFailed()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");

        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1")
            {
                instanceId = await a.GetActivityInstanceId();
                break;
            }
        }

        var exception = new Exception("Failure");
        await grain.FailActivity("userTask1", exception);

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();

        Assert.IsNotNull(taskState);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Failed, taskState.TaskState);
    }

    // --- Idempotency tests for FailUserTask / CancelUserTask ---

    [TestMethod]
    public async Task FailUserTask_Idempotent_SecondCallDoesNotThrow()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");
        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1") { instanceId = await a.GetActivityInstanceId(); break; }
        }

        await grain.FailUserTask(instanceId, "ERR-001", "First failure");
        await grain.FailUserTask(instanceId, "ERR-001", "Second failure");

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();
        Assert.IsNotNull(taskState);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Failed, taskState.TaskState);
    }

    [TestMethod]
    public async Task CancelUserTask_Idempotent_SecondCallDoesNotThrow()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");
        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1") { instanceId = await a.GetActivityInstanceId(); break; }
        }

        await grain.CancelUserTask(instanceId, "First cancel");
        await grain.CancelUserTask(instanceId, "Second cancel");

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();
        Assert.IsNotNull(taskState);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Cancelled, taskState.TaskState);
    }

    [TestMethod]
    public async Task FailUserTask_ThenCancel_SecondCallDoesNotThrow()
    {
        var grain = await StartUserTaskWorkflow(assignee: "john");
        var activeActivities = await grain.GetActiveActivities();
        Guid instanceId = default;
        foreach (var a in activeActivities)
        {
            if (await a.GetActivityId() == "userTask1") { instanceId = await a.GetActivityInstanceId(); break; }
        }

        await grain.FailUserTask(instanceId, "ERR-001", "Task failed");
        await grain.CancelUserTask(instanceId, "Cancel after fail");

        var taskGrain = Cluster.GrainFactory.GetGrain<IUserTaskGrain>(instanceId);
        var taskState = await taskGrain.GetState();
        Assert.IsNotNull(taskState);
        Assert.AreEqual(Domain.States.UserTaskLifecycleState.Failed, taskState.TaskState);
    }
}
