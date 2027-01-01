using Fleans.Application.Effects;
using Fleans.Application.Grains;
using Fleans.Domain.Effects;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;

namespace Fleans.Application.Tests.Effects;

[TestClass]
public class MessageEffectHandlerTests
{
    [TestMethod]
    public async Task HandleAsync_SubscribeMessage_RegistersSubscription()
    {
        // Arrange
        var context = Substitute.For<IEffectContext>();
        var grainFactory = Substitute.For<IGrainFactory>();
        var corrGrain = Substitute.For<IMessageCorrelationGrain>();

        var workflowInstanceId = Guid.NewGuid();
        var hostActivityInstanceId = Guid.NewGuid();
        var activityId = "catchMessage1";
        var messageName = "OrderReceived";
        var correlationKey = "order-123";

        var grainKey = MessageCorrelationKey.Build(messageName, correlationKey);
        grainFactory.GetGrain<IMessageCorrelationGrain>(grainKey, null)
            .Returns(corrGrain);
        context.GrainFactory.Returns(grainFactory);

        var handler = new MessageEffectHandler(Substitute.For<ILogger<MessageEffectHandler>>());
        var effect = new SubscribeMessageEffect(messageName, correlationKey, workflowInstanceId, activityId, hostActivityInstanceId, "orders");

        // Act
        await handler.HandleAsync(effect, context);

        // Assert
        await context.Received(1).PersistStateAsync();
        await corrGrain.Received(1).Subscribe(workflowInstanceId, activityId, hostActivityInstanceId, "orders");
    }

    [TestMethod]
    public async Task HandleAsync_SubscribeMessageFails_CallsProcessFailureEffects()
    {
        // Arrange
        var context = Substitute.For<IEffectContext>();
        var grainFactory = Substitute.For<IGrainFactory>();
        var corrGrain = Substitute.For<IMessageCorrelationGrain>();

        var workflowInstanceId = Guid.NewGuid();
        var hostActivityInstanceId = Guid.NewGuid();
        var activityId = "catchMessage1";
        var messageName = "OrderReceived";
        var correlationKey = "order-123";

        var grainKey = MessageCorrelationKey.Build(messageName, correlationKey);
        grainFactory.GetGrain<IMessageCorrelationGrain>(grainKey, null)
            .Returns(corrGrain);
        corrGrain.When(g => g.Subscribe(workflowInstanceId, activityId, hostActivityInstanceId, "orders"))
            .Do(_ => throw new Exception("connection failed"));
        context.GrainFactory.Returns(grainFactory);

        var handler = new MessageEffectHandler(Substitute.For<ILogger<MessageEffectHandler>>());
        var effect = new SubscribeMessageEffect(messageName, correlationKey, workflowInstanceId, activityId, hostActivityInstanceId, "orders");

        // Act
        await handler.HandleAsync(effect, context);

        // Assert
        await context.Received(1).ProcessFailureEffects(
            activityId, hostActivityInstanceId, Arg.Is<Exception>(e => e.Message == "connection failed"));
    }

    [TestMethod]
    public async Task HandleAsync_UnsubscribeMessage_CallsUnsubscribeForTheSubscriber()
    {
        // Arrange
        var context = Substitute.For<IEffectContext>();
        var grainFactory = Substitute.For<IGrainFactory>();
        var corrGrain = Substitute.For<IMessageCorrelationGrain>();

        var messageName = "OrderReceived";
        var correlationKey = "order-123";

        var grainKey = MessageCorrelationKey.Build(messageName, correlationKey);
        grainFactory.GetGrain<IMessageCorrelationGrain>(grainKey, null)
            .Returns(corrGrain);
        context.GrainFactory.Returns(grainFactory);

        var handler = new MessageEffectHandler(Substitute.For<ILogger<MessageEffectHandler>>());
        var (instanceId, hostId) = (Guid.NewGuid(), Guid.NewGuid());
        var effect = new UnsubscribeMessageEffect(messageName, correlationKey, instanceId, hostId);

        // Act
        await handler.HandleAsync(effect, context);

        // Assert
        await corrGrain.Received(1).Unsubscribe(instanceId, hostId);
    }

    [TestMethod]
    public async Task HandleAsync_UnsubscribeMessageFails_DoesNotCallProcessFailureEffects()
    {
        // #425: cleanup-path failures are log-only, not workflow-failing.
        var context = Substitute.For<IEffectContext>();
        var grainFactory = Substitute.For<IGrainFactory>();
        var corrGrain = Substitute.For<IMessageCorrelationGrain>();

        var messageName = "OrderReceived";
        var correlationKey = "order-123";

        var grainKey = MessageCorrelationKey.Build(messageName, correlationKey);
        grainFactory.GetGrain<IMessageCorrelationGrain>(grainKey, null)
            .Returns(corrGrain);
        corrGrain.When(g => g.Unsubscribe(Arg.Any<Guid>(), Arg.Any<Guid>()))
            .Do(_ => throw new Exception("connection lost"));
        context.GrainFactory.Returns(grainFactory);

        var handler = new MessageEffectHandler(Substitute.For<ILogger<MessageEffectHandler>>());
        var effect = new UnsubscribeMessageEffect(messageName, correlationKey, Guid.NewGuid(), Guid.NewGuid());

        await handler.HandleAsync(effect, context);

        await context.DidNotReceive().ProcessFailureEffects(
            Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<Exception>());
    }

    [TestMethod]
    public async Task HandleAsync_UnsubscribeMessageWithOverLongKey_IsLogOnly()
    {
        // A key over MessageCorrelationKey.MaxLength makes Build throw; on the cleanup path
        // that must stay log-only rather than escape the handler.
        var context = Substitute.For<IEffectContext>();
        var handler = new MessageEffectHandler(Substitute.For<ILogger<MessageEffectHandler>>());
        var effect = new UnsubscribeMessageEffect(
            "OrderReceived", new string('k', MessageCorrelationKey.MaxLength), Guid.NewGuid(), Guid.NewGuid());

        await handler.HandleAsync(effect, context);

        await context.DidNotReceive().ProcessFailureEffects(
            Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<Exception>());
    }
}
