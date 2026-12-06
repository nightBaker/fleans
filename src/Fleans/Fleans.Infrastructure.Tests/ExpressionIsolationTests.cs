using System.Diagnostics;
using System.Dynamic;
using Fleans.Application;
using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Expressions;
using Fleans.Infrastructure.Scripts;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleans.Infrastructure.Tests;

/// <summary>
/// Scripts, conditions and mappings run in Fleans.ExpressionHost processes (#1181): a runaway one is
/// killed, one that exhausts memory fails alone, and the silo carries on.
/// </summary>
[TestClass]
public class ExpressionIsolationTests
{
    private ExpressionHostPool _pool = null!;

    [TestInitialize]
    public void Setup() => _pool = Pool(timeout: TimeSpan.FromSeconds(10));

    [TestCleanup]
    public void Cleanup() => _pool.Dispose();

    private static ExpressionHostPool Pool(TimeSpan timeout, int processes = 2, int memoryMb = 64) => new(
        Options.Create(new ExpressionIsolationOptions { Timeout = timeout, Processes = processes, MemoryLimitMegabytes = memoryMb }),
        Options.Create(new WorkflowVariablesOptions()),
        NullLogger<ExpressionHostPool>.Instance);

    private IsolatedScriptExpressionExecutor Scripts(ExpressionHostPool? pool = null) =>
        new(pool ?? _pool, new DynamicExpressoScriptExpressionExecutor());

    private static ExpandoObject Vars()
    {
        dynamic v = new ExpandoObject();
        v.amount = 600L;
        v.name = "order";
        v.items = new List<object?> { "a", "b" };
        dynamic nested = new ExpandoObject();
        nested.total = 1.5;
        v.order = nested;
        return v;
    }

    [TestMethod]
    public async Task Script_RunsInAHostProcess_AndReturnsTheVariables()
    {
        // Arrange
        var scripts = Scripts();

        // Act
        var result = (IDictionary<string, object?>)await scripts.Execute(
            "_context.big = _context.amount > 500; _context.label = _context.name + \"-\" + _context.items.Count; _context.t = _context.order.total * 2",
            Vars(), "csharp");

        // Assert
        Assert.AreEqual(true, result["big"]);
        Assert.AreEqual("order-2", result["label"]);
        Assert.AreEqual(3.0, result["t"]);
        Assert.AreEqual(600L, result["amount"]);
        Assert.IsInstanceOfType<ExpandoObject>(result["order"]);
    }

    [TestMethod]
    public async Task Condition_And_Mapping_RunInAHostProcess()
    {
        // Arrange
        var conditions = new IsolatedConditionExpressionEvaluator(_pool, new DynamicExpressoConditionExpressionEvaluator());
        var mappings = new IsolatedMappingExpressionEvaluator(_pool);

        // Act
        var big = await conditions.Evaluate("_context.amount > 500", Vars());
        var small = await conditions.Evaluate("_context.amount <= 500", Vars());
        var mapped = mappings.Evaluate("=amount * 2 + order.total", Vars());
        var path = mappings.Evaluate("=order.total", Vars());

        // Assert
        Assert.IsTrue(big);
        Assert.IsFalse(small);
        Assert.AreEqual(1201.5, mapped);
        Assert.AreEqual(1.5, path);
    }

    [TestMethod]
    public async Task Script_Failure_KeepsItsExceptionTypeAndMessage()
    {
        // Arrange
        var scripts = Scripts();

        // Act
        var divide = await Assert.ThrowsAsync<DivideByZeroException>(
            () => scripts.Execute("_context.q = 100 / (_context.amount - 600)", Vars(), "csharp"));
        var missing = await Assert.ThrowsAsync<RuntimeBinderException>(
            () => scripts.Execute("_context.q = _context.nothing.Length", Vars(), "csharp"));

        // Assert
        Assert.AreEqual(new DivideByZeroException().Message, divide.Message);
        Assert.Contains("nothing", missing.Message);
    }

    [TestMethod]
    public async Task Script_RunningPastTheTimeout_IsKilled_AndTheNextOneRuns()
    {
        // Arrange
        using var pool = Pool(timeout: TimeSpan.FromSeconds(1), processes: 1);
        var scripts = Scripts(pool);
        await scripts.Execute("_context.warm = 1", Vars(), "csharp"); // process started, code jitted
        var watch = Stopwatch.StartNew();

        // Act
        var ex = await ThrowsWithMessage<TimeoutException>(
            () => scripts.Execute("_context.n = Enumerable.Repeat(1L, int.MaxValue).Sum()", Vars(), "csharp"));
        var stopped = watch.Elapsed;
        var next = (IDictionary<string, object?>)await scripts.Execute("_context.after = 2", Vars(), "csharp");

        // Assert
        Assert.Contains("Fleans:Expressions:Timeout", ex.Message);
        Assert.IsLessThan(TimeSpan.FromSeconds(5), stopped);
        Assert.AreEqual(2L, Convert.ToInt64(next["after"]));
    }

    private static async Task<T> ThrowsWithMessage<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T expected) { return expected; }
        catch (Exception other) { Assert.Fail($"{typeof(T).Name} expected, got {other.GetType().Name}: {other.Message}"); }
        Assert.Fail($"{typeof(T).Name} expected, nothing thrown");
        return null!;
    }

    [TestMethod]
    [DataRow("_context.s = new string('a', 400000000)", DisplayName = "One big allocation")]
    [DataRow("_context.s = string.Concat(Enumerable.Repeat(\"abcdefgh\", 100000000))", DisplayName = "Growth inside one call")]
    public async Task Script_ExhaustingTheHeapLimit_FailsAlone_AndTheNextOneRuns(string script)
    {
        // Arrange
        using var pool = Pool(timeout: TimeSpan.FromSeconds(20), processes: 1, memoryMb: 64);
        var scripts = Scripts(pool);

        // Act
        var ex = await Assert.ThrowsAsync<ExpressionEvaluationException>(() => scripts.Execute(script, Vars(), "csharp"));
        var next = (IDictionary<string, object?>)await scripts.Execute("_context.after = 3", Vars(), "csharp");

        // Assert
        Assert.Contains("memory", ex.Message);
        Assert.AreEqual(3L, Convert.ToInt64(next["after"]));
    }

    [TestMethod]
    public async Task ManyConcurrentEvaluations_ShareTheProcesses()
    {
        // Arrange
        var scripts = Scripts();
        var conditions = new IsolatedConditionExpressionEvaluator(_pool, new DynamicExpressoConditionExpressionEvaluator());

        // Act
        var runs = Enumerable.Range(0, 200).Select(async i =>
        {
            dynamic v = new ExpandoObject();
            v.i = (long)i;
            var r = (IDictionary<string, object?>)await scripts.Execute("_context.j = _context.i + 1", v, "csharp");
            var even = await conditions.Evaluate("_context.i % 2 == 0", v);
            return (Convert.ToInt64(r["j"]), even);
        });
        var results = await Task.WhenAll(runs);

        // Assert
        for (var i = 0; i < results.Length; i++)
        {
            Assert.AreEqual(i + 1L, results[i].Item1);
            Assert.AreEqual(i % 2 == 0, results[i].even);
        }
    }

    [TestMethod]
    public async Task Sandbox_StillRefusesReflection_InTheHostProcess()
    {
        // Arrange
        var scripts = Scripts();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scripts.Execute("_context.t = _context.GetType()", Vars(), "csharp"));
        Assert.Contains("Reflection is not allowed", ex.Message);
    }
}
