using System.Collections.Concurrent;
using Fleans.Application.Grains;

namespace Fleans.Application.Tests;

/// <summary>
/// Fails the next message deliveries to chosen workflow instances <em>after</em> the instance
/// applied them, as a lost reply or a failure late in the call would (#1155), and counts the
/// delivery calls each instance received. Registered on the <see cref="WorkflowTestBase"/> silo.
/// </summary>
public sealed class MessageDeliveryFaults : IIncomingGrainCallFilter
{
    private static readonly ConcurrentDictionary<Guid, (int Count, Func<Exception> Error)> Faults = new();
    private static readonly ConcurrentDictionary<Guid, (Func<Task> During, Func<Exception> Error)> FaultsBeforeApply = new();
    private static readonly ConcurrentDictionary<Guid, int> Calls = new();

    /// <summary>How many delivery calls reached the instance.</summary>
    public static int CallsTo(Guid instanceId) => Calls.GetValueOrDefault(instanceId);

    /// <summary>Fails the next <paramref name="count"/> deliveries to the instance, after applying them, with <paramref name="error"/>.</summary>
    public static void FailNextDeliveriesAfterApply(Guid instanceId, int count, Func<Exception> error) =>
        Faults[instanceId] = (count, error);

    /// <summary>
    /// Fails the next delivery to the instance <em>before</em> it applies it, running
    /// <paramref name="during"/> first (something that happens while the delivery is in flight).
    /// </summary>
    public static void FailNextDeliveryBeforeApply(Guid instanceId, Func<Task> during, Func<Exception> error) =>
        FaultsBeforeApply[instanceId] = (during, error);

    public async Task Invoke(IIncomingGrainCallContext context)
    {
        if (context.InterfaceMethod?.Name != nameof(IWorkflowInstanceGrain.HandleMessageDelivery)
            || !context.TargetId.TryGetGuidKey(out var instanceId, out _))
        {
            await context.Invoke();
            return;
        }

        Calls.AddOrUpdate(instanceId, 1, (_, n) => n + 1);
        if (FaultsBeforeApply.TryRemove(instanceId, out var before))
        {
            await before.During();
            throw before.Error();
        }

        await context.Invoke();

        if (TryTakeFault(instanceId, out var error))
            throw error;
    }

    private static bool TryTakeFault(Guid instanceId, out Exception error)
    {
        while (Faults.TryGetValue(instanceId, out var fault))
        {
            var taken = fault.Count > 1
                ? Faults.TryUpdate(instanceId, (fault.Count - 1, fault.Error), fault)
                : Faults.TryRemove(KeyValuePair.Create(instanceId, fault));
            if (taken)
            {
                error = fault.Error();
                return true;
            }
        }

        error = null!;
        return false;
    }
}
