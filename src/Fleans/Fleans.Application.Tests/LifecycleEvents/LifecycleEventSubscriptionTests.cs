using System.Collections.Concurrent;
using System.Dynamic;
using Fleans.Application.Grains;
using Fleans.Application.LifecycleEvents;
using Fleans.Application.LifecycleEvents.Grpc;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using Fleans.ExternalTasks.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SdkEvent = Fleans.ExternalTasks.Sdk.WorkflowLifecycleEvent;
using SdkType = Fleans.ExternalTasks.Sdk.WorkflowLifecycleEventType;

namespace Fleans.Application.Tests.LifecycleEvents;

/// <summary>
/// Lifecycle events end to end (#1166): the engine (TestCluster) journals a transition, the silo's
/// <see cref="LifecycleEventFanout"/> sends it to the subscription that
/// <see cref="WorkflowLifecycleEventsGrpcService"/> (on an in-process TestServer, as Fleans.Api
/// hosts it) holds for a real Fleans.ExternalTasks.Sdk subscriber.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LifecycleEventSubscriptionTests : WorkflowTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private WebApplication? _engine;
    private IHost? _subscriber;

    [TestInitialize]
    public void ResetRecorder() => Recorder.Reset();

    [TestCleanup]
    public async Task StopHosts()
    {
        if (_subscriber is not null)
        {
            await _subscriber.StopAsync();
            _subscriber.Dispose();
        }
        if (_engine is not null)
            await _engine.DisposeAsync();
    }

    [TestMethod]
    public async Task User_task_transitions_and_the_workflow_outcome_reach_the_subscriber_in_order()
    {
        // Arrange
        await SubscribeAsync();
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = instance.GetPrimaryKey();

        // Act + Assert
        await instance.StartWorkflow(UserTaskWorkflow("lifecycle-happy", assignee: "john", candidateGroups: ["managers"]));
        var created = await Recorder.WaitFor(instanceId, SdkType.UserTaskCreated);
        Assert.AreEqual("userTask1", created.ActivityId);
        Assert.AreEqual("john", created.Assignee);
        CollectionAssert.AreEqual(new[] { "managers" }, created.CandidateGroups!.ToArray());
        Assert.AreEqual("lifecycle-happy", created.WorkflowId);
        var taskId = created.ActivityInstanceId!.Value;

        await instance.ClaimUserTask(taskId, "john", []);
        var assigned = await Recorder.WaitFor(instanceId, SdkType.UserTaskAssigned);
        Assert.AreEqual("john", assigned.UserId);

        await instance.UnclaimUserTask(taskId);
        await Recorder.WaitFor(instanceId, SdkType.UserTaskUnassigned);

        await instance.ClaimUserTask(taskId, "john", []);
        await instance.CompleteUserTask(taskId, "john", new ExpandoObject());
        var completed = await Recorder.WaitFor(instanceId, SdkType.UserTaskCompleted);
        Assert.AreEqual(taskId, completed.ActivityInstanceId);
        await Recorder.WaitFor(instanceId, SdkType.WorkflowCompleted);

        // State after completion: each transition exactly once, in journal order.
        var received = Recorder.For(instanceId);
        CollectionAssert.AreEqual(
            new[]
            {
                SdkType.UserTaskCreated, SdkType.UserTaskAssigned, SdkType.UserTaskUnassigned,
                SdkType.UserTaskAssigned, SdkType.UserTaskCompleted, SdkType.WorkflowCompleted,
            },
            received.Select(e => e.Type).ToArray());
        CollectionAssert.AreEqual(received.Select(e => e.Sequence).Order().ToArray(), received.Select(e => e.Sequence).ToArray());
        Assert.HasCount(received.Count, received.Select(e => e.EventId).Distinct().ToList());
        Assert.IsTrue((await QueryService.GetStateSnapshot(instanceId))!.IsCompleted);
    }

    [TestMethod]
    public async Task A_failed_user_task_reaches_the_subscriber_as_failed_with_the_workflow_failure()
    {
        // Arrange
        await SubscribeAsync();
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = instance.GetPrimaryKey();
        await instance.StartWorkflow(UserTaskWorkflow("lifecycle-fail"));
        var taskId = (await Recorder.WaitFor(instanceId, SdkType.UserTaskCreated)).ActivityInstanceId!.Value;

        // Act
        await instance.FailUserTask(taskId, "REJECTED", "rejected by reviewer");

        // Assert — state after failure
        var failed = await Recorder.WaitFor(instanceId, SdkType.UserTaskFailed);
        Assert.AreEqual(taskId, failed.ActivityInstanceId);
        Assert.AreEqual("REJECTED", failed.ErrorCode);
        var workflowFailed = await Recorder.WaitFor(instanceId, SdkType.WorkflowFailed);
        Assert.AreEqual("REJECTED", workflowFailed.ErrorCode);
        Assert.AreEqual("userTask1", workflowFailed.ActivityId);
        Assert.IsFalse(Recorder.For(instanceId).Any(e => e.Type is SdkType.UserTaskCompleted or SdkType.UserTaskCancelled));
    }

    [TestMethod]
    public async Task A_cancelled_user_task_reaches_the_subscriber_as_cancelled()
    {
        // Arrange
        await SubscribeAsync();
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = instance.GetPrimaryKey();
        await instance.StartWorkflow(UserTaskWorkflow("lifecycle-cancel"));
        var taskId = (await Recorder.WaitFor(instanceId, SdkType.UserTaskCreated)).ActivityInstanceId!.Value;

        // Act
        await instance.CancelUserTask(taskId, "no longer needed");

        // Assert
        var cancelled = await Recorder.WaitFor(instanceId, SdkType.UserTaskCancelled);
        Assert.AreEqual(taskId, cancelled.ActivityInstanceId);
        Assert.AreEqual("userTask1", cancelled.ActivityId);
        Assert.IsFalse(Recorder.For(instanceId).Any(e => e.Type is SdkType.UserTaskCompleted or SdkType.UserTaskFailed));
    }

    [TestMethod]
    public async Task The_subscriber_receives_only_the_types_and_process_of_its_filter()
    {
        // Arrange
        await SubscribeAsync(o =>
        {
            o.EventTypes = [SdkType.WorkflowCompleted];
            o.WorkflowId = "lifecycle-wanted";
        });
        var other = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var wanted = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());

        // Act — the other process completes first, so its events would arrive before the wanted one's
        await other.StartWorkflow(StartEndWorkflow("lifecycle-other"));
        await wanted.StartWorkflow(StartEndWorkflow("lifecycle-wanted"));

        // Assert
        await Recorder.WaitFor(wanted.GetPrimaryKey(), SdkType.WorkflowCompleted);
        Assert.IsEmpty(Recorder.For(other.GetPrimaryKey()));
        Assert.HasCount(1, Recorder.All);
    }

    [TestMethod]
    public async Task The_subscriber_receives_only_events_of_the_processes_it_may_view()
    {
        // Arrange — no process is named, so the grants alone decide
        await SubscribeAsync(scope: new ProcessScope(false, [], ["lifecycle-mine-"]));
        var other = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var mine = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());

        // Act — the other process completes first, so its events would arrive before mine
        await other.StartWorkflow(StartEndWorkflow("lifecycle-other"));
        await mine.StartWorkflow(StartEndWorkflow("lifecycle-mine-1"));

        // Assert
        await Recorder.WaitFor(mine.GetPrimaryKey(), SdkType.WorkflowCompleted);
        Assert.IsEmpty(Recorder.For(other.GetPrimaryKey()));
    }

    private sealed class FixedAccess(ProcessScope scope) : ILifecycleEventAccess
    {
        public ProcessScope ScopeFor(Grpc.Core.ServerCallContext context, string? workflowId) => scope;
    }

    private async Task SubscribeAsync(
        Action<WorkflowLifecycleSubscriberOptions>? configure = null, ProcessScope? scope = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton<IGrainFactory>(Cluster.Client);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ILifecycleEventAccess>(new FixedAccess(scope ?? ProcessScope.All));
        builder.Services.Configure<LifecycleEventOptions>(o =>
        {
            o.RefreshInterval = TestLifecycleRefreshInterval;
            o.HeartbeatInterval = TimeSpan.FromSeconds(1);
            o.SubscriberTimeout = TimeSpan.FromSeconds(3);
        });
        _engine = builder.Build();
        _engine.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
        _engine.MapGrpcService<WorkflowLifecycleEventsGrpcService>();
        await _engine.StartAsync();

        var host = Host.CreateApplicationBuilder();
        host.Services.AddFleansLifecycleEventSubscriber<RecordingHandler>(o =>
        {
            o.EngineUrl = new Uri("http://engine");
            o.SubscriberName = "test-subscriber";
            o.HttpHandler = _engine.GetTestServer().CreateHandler();
            o.ReconnectDelay = TimeSpan.FromMilliseconds(200);
            configure?.Invoke(o);
        });
        _subscriber = host.Build();
        await _subscriber.StartAsync();
        await Recorder.Subscribed.Task.WaitAsync(Timeout);
    }

    private static WorkflowDefinition UserTaskWorkflow(string workflowId, string? assignee = null, List<string>? candidateGroups = null)
    {
        var start = new StartEvent("start");
        var userTask = new UserTask("userTask1", assignee, candidateGroups ?? [], [], null);
        var end = new EndEvent("end");
        return new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Activities = [start, userTask, end],
            SequenceFlows = [new SequenceFlow("s1", start, userTask), new SequenceFlow("s2", userTask, end)],
        };
    }

    private static WorkflowDefinition StartEndWorkflow(string workflowId)
    {
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        return new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Activities = [start, end],
            SequenceFlows = [new SequenceFlow("s1", start, end)],
        };
    }

    private sealed class RecordingHandler : WorkflowLifecycleEventHandler
    {
        public override Task OnSubscribedAsync(CancellationToken cancellationToken)
        {
            Recorder.Subscribed.TrySetResult();
            return Task.CompletedTask;
        }

        public override Task HandleAsync(SdkEvent lifecycleEvent, CancellationToken cancellationToken)
        {
            Recorder.Add(lifecycleEvent);
            return Task.CompletedTask;
        }
    }

    private static class Recorder
    {
        private static ConcurrentQueue<SdkEvent> _events = new();

        public static TaskCompletionSource Subscribed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static IReadOnlyList<SdkEvent> All => _events.ToList();

        public static void Reset()
        {
            _events = new ConcurrentQueue<SdkEvent>();
            Subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public static void Add(SdkEvent evt) => _events.Enqueue(evt);

        public static List<SdkEvent> For(Guid instanceId) => _events.Where(e => e.WorkflowInstanceId == instanceId).ToList();

        /// <summary>The last event of <paramref name="type"/> received for the instance, waiting until there is one.</summary>
        public static async Task<SdkEvent> WaitFor(Guid instanceId, SdkType type)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (true)
            {
                // A repeated type (claim → unclaim → claim) returns the latest one already received:
                // wait for a later event instead (the test waits for WorkflowCompleted after the second claim).
                var match = For(instanceId).LastOrDefault(e => e.Type == type);
                if (match is not null)
                    return match;
                Assert.IsTrue(DateTime.UtcNow < deadline,
                    $"No {type} for {instanceId}; received: {string.Join(", ", For(instanceId).Select(e => e.Type))}");
                await Task.Delay(25);
            }
        }
    }
}
