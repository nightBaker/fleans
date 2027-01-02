using Fleans.Application;
using Fleans.Application.Conditions;
using Fleans.Application.Scripts;
using Fleans.Application.Events;
using Fleans.Application.Grains;
using Fleans.Application.Placement;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Events;
using Fleans.Domain.Persistence;
using Fleans.Domain.Sequences;
using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Scripts;
using Fleans.Worker.Placement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Orleans.EventSourcing.CustomStorage;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Fleans.Application.Tests
{
    [TestClass]
    [DoNotParallelize] // StubProcessDefinitionRepository's store is static
    public class ProcessDefinitionGrainTests
    {
        private TestCluster _cluster = null!;

        [TestInitialize]
        public void Setup()
        {
            StubProcessDefinitionRepository.Clear();
            var builder = new TestClusterBuilder();
            builder.AddSiloBuilderConfigurator<SiloConfigurator>();
            _cluster = builder.Build();
            _cluster.Deploy();
        }

        [TestCleanup]
        public void Cleanup()
        {
            _cluster?.StopAllSilos();
        }

        [TestMethod]
        public async Task GetStartableDefinition_ShouldReturnTheLatestVersion_WhenTheProcessIsActive()
        {
            // Arrange
            var workflowId = "test-workflow-1";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            var latest = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>");

            // Act
            var definition = await processGrain.GetStartableDefinition();

            // Assert
            Assert.IsNotNull(definition);
            Assert.AreEqual(latest.ProcessDefinitionId, definition.ProcessDefinitionId);
        }

        [TestMethod]
        public async Task DeployVersion_WithTheLatestVersionsXml_ReturnsThatVersionAndCreatesNone()
        {
            // Arrange — a GitOps sync applies the same commit again (#1230)
            var workflowId = "test-workflow-idempotent";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            var v1 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='same'/>");

            // Act
            var again = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='same'/>");
            var changed = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='changed'/>");
            var backToFirst = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='same'/>");

            // Assert
            Assert.IsFalse(v1.Unchanged);
            Assert.IsTrue(again.Unchanged);
            Assert.AreEqual(v1.ProcessDefinitionId, again.ProcessDefinitionId);
            Assert.AreEqual(1, again.Version);
            Assert.IsFalse(changed.Unchanged);
            Assert.AreEqual(2, changed.Version);
            Assert.IsFalse(backToFirst.Unchanged, "only the latest version counts: going back is a new version");
            Assert.AreEqual(3, backToFirst.Version);
        }

        [TestMethod]
        public async Task DeployVersion_WithTheLatestVersionsXml_AfterReactivation_CreatesNoVersion()
        {
            // Arrange — versions loaded at activation carry no XML (#860), so the comparison
            // has to read the latest one's from storage.
            var workflowId = "test-workflow-idempotent-reactivated";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            var v1 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='kept'/>");
            await _cluster.GrainFactory.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

            // Act
            var again = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn id='kept'/>");

            // Assert
            Assert.IsTrue(again.Unchanged);
            Assert.AreEqual(v1.ProcessDefinitionId, again.ProcessDefinitionId);
        }

        [TestMethod]
        public async Task DeployVersion_WithTheLatestVersionsXml_WhileDisabled_StaysDisabled()
        {
            // Arrange
            var workflowId = "test-workflow-idempotent-disabled";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            await processGrain.Disable();

            // Act
            var again = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");

            // Assert
            Assert.IsTrue(again.Unchanged);
            Assert.IsFalse(again.IsActive);
            Assert.IsFalse(await processGrain.IsActive());
        }

        [TestMethod]
        public async Task DeployVersion_WhenTheSaveFails_KeepsServingThePreviousVersion()
        {
            // Arrange
            var workflowId = "test-workflow-failed-save";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            var v1 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            StubProcessDefinitionRepository.FailingKeys.Add(workflowId);

            // Act
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>"));
            }
            finally
            {
                StubProcessDefinitionRepository.FailingKeys.Remove(workflowId);
            }

            // Assert — the unsaved version is never served
            var latest = await processGrain.GetLatestDefinition();
            Assert.AreEqual(v1.ProcessDefinitionId, latest.ProcessDefinitionId);
            var v2 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>");
            Assert.AreEqual(2, v2.Version, "the failed deploy took no version number");
        }

        [TestMethod]
        public async Task DeployVersion_AfterAnotherActivationSavedTheNextVersion_RecoversOnTheNextDeploy()
        {
            // Arrange — version 2 saved behind this activation's back, as a second activation of
            // the key would during a cluster split; the store rejects a second version 2 (#1224)
            var workflowId = "test-workflow-lost-race";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='1'/>");
            await new StubProcessDefinitionRepository().SaveAsync(new ProcessDefinition
            {
                ProcessDefinitionId = $"{workflowId}:2:20261214T000000.0000000Z",
                ProcessDefinitionKey = workflowId,
                Version = 2,
                DeployedAt = DateTimeOffset.UtcNow,
                Workflow = CreateSimpleWorkflow(workflowId),
                BpmnXml = "<bpmn v='2-elsewhere'/>"
            });

            // Act
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>"));
            var retried = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>");

            // Assert — the grain reloaded its versions instead of failing every deploy
            Assert.AreEqual(3, retried.Version);
            Assert.IsFalse(retried.Unchanged);
        }

        [TestMethod]
        public async Task Disable_WhenTheUpdateFails_StaysActive()
        {
            // Arrange
            var workflowId = "test-workflow-failed-disable";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            StubProcessDefinitionRepository.FailingKeys.Add(workflowId);

            // Act
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => processGrain.Disable());
            }
            finally
            {
                StubProcessDefinitionRepository.FailingKeys.Remove(workflowId);
            }

            // Assert
            Assert.IsTrue(await processGrain.IsActive());
            Assert.IsNotNull(await processGrain.GetStartableDefinition());
        }

        [TestMethod]
        public async Task GetStartableDefinition_ShouldReturnTheNamedVersion()
        {
            // Arrange
            var workflowId = "test-workflow-versions";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            var v1 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn v='2'/>");

            // Act
            var definition = await processGrain.GetStartableDefinition(v1.ProcessDefinitionId);

            // Assert
            Assert.IsNotNull(definition);
            Assert.AreEqual(v1.ProcessDefinitionId, definition.ProcessDefinitionId);
            await Assert.ThrowsAsync<KeyNotFoundException>(
                () => processGrain.GetStartableDefinition($"{workflowId}:9:20260101T000000.0000000Z"));
        }

        [TestMethod]
        public async Task GetStartableDefinition_ShouldReturnNull_WhenTheProcessIsDisabled()
        {
            // Arrange — the one process-disabled check every start path uses (#863)
            var workflowId = "test-workflow-disabled";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
            var v1 = await processGrain.DeployVersion(CreateSimpleWorkflow(workflowId), "<bpmn/>");
            await processGrain.Disable();

            // Act & Assert — the latest version and any named version alike
            Assert.IsNull(await processGrain.GetStartableDefinition());
            Assert.IsNull(await processGrain.GetStartableDefinition(v1.ProcessDefinitionId));

            await processGrain.Enable();
            Assert.IsNotNull(await processGrain.GetStartableDefinition());
        }

        [TestMethod]
        public async Task GetStartableDefinition_ShouldThrow_WhenWorkflowNotRegistered()
        {
            // Arrange
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>("non-existent-workflow");

            // Act & Assert
            await Assert.ThrowsAsync<KeyNotFoundException>(() => processGrain.GetStartableDefinition());
        }

        [TestMethod]
        public async Task GetStartableDefinition_UnknownVersionOfAnUnregisteredKey_NamesTheVersion()
        {
            // Arrange — a REST client tells an unknown version from an unknown key (#1239)
            const string processDefinitionId = "never-deployed:1:20260101T000000.0000000Z";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>("never-deployed");

            // Act
            var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
                () => processGrain.GetStartableDefinition(processDefinitionId));

            // Assert
            StringAssert.Contains(ex.Message, $"Process definition with id '{processDefinitionId}'");
        }

        [TestMethod]
        public async Task DeployVersion_ShouldPreserveMessages_WhenWorkflowHasMessageDefinitions()
        {
            // Arrange
            var processKey = "msg-workflow";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(processKey);

            var start = new StartEvent("start");
            var end = new EndEvent("end");
            var workflow = new WorkflowDefinition
            {
                WorkflowId = processKey,
                Activities = new List<Activity> { start, end },
                SequenceFlows = new List<SequenceFlow>
                {
                    new SequenceFlow("seq1", start, end)
                },
                Messages =
                [
                    new MessageDefinition("msg1", "paymentReceived", "orderId"),
                    new MessageDefinition("msg2", "cancellation", null)
                ]
            };

            // Act
            await processGrain.DeployVersion(workflow, "<bpmn/>");
            var retrieved = await processGrain.GetLatestDefinition();

            // Assert
            Assert.AreEqual(2, retrieved.Messages.Count);

            Assert.AreEqual("msg1", retrieved.Messages[0].Id);
            Assert.AreEqual("paymentReceived", retrieved.Messages[0].Name);
            Assert.AreEqual("orderId", retrieved.Messages[0].CorrelationKeyExpression);

            Assert.AreEqual("msg2", retrieved.Messages[1].Id);
            Assert.AreEqual("cancellation", retrieved.Messages[1].Name);
            Assert.IsNull(retrieved.Messages[1].CorrelationKeyExpression);
        }

        [TestMethod]
        public async Task DeployVersion_ShouldPreserveEveryDefinitionMember_AndStampProcessDefinitionId()
        {
            // Arrange
            var processKey = "esc-workflow";
            var processGrain = _cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(processKey);
            var workflow = CreateSimpleWorkflow(processKey) with
            {
                Signals = [new SignalDefinition("sig1", "orderShipped")],
                Escalations = [new EscalationDefinition("esc1", "LATE", "Late delivery")]
            };

            // Act
            var summary = await processGrain.DeployVersion(workflow, "<bpmn/>");
            var retrieved = await processGrain.GetLatestDefinition();

            // Assert
            Assert.AreEqual(summary.ProcessDefinitionId, retrieved.ProcessDefinitionId);
            Assert.AreEqual("sig1", retrieved.Signals.Single().Id);
            var escalation = retrieved.Escalations.Single();
            Assert.AreEqual("esc1", escalation.Id);
            Assert.AreEqual("LATE", escalation.EscalationCode);
        }

        private static WorkflowDefinition CreateSimpleWorkflow(string workflowId)
        {
            var start = new StartEvent("start");
            var task = new TaskActivity("task");
            var end = new EndEvent("end");

            return new WorkflowDefinition
            {
                WorkflowId = workflowId,
                Activities = new List<Activity> { start, task, end },
                SequenceFlows = new List<SequenceFlow>
                {
                    new SequenceFlow("seq1", start, task),
                    new SequenceFlow("seq2", task, end)
                }
            };
        }

        private class SiloConfigurator : ISiloConfigurator
        {
            public void Configure(ISiloBuilder hostBuilder) =>
                hostBuilder
                    .Configure<Orleans.Configuration.SiloOptions>(o =>
                        o.SiloName = "combined-test-" + Guid.NewGuid().ToString("N"))
                    .AddPlacementDirector<CorePlacementStrategy, CorePlacementDirector>()
                    .AddWorkerPlacementFilter()
                    .AddCustomStorageBasedLogConsistencyProviderAsDefault()
                    // Instances publish InstanceAdvanced to the read-model projector (#861).
                    .AddMemoryStreams(WorkflowEventsPublisher.StreamProvider)
                    .AddMemoryGrainStorage("PubSubStore")
                    .AddMemoryGrainStorage(GrainStorageNames.ProcessDefinitions)
                    .AddMemoryGrainStorage(GrainStorageNames.UserTasks)
                    .ConfigureServices(services =>
                    {
                        services.AddSingleton<IProcessDefinitionRepository, StubProcessDefinitionRepository>();
                        services.AddSingleton<IWorkflowQueryService, StubWorkflowQueryService>();
                        services.AddSingleton<IEventStore, InMemoryEventStore>();
                        services.AddSingleton<IWorkflowStateProjection, InMemoryWorkflowStateProjection>();
                        services.AddApplication();
                        services.AddSingleton(NSubstitute.Substitute.For<Fleans.Application.Bpmn.IBpmnConverter>());
                        // Deploys compile conditions and scripts (#975).
                        services.AddSingleton<IConditionExpressionEvaluator, DynamicExpressoConditionExpressionEvaluator>();
                        services.AddSingleton<IScriptExpressionExecutor, DynamicExpressoScriptExpressionExecutor>();
                        // Test-stub handlers are discovered by assembly scan; two share a class name.
                    });
        }

        private class StubWorkflowQueryService : IWorkflowQueryService
        {
            public Task<bool> IsInstanceInScope(Guid workflowInstanceId, ProcessScope scope) => throw new NotImplementedException();
            public Task<IReadOnlyList<DeploymentRequestSummary>> GetDeploymentRequests(ProcessScope scope, Fleans.Domain.States.DeploymentRequestStatus? status = null, int limit = 100) => throw new NotImplementedException();
            public Task<Fleans.Domain.States.DeploymentRequestState?> GetDeploymentRequest(Guid requestId, ProcessScope scope) => throw new NotImplementedException();
            public Task<Fleans.Domain.States.DeploymentRequestState?> FindOpenDeploymentRequest(string bpmnXml, bool deployDisabled) => throw new NotImplementedException();
            public Task<IReadOnlyList<ProcessVersionFingerprint>> GetVersionFingerprints(IReadOnlyCollection<string> processDefinitionKeys, bool latestOnly, ProcessScope scope) => throw new NotImplementedException();
            public Task<InstanceStateSnapshot?> GetStateSnapshot(Guid workflowInstanceId, ProcessScope scope) => Task.FromResult<InstanceStateSnapshot?>(null);
            public Task<int> GetMaxVersionByKeyAsync(string processDefinitionKey, ProcessScope scope) => Task.FromResult(0);
            public Task<PagedResult<ProcessDefinitionSummary>> GetAllProcessDefinitions(PageRequest page, ProcessScope scope) => Task.FromResult(new PagedResult<ProcessDefinitionSummary>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<ProcessDefinitionGroup>> GetProcessDefinitionGroups(PageRequest page, ProcessScope scope) => Task.FromResult(new PagedResult<ProcessDefinitionGroup>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKey(string processDefinitionKey, PageRequest page, ProcessScope scope, string? businessId = null) => Task.FromResult(new PagedResult<WorkflowInstanceInfo>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKeyAndVersion(string key, int version, PageRequest page, ProcessScope scope, string? businessId = null) => Task.FromResult(new PagedResult<WorkflowInstanceInfo>([], 0, page.Page, page.PageSize));
            public Task<string?> GetBpmnXml(Guid instanceId, ProcessScope scope) => Task.FromResult<string?>(null);
            public Task<string?> GetBpmnXmlByKey(string processDefinitionKey, ProcessScope scope) => Task.FromResult<string?>(null);
            public Task<string?> GetBpmnXmlByKeyAndVersion(string key, int version, ProcessScope scope) => Task.FromResult<string?>(null);
            public Task<string?> GetProcessDefinitionId(string key, int version, ProcessScope scope) => throw new NotImplementedException();
            public Task<IReadOnlyList<Guid>> GetRunningInstanceIds(string processDefinitionId, Guid? afterId, int limit, ProcessScope scope) => throw new NotImplementedException();
            public Task<int> CountRunningInstances(string processDefinitionId, ProcessScope scope) => throw new NotImplementedException();
            public Task<PagedResult<DTOs.UserTaskResponse>> GetPendingUserTasks(string? assignee, string? candidateGroup, PageRequest page, ProcessScope scope) => Task.FromResult(new PagedResult<DTOs.UserTaskResponse>([], 0, page.Page, page.PageSize));
            public Task<DTOs.UserTaskResponse?> GetUserTask(Guid activityInstanceId, ProcessScope scope) => Task.FromResult<DTOs.UserTaskResponse?>(null);
            public Task<bool> UserTaskExists(Guid activityInstanceId, ProcessScope scope) => Task.FromResult(false);
            public Task<IReadOnlyList<Domain.States.UserTaskState>> GetActiveUserTasksForWorkflow(Guid workflowInstanceId, ProcessScope scope) => Task.FromResult<IReadOnlyList<Domain.States.UserTaskState>>([]);
            public Task<PagedResult<MessageStartEventRow>> GetMessageStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default) => Task.FromResult(new PagedResult<MessageStartEventRow>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<SignalStartEventRow>> GetSignalStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default) => Task.FromResult(new PagedResult<SignalStartEventRow>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<ConditionalStartEventRow>> GetConditionalStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default) => Task.FromResult(new PagedResult<ConditionalStartEventRow>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<MessageSubscriptionRow>> GetActiveMessageSubscriptions(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default) => Task.FromResult(new PagedResult<MessageSubscriptionRow>([], 0, page.Page, page.PageSize));
            public Task<PagedResult<SignalSubscriptionRow>> GetActiveSignalSubscriptions(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default) => Task.FromResult(new PagedResult<SignalSubscriptionRow>([], 0, page.Page, page.PageSize));
        }

        private class StubProcessDefinitionRepository : IProcessDefinitionRepository
        {
            // Shared by the cluster's silos, as a database is: a grain that reactivates on the other
            // silo must find the versions it saved. Cleared before each test.
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProcessDefinition> _store =
                new(StringComparer.Ordinal);

            public static void Clear() => _store.Clear();

            public Task<ProcessDefinition?> GetByIdAsync(string processDefinitionId)
            {
                _store.TryGetValue(processDefinitionId, out var def);
                return Task.FromResult(def);
            }

            // Like EfCoreProcessDefinitionRepository, the versions come back without their XML (#860).
            public Task<List<ProcessDefinition>> GetByKeyAsync(string processDefinitionKey) =>
                Task.FromResult(_store.Values
                    .Where(d => d.ProcessDefinitionKey == processDefinitionKey)
                    .OrderBy(d => d.Version)
                    .Select(WithoutXml)
                    .ToList());

            private static ProcessDefinition WithoutXml(ProcessDefinition d)
            {
                var copy = new ProcessDefinition
                {
                    ProcessDefinitionId = d.ProcessDefinitionId,
                    ProcessDefinitionKey = d.ProcessDefinitionKey,
                    Version = d.Version,
                    DeployedAt = d.DeployedAt,
                    Workflow = d.Workflow,
                    BpmnXml = string.Empty,
                    ETag = d.ETag
                };
                copy.InheritStateFrom(d);
                return copy;
            }

            public Task<List<ProcessDefinition>> GetAllAsync() =>
                Task.FromResult(_store.Values.ToList());

            // Keys whose writes fail, as a transient database error would (#852).
            public static readonly HashSet<string> FailingKeys = new(StringComparer.Ordinal);

            public Task SaveAsync(ProcessDefinition definition)
            {
                if (FailingKeys.Contains(definition.ProcessDefinitionKey))
                    throw new InvalidOperationException("Simulated save failure");
                // Like the unique (key, version) index (#1224).
                if (_store.Values.Any(d => d.ProcessDefinitionKey == definition.ProcessDefinitionKey
                        && d.Version == definition.Version))
                    throw new InvalidOperationException("Simulated unique key-and-version violation");
                _store[definition.ProcessDefinitionId] = definition;
                return Task.CompletedTask;
            }

            public Task UpdateAsync(ProcessDefinition definition)
            {
                if (FailingKeys.Contains(definition.ProcessDefinitionKey))
                    throw new InvalidOperationException("Simulated update failure");
                if (!_store.TryGetValue(definition.ProcessDefinitionId, out var existing))
                    throw new InvalidOperationException(
                        $"Process definition '{definition.ProcessDefinitionId}' not found.");
                // Like the real repository, an update changes only the active flag.
                if (definition.IsActive) existing.Enable(); else existing.Disable();
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string processDefinitionId)
            {
                _store.TryRemove(processDefinitionId, out _);
                return Task.CompletedTask;
            }
        }
    }
}
