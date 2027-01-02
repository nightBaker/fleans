using Fleans.Application;
using Fleans.Application.Bpmn;
using Fleans.Application.Deployments;
using Fleans.Application.Grains;
using Fleans.Application.StartEvents;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Orleans;
using System.Dynamic;

namespace Fleans.Application.Tests
{
    [TestClass]
    public class WorkflowCommandServiceTests
    {
        private WorkflowCommandService _commandService = null!;
        private IGrainFactory _grainFactory = null!;
        private IProcessDefinitionGrain _processGrain = null!;
        private IWorkflowQueryService _queries = null!;
        private readonly IBpmnConverter _converter = Substitute.For<IBpmnConverter>();

        private static StartEventLauncher NewLauncher(IGrainFactory grainFactory) =>
            new(grainFactory,
                new StartEventSubscriptionCache(grainFactory, TimeProvider.System, NullLogger<StartEventSubscriptionCache>.Instance),
                Options.Create(new WorkerEvaluatorOptions()),
                NullLogger<StartEventLauncher>.Instance);

        [TestInitialize]
        public void Setup()
        {
            _grainFactory = Substitute.For<IGrainFactory>();
            _processGrain = Substitute.For<IProcessDefinitionGrain>();
            _queries = Substitute.For<IWorkflowQueryService>();
            _commandService = new WorkflowCommandService(_grainFactory, NullLogger<WorkflowCommandService>.Instance,
                Options.Create(new DeploymentApprovalOptions()), Options.Create(new SignalCorrelationOptions()),
                NewLauncher(_grainFactory), _queries, _converter);
        }

        [TestMethod]
        public async Task StartWorkflow_ShouldStartTheNewInstance_InOneGrainCall()
        {
            // Arrange
            var workflowId = "test-workflow-1";
            var definition = Substitute.For<IWorkflowDefinition>();
            var variables = new ExpandoObject();
            var workflowInstance = Substitute.For<IWorkflowInstanceGrain>();
            Guid? instanceKey = null;

            _grainFactory.GetGrain<IProcessDefinitionGrain>(workflowId)
                .Returns(_processGrain);
            _processGrain.GetStartableDefinition()
                .Returns(Task.FromResult<IWorkflowDefinition?>(definition));
            _grainFactory.GetGrain<IWorkflowInstanceGrain>(Arg.Do<Guid>(key => instanceKey = key), Arg.Any<string?>())
                .Returns(workflowInstance);

            // Act
            var result = await _commandService.StartWorkflow(workflowId, variables, businessId: "ORDER-1");

            // Assert — the id returned is the grain started; one call carries everything (#863)
            Assert.AreEqual(instanceKey, result);
            await workflowInstance.Received(1).StartWorkflow(definition, null, "ORDER-1", variables, null);
            Assert.HasCount(1, workflowInstance.ReceivedCalls());
        }

        [TestMethod]
        public async Task StartWorkflow_WhenTheProcessIsDisabled_ThrowsAndStartsNothing()
        {
            // Arrange
            _grainFactory.GetGrain<IProcessDefinitionGrain>("disabled-process")
                .Returns(_processGrain);
            _processGrain.GetStartableDefinition()
                .Returns(Task.FromResult<IWorkflowDefinition?>(null));

            // Act & Assert — an InvalidOperationException: the API answers 409
            await Assert.ThrowsExactlyAsync<ProcessDisabledException>(
                () => _commandService.StartWorkflow("disabled-process"));
            _grainFactory.DidNotReceive().GetGrain<IWorkflowInstanceGrain>(Arg.Any<Guid>(), Arg.Any<string?>());
        }

