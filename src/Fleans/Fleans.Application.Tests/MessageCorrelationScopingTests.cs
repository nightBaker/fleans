using Fleans.Application.Grains;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// #1238 — a message correlated by several values (<c>correlationKey="businessId, signActionId"</c>)
/// and a send's <c>BusinessId</c> restricting delivery to instances of that business id.
/// </summary>
[TestClass]
public class MessageCorrelationScopingTests : WorkflowTestBase
{
    private const string MessageName = "otpConfirmed";

    private IWorkflowCommandService CommandService => GetSiloService<IWorkflowCommandService>();

    [TestMethod]
    public async Task CompositeKey_SameVariableDifferentBusinessIds_EachMessageReachesOnlyItsInstance()
    {
        // Arrange — two instances wait on the same message and signActionId, under different business ids
        await Deploy("composite-biz", "businessId, signActionId");
        var a = await Start("composite-biz", "ORDER-A", signActionId: "sign-1");
        var b = await Start("composite-biz", "ORDER-B", signActionId: "sign-1");
        await AssertWaiting(a);
        await AssertWaiting(b);

        // Act
        var result = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: "ORDER-A", correlationKeys: Keys(("signActionId", "sign-1")));

        // Assert
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted, "A's message reaches A");
        await AssertWaiting(b);

        var resultB = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: "ORDER-B", correlationKeys: Keys(("signActionId", "sign-1")));
        Assert.IsTrue(resultB.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(b))!.IsCompleted, "B's message reaches B");
    }

    [TestMethod]
    public async Task CompositeKey_ForeignBusinessId_IsNotDelivered()
    {
        // Arrange
        await Deploy("composite-foreign", "businessId, signActionId");
        var a = await Start("composite-foreign", "ORDER-A", signActionId: "sign-leaked");

        // Act — a caller authorised for ORDER-X knows the leaked signActionId
        var result = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: "ORDER-X", correlationKeys: Keys(("signActionId", "sign-leaked")));

        // Assert — the same outcome as no subscription
        Assert.IsFalse(result.Delivered);
        await AssertWaiting(a);
    }

    [TestMethod]
    public async Task CompositeKey_WithoutBusinessId_MatchesInAnyOrder()
    {
        // Arrange
        await Deploy("composite-vars", "tenantRef, signActionId");
        var a = await Start("composite-vars", businessId: null, signActionId: "sign-2", tenantRef: "t-1");

        // Act — names in another order than the BPMN lists them
        var wrong = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            correlationKeys: Keys(("signActionId", "sign-2"), ("tenantRef", "t-2")));
        var right = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            correlationKeys: Keys(("signActionId", "sign-2"), ("tenantRef", "t-1")));

        // Assert
        Assert.IsFalse(wrong.Delivered, "every value must match");
        Assert.IsTrue(right.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task CompositeKey_SingleKeyCraftedAsComposite_DoesNotMatch()
    {
        // Arrange
        await Deploy("composite-crafted", "businessId, signActionId");
        var a = await Start("composite-crafted", "ORDER-A", signActionId: "sign-3");

        // Act — a single correlation key spelled like the composite value
        var result = await CommandService.SendMessage(MessageName, "businessId=ORDER-A&signActionId=sign-3",
            new ExpandoObject());

        // Assert
        Assert.IsFalse(result.Delivered);
        await AssertWaiting(a);
    }

    [TestMethod]
    public async Task SingleKey_BusinessIdOnSend_DeliversOnlyToThatBusinessId()
    {
        // Arrange — a plain one-variable key, two instances that cannot share it, so one each
        await Deploy("single-biz", "signActionId");
        var a = await Start("single-biz", "ORDER-A", signActionId: "sign-4");
        var none = await Start("single-biz", businessId: null, signActionId: "sign-5");

        // Act
        var foreign = await CommandService.SendMessage(MessageName, "sign-4", new ExpandoObject(), businessId: "ORDER-B");
        var toNoBusinessId = await CommandService.SendMessage(MessageName, "sign-5", new ExpandoObject(), businessId: "ORDER-A");
        var own = await CommandService.SendMessage(MessageName, "sign-4", new ExpandoObject(), businessId: "ORDER-A");
        var unscoped = await CommandService.SendMessage(MessageName, "sign-5", new ExpandoObject());

        // Assert
        Assert.IsFalse(foreign.Delivered, "another business id is not delivered");
        Assert.IsFalse(toNoBusinessId.Delivered, "an instance without a business id does not match one");
        Assert.IsTrue(own.Delivered);
        Assert.IsTrue(unscoped.Delivered, "a send without a business id is not restricted");
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
        Assert.IsTrue((await QueryService.GetStateSnapshot(none))!.IsCompleted);
    }

    [TestMethod]
    public async Task SingleKey_ForeignBusinessId_WhileTheOwnersDeliveryIsInFlight_IsNotDelivered()
    {
        // Arrange — ORDER-A waits on sign-9, and a send from another business object arrives while
        // ORDER-A's own delivery is in flight
        await Deploy("single-biz-inflight", "signActionId");
        var a = await Start("single-biz-inflight", "ORDER-A", signActionId: "sign-9");
        await AssertWaiting(a);
        var correlation = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(
            MessageCorrelationKey.BuildForValue(MessageName, MessageCorrelationValue.Single("sign-9")));
        bool? foreignDelivered = null;
        MessageDeliveryFaults.FailNextDeliveryBeforeApply(a,
            during: async () => foreignDelivered = (await CommandService.SendMessage(
                MessageName, "sign-9", new ExpandoObject(), businessId: "ORDER-X")).Delivered,
            error: () => new TimeoutException("Injected failure before apply"));

        // Act
        await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => correlation.DeliverMessage(new ExpandoObject(), "send-1", "ORDER-A").AsTask());

        // Assert — the same outcome as no subscription, not "Concurrent delivery" (409), so the
        // caller cannot tell that another business id's instance waits on the key (#1238)
        Assert.AreEqual(false, foreignDelivered);
        await AssertWaiting(a);
        var own = await CommandService.SendMessage(MessageName, "sign-9", new ExpandoObject(), businessId: "ORDER-A");
        Assert.IsTrue(own.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task SingleKey_BusinessIdOfTheBufferedSubscriber_WhileAnothersDeliveryIsInFlight_IsRefusedAsConcurrent()
    {
        // Arrange — while ORDER-A's delivery is in flight, ORDER-B starts waiting on the same key
        // (its subscribe is buffered) and a send for ORDER-B arrives. The delivery's first attempt
        // fails transiently, so its retry completes ORDER-A.
        await Deploy("single-biz-buffered", "signActionId");
        var a = await Start("single-biz-buffered", "ORDER-A", signActionId: "sign-10");
        await AssertWaiting(a);
        var correlation = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(
            MessageCorrelationKey.BuildForValue(MessageName, MessageCorrelationValue.Single("sign-10")));
        Guid b = default;
        InvalidOperationException? refusal = null;
        MessageDeliveryFaults.FailNextDeliveryBeforeApply(a,
            during: async () =>
            {
                b = await Start("single-biz-buffered", "ORDER-B", signActionId: "sign-10");
                await AssertWaiting(b);
                try
                {
                    await CommandService.SendMessage(MessageName, "sign-10", new ExpandoObject(), businessId: "ORDER-B");
                }
                catch (InvalidOperationException e)
                {
                    refusal = e;
                }
            },
            error: () => new Orleans.Runtime.OrleansException("Injected transient failure"));

        // Act
        var receiver = await correlation.DeliverMessage(new ExpandoObject(), "send-1", "ORDER-A");

        // Assert — refused (409), not "nobody waits" (404 or a new instance), and a retry reaches ORDER-B
        Assert.AreEqual(a, receiver);
        Assert.IsNotNull(refusal, "a send for a waiting instance must not be reported undelivered");
        StringAssert.Contains(refusal.Message, "Concurrent delivery");
        await AssertWaiting(b);
        var retried = await CommandService.SendMessage(MessageName, "sign-10", new ExpandoObject(), businessId: "ORDER-B");
        Assert.IsTrue(retried.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(b))!.IsCompleted);
    }

    [TestMethod]
    public async Task BusinessIdOnlyKey_CorrelatesByBusinessIdAlone()
    {
        // Arrange
        await Deploy("biz-only", "businessId");
        var a = await Start("biz-only", "ORDER-ONLY");

        // Act
        var result = await CommandService.SendMessage(MessageName, null, new ExpandoObject(), businessId: "ORDER-ONLY");

        // Assert
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task CompositeKey_InstanceWithoutBusinessId_FailsTheCatch()
    {
        // Arrange
        await Deploy("composite-no-biz", "businessId, signActionId");

        // Act
        var a = await Start("composite-no-biz", businessId: null, signActionId: "sign-6");

        // Assert — a registration failure fails the activity, as for a missing correlation variable
        var snapshot = await QueryService.GetStateSnapshot(a);
        var failed = snapshot!.CompletedActivities.Single(x => x.ActivityId == "wait");
        Assert.IsNotNull(failed.ErrorState);
        StringAssert.Contains(failed.ErrorState.Message, "no business id");
        Assert.IsTrue(snapshot.IsFailed);
    }

    [TestMethod]
    public async Task CompositeKey_SentFromItsSubscriptionRow_IsDelivered()
    {
        // Arrange — what the admin UI's Send on the Events page has: the subscription row, as
        // WorkflowQueryService builds it from the correlation grain key
        await Deploy("composite-row", "businessId, signActionId");
        var a = await Start("composite-row", "ORDER-ROW", signActionId: "sign/&=7");
        await AssertWaiting(a);
        var key = MessageCorrelationKey.BuildForValue(MessageName, MessageCorrelationValue.Composite(
            [KeyValuePair.Create("businessId", "ORDER-ROW"), KeyValuePair.Create("signActionId", "sign/&=7")]));
        var row = new MessageSubscriptionRow(
            MessageCorrelationKey.MessageNameOf(key), MessageCorrelationKey.Parse(key).CorrelationKey,
            a, "wait", Guid.Empty, MessageCorrelationKey.ValueOf(key), "ORDER-ROW");

        // Act
        var (correlationKey, correlationKeys, businessId) = row.SendTarget();
        var result = await CommandService.SendMessage(row.MessageName, correlationKey, new ExpandoObject(),
            businessId, correlationKeys: correlationKeys);

        // Assert — sent as named values plus the business id, not as the displayed text
        Assert.IsNull(correlationKey);
        Assert.AreEqual("ORDER-ROW", businessId);
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task SingleKey_BlankValue_FailsTheCatch()
    {
        // Arrange
        await Deploy("single-blank", "signActionId");

        // Act — the variable holds only whitespace
        var a = await Start("single-blank", businessId: null, signActionId: " ");

        // Assert — a registration failure fails the activity (#761), it does not subscribe on "%20"
        var snapshot = await QueryService.GetStateSnapshot(a);
        var failed = snapshot!.CompletedActivities.Single(x => x.ActivityId == "wait");
        Assert.IsNotNull(failed.ErrorState);
        Assert.IsTrue(snapshot.IsFailed);
    }

    [TestMethod]
    public async Task CorrelationKeys_NameTheSubscriptionDoesNotList_IsNotDelivered()
    {
        // Arrange — a key of businessId and signActionId, and a one-variable key with the same value
        await Deploy("names-composite", "businessId, signActionId");
        await Deploy("names-single", "signActionId");
        var composite = await Start("names-composite", "ORDER-N", signActionId: "sign-8");
        var single = await Start("names-single", "ORDER-N", signActionId: "sign-8");
        await AssertWaiting(composite);
        await AssertWaiting(single);

        // Act — the right value under another name, with the right business id
        var result = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: "ORDER-N", correlationKeys: Keys(("otherName", "sign-8")));

        // Assert — names are part of every value CorrelationKeys can match (#1238)
        Assert.IsFalse(result.Delivered);
        await AssertWaiting(composite);
        await AssertWaiting(single);
    }

    [TestMethod]
    public async Task CompositeKey_IsoDateTimeVariable_CorrelatesByTheTextTheSenderStartedWith()
    {
        // Arrange — the REST intake stores an ISO 8601 date-time string as a DateTime (#1038)
        await Deploy("composite-date", "businessId, signActionId");
        var a = await CommandService.StartWorkflow("composite-date",
            RestVariables("""{ "signActionId": "2026-12-18T10:00:00Z" }"""), "ORDER-D");
        await AssertWaiting(a);

        // Act — the sender passes the string it started the instance with
        var result = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: "ORDER-D", correlationKeys: Keys(("signActionId", "2026-12-18T10:00:00Z")));

        // Assert
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task SingleKey_IsoDateTimeVariableWithOffset_CorrelatesByTheSameInstant()
    {
        // Arrange — the offset is not kept when the variable is stored
        await Deploy("single-date", "signActionId");
        var a = await CommandService.StartWorkflow("single-date",
            RestVariables("""{ "signActionId": "2026-12-18T10:00:00+05:00" }"""), businessId: null);
        await AssertWaiting(a);

        // Act
        var otherInstant = await CommandService.SendMessage(MessageName, "2026-12-18T10:00:00Z", new ExpandoObject());
        var sameText = await CommandService.SendMessage(MessageName, "2026-12-18T10:00:00+05:00", new ExpandoObject());

        // Assert
        Assert.IsFalse(otherInstant.Delivered, "another instant does not match");
        Assert.IsTrue(sameText.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task SingleKey_IsoDateTimeKeptAsString_CorrelatesLikeTheStoredDate()
    {
        // Arrange — a script or a worker can leave the same text in a string variable
        await Deploy("single-date-text", "signActionId");
        var a = await Start("single-date-text", businessId: null, signActionId: "2026-12-18T10:00:00.000Z");
        await AssertWaiting(a);

        // Act
        var result = await CommandService.SendMessage(MessageName, "2026-12-18T10:00:00Z", new ExpandoObject());

        // Assert — the sender cannot tell which of the two the variable is
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue((await QueryService.GetStateSnapshot(a))!.IsCompleted);
    }

    [TestMethod]
    public async Task BusinessIdOnlyKey_BusinessIdShapedLikeADateTime_IsReachedByEveryFormOfSend()
    {
        // Arrange — a sender may pass the business id as CorrelationKey too, which is how the admin
        // UI's Send addresses a single-value subscription
        const string businessId = "2026-12-18T10:00:00+05:00";
        await Deploy("biz-only-date", "businessId");
        await Deploy("biz-composite-date", "businessId, signActionId");
        var byKey = await Start("biz-only-date", businessId);
        await AssertWaiting(byKey);

        // Act
        var asCorrelationKey = await CommandService.SendMessage(MessageName, businessId, new ExpandoObject());
        var byBusinessId = await Start("biz-only-date", businessId);
        var asBusinessId = await CommandService.SendMessage(MessageName, null, new ExpandoObject(), businessId: businessId);
        var composite = await Start("biz-composite-date", businessId, signActionId: "sign-9");
        var asComposite = await CommandService.SendMessage(MessageName, null, new ExpandoObject(),
            businessId: businessId, correlationKeys: Keys(("signActionId", "sign-9")));

        // Assert
        Assert.IsTrue(asCorrelationKey.Delivered, "sent as CorrelationKey");
        Assert.IsTrue((await QueryService.GetStateSnapshot(byKey))!.IsCompleted);
        Assert.IsTrue(asBusinessId.Delivered, "sent as BusinessId");
        Assert.IsTrue((await QueryService.GetStateSnapshot(byBusinessId))!.IsCompleted);
        Assert.IsTrue(asComposite.Delivered, "sent as BusinessId with CorrelationKeys");
        Assert.IsTrue((await QueryService.GetStateSnapshot(composite))!.IsCompleted);
    }

    [TestMethod]
    public async Task SendMessage_InvalidCorrelationKeys_AreRejected()
    {
        // Arrange
        var vars = new ExpandoObject();

        // Act + Assert
        await Assert.ThrowsAsync<ArgumentException>(() => CommandService.SendMessage(
            MessageName, "k", vars, correlationKeys: Keys(("signActionId", "s"))));
        await Assert.ThrowsAsync<ArgumentException>(() => CommandService.SendMessage(
            MessageName, null, vars, correlationKeys: Keys(("businessId", "ORDER-A"), ("signActionId", "s"))));
        await Assert.ThrowsAsync<ArgumentException>(() => CommandService.SendMessage(
            MessageName, null, vars, correlationKeys: new Dictionary<string, string>()));
        await Assert.ThrowsAsync<ArgumentException>(() => CommandService.SendMessage(
            MessageName, null, vars, correlationKeys: Keys(("signActionId", " "), ("tenantRef", "t"))));
        // One entry without a business id: a one-variable key could not check its name
        await Assert.ThrowsAsync<ArgumentException>(() => CommandService.SendMessage(
            MessageName, null, vars, correlationKeys: Keys(("signActionId", "s"))));
    }

    /// <summary>Request variables as <c>VariableConverter</c> hands them to the engine: parsed by Newtonsoft's defaults.</summary>
    private static ExpandoObject RestVariables(string json)
        => Newtonsoft.Json.JsonConvert.DeserializeObject<ExpandoObject>(json)!;

    private static Dictionary<string, string> Keys(params (string Name, string Value)[] keys)
        => keys.ToDictionary(k => k.Name, k => k.Value);

    private Task Deploy(string workflowId, string correlationKey)
    {
        var start = new StartEvent("start");
        var wait = new MessageIntermediateCatchEvent("wait", "msg1");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Activities = [start, wait, end],
            SequenceFlows = [new SequenceFlow("f1", start, wait), new SequenceFlow("f2", wait, end)],
            Messages = [new MessageDefinition("msg1", MessageName, correlationKey)]
        };
        return Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflowId)
            .DeployVersion(workflow, $"<placeholder id='{Guid.NewGuid()}'/>");
    }

    private Task<Guid> Start(string workflowId, string? businessId, string? signActionId = null, string? tenantRef = null)
    {
        dynamic vars = new ExpandoObject();
        if (signActionId is not null) vars.signActionId = signActionId;
        if (tenantRef is not null) vars.tenantRef = tenantRef;
        return CommandService.StartWorkflow(workflowId, (ExpandoObject)vars, businessId);
    }

    private async Task AssertWaiting(Guid instanceId)
    {
        var snapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsFalse(snapshot!.IsCompleted, "the instance still waits");
        Assert.IsTrue(snapshot.ActiveActivities.Any(x => x.ActivityId == "wait"));
    }
}
