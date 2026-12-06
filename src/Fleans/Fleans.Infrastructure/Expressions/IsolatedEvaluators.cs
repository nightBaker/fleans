using System.Dynamic;
using Fleans.Application.Conditions;
using Fleans.Application.Scripts;
using Fleans.Domain;
using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Scripts;

namespace Fleans.Infrastructure.Expressions;

// Evaluation goes to an ExpressionHostPool process (#1181). Compile stays in-process: deployment
// only parses and checks the expression (ExpressionSandbox), which runs none of its code.

public sealed class IsolatedScriptExpressionExecutor(
    ExpressionHostPool pool, DynamicExpressoScriptExpressionExecutor compiler) : IScriptExpressionExecutor
{
    public async Task<ExpandoObject> Execute(string script, ExpandoObject variables, string scriptFormat)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            compiler.Compile(script, scriptFormat); // the format check
            return variables;
        }

        return await pool.Evaluate(ExpressionHostProtocol.Script, script, scriptFormat, variables,
            ExpressionHostProtocol.ReadVariables).ConfigureAwait(false) ?? new ExpandoObject();
    }

    public void Compile(string script, string scriptFormat) => compiler.Compile(script, scriptFormat);
}

public sealed class IsolatedConditionExpressionEvaluator(
    ExpressionHostPool pool, DynamicExpressoConditionExpressionEvaluator compiler) : IConditionExpressionEvaluator
{
    public async Task<bool> Evaluate(string expression, ExpandoObject variables)
    {
        return await pool.Evaluate(ExpressionHostProtocol.Condition, expression, null, variables,
            reader => reader.Value is bool value
                ? value
                : throw new InvalidCastException($"The condition '{expression}' did not yield a boolean.")).ConfigureAwait(false);
    }

    public void Compile(string expression) => compiler.Compile(expression);
}

/// <summary>
/// A literal, an integer or a plain path is answered in-process: it runs no code. A compiled
/// expression goes to the pool. <see cref="IMappingExpressionEvaluator"/> is synchronous (the
/// domain applies mappings inside a transition), so this blocks for the evaluation, at most for
/// <see cref="ExpressionIsolationOptions.Timeout"/> once a process takes it; the pool completes it on its own thread.
/// </summary>
public sealed class IsolatedMappingExpressionEvaluator(ExpressionHostPool pool) : IMappingExpressionEvaluator
{
    public object? Evaluate(string source, ExpandoObject variables)
    {
        if (DynamicExpressoMappingExpressionEvaluator.TryEvaluateWithoutCompiling(source, variables, out var value))
            return value;

        return pool.Evaluate(ExpressionHostProtocol.Mapping, source, null, variables, ExpressionHostProtocol.ReadValue)
            .GetAwaiter().GetResult();
    }
}