        [TestMethod]
        public async Task StartWorkflowByProcessDefinitionId_ShouldStartThatVersion_UnlessTheProcessIsDisabled()
        {
            // Arrange
            const string processDefinitionId = "versioned-process:2:20260101T000000.0000000Z";
            var definition = Substitute.For<IWorkflowDefinition>();
            var workflowInstance = Substitute.For<IWorkflowInstanceGrain>();
            _grainFactory.GetGrain<IProcessDefinitionGrain>("versioned-process")
                .Returns(_processGrain);
            _processGrain.GetStartableDefinition(processDefinitionId)
                .Returns(Task.FromResult<IWorkflowDefinition?>(definition), Task.FromResult<IWorkflowDefinition?>(null));
            _grainFactory.GetGrain<IWorkflowInstanceGrain>(Arg.Any<Guid>(), Arg.Any<string?>())
                .Returns(workflowInstance);

            // Act
            await _commandService.StartWorkflowByProcessDefinitionId(processDefinitionId);

            // Assert
            await workflowInstance.Received(1).StartWorkflow(definition, null, null, null, null);
            await Assert.ThrowsExactlyAsync<ProcessDisabledException>(
                () => _commandService.StartWorkflowByProcessDefinitionId(processDefinitionId));
        }

        [TestMethod]
        public async Task StartWorkflowByProcessDefinitionId_MalformedId_ThrowsArgumentException_BeforeAnyGrainCall()
        {
            // Act & Assert — the API answers 400 (#1239)
            await Assert.ThrowsAsync<ArgumentException>(
                () => _commandService.StartWorkflowByProcessDefinitionId("order-v1"));
            _grainFactory.DidNotReceive().GetGrain<IProcessDefinitionGrain>(Arg.Any<string>(), Arg.Any<string?>());
        }

        [TestMethod]
        public async Task DeployWorkflow_WhenApprovalsAreRequired_ThrowsAndDeploysNothing()
        {
            // Arrange
            var service = new WorkflowCommandService(_grainFactory, NullLogger<WorkflowCommandService>.Instance,
                Options.Create(new DeploymentApprovalOptions { RequiredApprovals = 2 }), Options.Create(new SignalCorrelationOptions()),
                NewLauncher(_grainFactory), _queries, _converter);
            var workflow = new WorkflowDefinition { WorkflowId = "guarded", Activities = [], SequenceFlows = [] };

            // Act & Assert — an InvalidOperationException: the API answers 409
            await Assert.ThrowsExactlyAsync<DeploymentApprovalRequiredException>(
                () => service.DeployWorkflow(workflow, "<bpmn/>", ProcessScope.All));
            _grainFactory.DidNotReceive().GetGrain<IProcessDefinitionGrain>(Arg.Any<string>(), Arg.Any<string?>());
        }

        [TestMethod]
        public async Task SubmitDeployment_PassesThisClustersRequiredApprovals()
        {
            // Arrange
            var service = new WorkflowCommandService(_grainFactory, NullLogger<WorkflowCommandService>.Instance,
                Options.Create(new DeploymentApprovalOptions { RequiredApprovals = 2, ReviewerGroups = ["release-managers"] }), Options.Create(new SignalCorrelationOptions()),
                NewLauncher(_grainFactory), _queries, _converter);
            var requestGrain = Substitute.For<IDeploymentRequestGrain>();
            _grainFactory.GetGrain<IDeploymentRequestGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(requestGrain);

            // Act
            await service.SubmitDeployment("<bpmn/>", "alice", "note", deployDisabled: true, ProcessScope.All);

            // Assert
            await requestGrain.Received(1).Submit("<bpmn/>", "alice", "note", 2, true,
                Arg.Is<List<string>>(g => g.SequenceEqual(new[] { "release-managers" })));
        }

        [TestMethod]
        public async Task SubmitDeployment_WhenAnOpenRequestHoldsTheSameXml_ReturnsItAndCreatesNothing()
        {
            // Arrange
            var open = new DeploymentRequestState();
            open.Submit(Guid.NewGuid(), "order", "<bpmn/>", "ci-bot", null, 1, false, DateTimeOffset.UtcNow);
            _queries.FindOpenDeploymentRequest("<bpmn/>", false).Returns(open);

            // Act
            var submission = await _commandService.SubmitDeployment("<bpmn/>", "ci-bot", "commit abc", deployDisabled: false, ProcessScope.All);

            // Assert
            Assert.IsTrue(submission.AlreadyOpen);
            Assert.AreSame(open, submission.Request);
            _grainFactory.DidNotReceive().GetGrain<IDeploymentRequestGrain>(Arg.Any<Guid>(), Arg.Any<string?>());
        }

