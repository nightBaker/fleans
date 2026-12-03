using System.Collections.Concurrent;
using Fleans.Application.Grains;

namespace Fleans.Application.Tests;

public sealed class MessageDeliveryReplyFaults : IIncomingGrainCallFilter
{
    private static readonly ConcurrentDictionary<Guid, int> Remaining = new();

    public static void LoseReplies(Guid instanceId, int count)
    {
        if (count > 0)
            Remaining[instanceId] = count;
    }

    public async Task Invoke(IIncomingGrainCallContext context)
    {
        await context.Invoke();

        if (context.InterfaceMethod?.Name != nameof(IWorkflowInstanceGrain.HandleMessageDelivery)
            || !context.TargetId.TryGetGuidKey(out var instanceId, out _)
            || !Remaining.TryGetValue(instanceId, out var remaining))
            return;

        if (remaining == 1)
            Remaining.TryRemove(instanceId, out _);
        else
            Remaining[instanceId] = remaining - 1;
        throw new TimeoutException("Injected failure after applying the message delivery");
    }
}
