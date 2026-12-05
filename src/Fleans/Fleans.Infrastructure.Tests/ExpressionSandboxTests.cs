using System.Dynamic;
using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Scripts;

namespace Fleans.Infrastructure.Tests;

/// <summary>
/// Scripts, conditions and mappings cannot reach reflection (#1175), and a script's variables
/// stay plain values of bounded size (#1181).
/// </summary>
[TestClass]
public class ExpressionSandboxTests
{
    private static ExpandoObject Vars()
    {
        dynamic variables = new ExpandoObject();
        variables.x = "hello";
        variables.n = 5L;
        return variables;
    }

    [TestMethod]
    [DataRow("_context.t = _context.GetType()")]
    [DataRow("_context.t = ((object)_context.x).GetType()")]
    [DataRow("_context.t = _context.x.GetType()")]
    [DataRow("_context.t = \"a\".GetType()")]
    [DataRow("_context.t = typeof(string)")]
    [DataRow("_context.t = new List<object>().GetType()")]
    [DataRow("_context.t = _context.x.GetType().Assembly")]
    public async Task Script_ReachingForAType_IsRefused(string script)
    {
        // Arrange
        var executor = new DynamicExpressoScriptExpressionExecutor();
        var variables = Vars();

        // Act
        var error = await Assert.ThrowsAsync<Exception>(() => executor.Execute(script, variables, "csharp"), script);

        // Assert
        Assert.IsFalse(((IDictionary<string, object?>)variables).ContainsKey("t"), error.Message);
    }

    [TestMethod]
    public void Script_ReachingForAType_IsRefusedAtDeploy()
    {
        // Arrange
        var executor = new DynamicExpressoScriptExpressionExecutor();

        // Act & Assert
        Assert.Throws<InvalidOperationException>(
            () => executor.Compile("_context.t = ((object)_context.x).GetType()", "csharp"));
    }

    [TestMethod]
    [DataRow("_context.x.Equals(_context.t = _context.GetType())")]
    [DataRow("((object)_context.x).GetType() != null")]
    [DataRow("typeof(string) != null")]
    public async Task Condition_ReachingForAType_IsRefused(string expression)
    {
        // Arrange
        var evaluator = new DynamicExpressoConditionExpressionEvaluator();

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() => evaluator.Evaluate(expression, Vars()), expression);
        Assert.Throws<Exception>(() => evaluator.Compile(expression), expression);
    }

    [TestMethod]
    [DataRow("=((object)x).GetType()")]
    [DataRow("=_context.GetType()")]
    [DataRow("=x.GetType().Assembly.FullName")]
    public void Mapping_ReachingForAType_IsRefused(string source)
    {
        // Arrange
        var evaluator = new DynamicExpressoMappingExpressionEvaluator();

        // Act & Assert
        Assert.Throws<Exception>(() => evaluator.Evaluate(source, Vars()), source);
    }

    [TestMethod]
    [DataRow("_context.r = Math.Round(_context.d, 1)")]
    [DataRow("_context.r = Math.Abs(_context.n)")]
    [DataRow("_context.r = int.Parse(_context.s)")]
    [DataRow("_context.r = string.IsNullOrEmpty(_context.s)")]
    [DataRow("_context.r = TimeSpan.FromMinutes(_context.n)")]
    [DataRow("_context.r = string.Equals(_context.s, \"7\")")]
    [DataRow("_context.r = DateTime.Parse(\"2024-01-01\").DayOfWeek", DisplayName = "An enum value is plain data")]
    public async Task Script_StaticCallWithAVariableArgument_IsAllowed(string script)
    {
        // Arrange
        var executor = new DynamicExpressoScriptExpressionExecutor();
        var variables = new ExpandoObject();
        var dict = (IDictionary<string, object?>)variables;
        dict["d"] = 1.26;
        dict["n"] = -3;
        dict["s"] = "42";

        // Act
        executor.Compile(script, "csharp");
        var result = await executor.Execute(script, variables, "csharp");

        // Assert
        Assert.IsNotNull(((IDictionary<string, object?>)result)["r"]);
    }

    [TestMethod]
    [DataRow("Math.Abs(_context.n) > 2")]
    [DataRow("Math.Round(_context.d, 1) == 1.3")]
    public async Task Condition_StaticCallWithAVariableArgument_IsAllowed(string expression)
    {
        // Arrange
        var evaluator = new DynamicExpressoConditionExpressionEvaluator();
        var variables = new ExpandoObject();
        ((IDictionary<string, object?>)variables)["d"] = 1.26;
        ((IDictionary<string, object?>)variables)["n"] = -3;

        // Act
        evaluator.Compile(expression);
        var result = await evaluator.Evaluate(expression, variables);

        // Assert
        Assert.IsTrue(result);
    }

    [TestMethod]
    [DataRow("_context.t = Convert.ChangeType(_context.x, typeof(string))")]
    [DataRow("_context.t = Math.Abs(_context.x).GetType()")]
    [DataRow("_context.t = typeof(Math).GetMethod(_context.x)")]
    [DataRow("_context.t = typeof(string).GetMethods(_context.x)")]
    [DataRow("_context.t = string.Equals(_context.x, _context.y).GetType()")]
    
    public async Task Script_ReflectionNextToALateBoundStaticCall_IsStillRefused(string script)
    {
        // Arrange
        var executor = new DynamicExpressoScriptExpressionExecutor();

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() => executor.Execute(script, Vars(), "csharp"), script);
    }

    [TestMethod]
    public async Task Script_PlainValues_AreAccepted()
    {
        // Arrange
        var executor = new DynamicExpressoScriptExpressionExecutor();
        var variables = Vars();
        const string script =
            "_context.items = new List<object>(); _context.count = _context.items.Count; " +
            "_context.parts = \"a,b\".Split(','); _context.id = Guid.NewGuid(); " +
            "_context.at = DateTime.UtcNow; _context.rest = Enumerable.Range(1, 3).Skip(1); " +
            "_context.code = _context.x.GetTypeCode().ToString()";

        // Act
        var result = (IDictionary<string, object?>)await executor.Execute(script, variables, "csharp");

        // Assert
        Assert.AreEqual(0, result["count"]);
        Assert.AreEqual("String", result["code"]);
    }

    [TestMethod]
    public async Task Script_GrowingAVariablePastTheLimit_IsStopped()
    {
        // Arrange — 1 KiB limit: the text may reach 4 × that between statements
        var executor = new DynamicExpressoScriptExpressionExecutor(TimeSpan.FromSeconds(10), maxVariablesSizeBytes: 1024);
        dynamic variables = new ExpandoObject();
        variables.s = new string('a', 1024);
        var script = string.Join("; ", Enumerable.Repeat("_context.s = _context.s + _context.s", 30));

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.Execute(script, variables, "csharp"));

        // Assert — stopped at the first statement past the limit, not after 30 doublings
        Assert.IsTrue(((string)variables.s).Length <= 16 * 1024);
    }
}