        [TestMethod]
        public async Task SubmitDeployment_WhenNoOpenRequestHoldsTheXml_SubmitsANewOne()
        {
            // Arrange
            var requestGrain = Substitute.For<IDeploymentRequestGrain>();
            var created = new DeploymentRequestState();
            requestGrain.Submit(default!, default!, default, default, default, default!).ReturnsForAnyArgs(created);
            _grainFactory.GetGrain<IDeploymentRequestGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(requestGrain);

            // Act
            var submission = await _commandService.SubmitDeployment("<bpmn/>", "ci-bot", null, deployDisabled: false, ProcessScope.All);

            // Assert
            Assert.IsFalse(submission.AlreadyOpen);
            Assert.AreSame(created, submission.Request);
            await _queries.Received(1).FindOpenDeploymentRequest("<bpmn/>", false);
        }

        private static readonly ProcessScope OrdersOnly = new(false, ["order"], []);

        [TestMethod]
        public async Task SubmitDeployment_ForAProcessOutsideTheScope_IsRefusedBeforeLookingForAnOpenRequest()
        {
            // Arrange
            _converter.ConvertFromXmlAsync("<bpmn/>")
                .Returns(new WorkflowDefinition { WorkflowId = "billing", Activities = [], SequenceFlows = [] });

            // Act & Assert
            var refused = await Assert.ThrowsExactlyAsync<ProcessOutsideScopeException>(
                () => _commandService.SubmitDeployment("<bpmn/>", "ci-bot", null, deployDisabled: false, OrdersOnly));
            Assert.AreEqual("billing", refused.ProcessDefinitionKey);
            Assert.IsEmpty(_queries.ReceivedCalls());
            Assert.IsEmpty(_grainFactory.ReceivedCalls());
        }

        [TestMethod]
        public async Task SubmitDeployment_OfInvalidXml_WithAScope_IsAnArgumentException()
        {
            // Arrange
            _converter.ConvertFromXmlAsync("<bad/>").Returns<WorkflowDefinition>(_ => throw new System.Xml.XmlException("no process"));

            // Act & Assert — 400, as the request grain answers a caller with a global role
            var invalid = await Assert.ThrowsExactlyAsync<ArgumentException>(
                () => _commandService.SubmitDeployment("<bad/>", "ci-bot", null, deployDisabled: false, OrdersOnly));
            StringAssert.Contains(invalid.Message, "no process");
        }

        [TestMethod]
        public async Task DeploymentDecisions_OnARequestOutsideTheScope_AnswerNotFound_WithoutReachingIt()
        {
            // Arrange — the read model shows nothing within the scope
            var requestId = Guid.NewGuid();
            _queries.GetDeploymentRequest(requestId, OrdersOnly).Returns((DeploymentRequestState?)null);

            // Act & Assert
            foreach (var decide in new Func<Task>[]
            {
                () => _commandService.ApproveDeployment(requestId, "bob", [], null, OrdersOnly),
                () => _commandService.RejectDeployment(requestId, "bob", [], "no", OrdersOnly),
                () => _commandService.WithdrawDeployment(requestId, "bob", OrdersOnly),
                () => _commandService.RetryDeployment(requestId, OrdersOnly),
            })
            {
                var notFound = await Assert.ThrowsExactlyAsync<IdOutsideScopeException>(decide);
                Assert.AreEqual("Deployment request not found.", notFound.Message);
            }
            Assert.IsEmpty(_grainFactory.ReceivedCalls());
        }

        [TestMethod]
        public async Task DeploymentDecision_OnARequestInsideTheScope_ReachesIt()
        {
            // Arrange
            var requestId = Guid.NewGuid();
            _queries.GetDeploymentRequest(requestId, OrdersOnly).Returns(new DeploymentRequestState());
            var requestGrain = Substitute.For<IDeploymentRequestGrain>();
            _grainFactory.GetGrain<IDeploymentRequestGrain>(requestId).Returns(requestGrain);

            // Act
            await _commandService.WithdrawDeployment(requestId, "bob", OrdersOnly);

            // Assert
            await requestGrain.Received(1).Withdraw("bob");
        }
    }
}
