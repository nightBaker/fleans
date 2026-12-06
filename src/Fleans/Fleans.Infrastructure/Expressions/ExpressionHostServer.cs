using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Scripts;
using Newtonsoft.Json.Linq;

namespace Fleans.Infrastructure.Expressions;

/// <summary>
/// The loop of a <c>Fleans.ExpressionHost</c> process: reads requests from the silo, evaluates them
/// one at a time with the in-process evaluators, answers each. It stops when the silo closes the
/// pipe, and after running out of memory, so a damaged heap is never reused.
/// </summary>
public static class ExpressionHostServer
{
    public static async Task RunAsync(Stream input, Stream output, int maxVariablesBytes)
    {
        // No timeout of its own: the silo kills this process when an evaluation runs too long.
        var scripts = new DynamicExpressoScriptExpressionExecutor(System.Threading.Timeout.InfiniteTimeSpan, maxVariablesBytes);
        var conditions = new DynamicExpressoConditionExpressionEvaluator();
        var mappings = new DynamicExpressoMappingExpressionEvaluator();

        while (await ExpressionHostProtocol.ReadAsync(input) is { } request)
        {
            JObject response;
            var recycle = false;
            try
            {
                var kind = (string?)request["kind"];
                var expression = (string?)request["expression"] ?? "";
                var variables = ExpressionHostProtocol.ToVariables(request["variables"]);
                JToken result = kind switch
                {
                    ExpressionHostProtocol.Script => JObject.FromObject(
                        await scripts.Execute(expression, variables, (string?)request["format"] ?? "")),
                    ExpressionHostProtocol.Condition => new JValue(await conditions.Evaluate(expression, variables)),
                    ExpressionHostProtocol.Mapping => ExpressionHostProtocol.FromValue(mappings.Evaluate(expression, variables)),
                    _ => throw new NotSupportedException($"Unknown expression kind '{kind}'."),
                };
                response = new JObject { ["ok"] = true, ["result"] = result };
            }
            catch (Exception ex)
            {
                var error = ex is AggregateException { InnerException: { } inner } ? inner : ex;
                recycle = error is OutOfMemoryException or InsufficientExecutionStackException;
                response = new JObject
                {
                    ["ok"] = false,
                    ["type"] = error.GetType().FullName,
                    ["message"] = error is OutOfMemoryException
                        ? "The expression ran out of memory (Fleans:Expressions:MemoryLimitMegabytes)."
                        : error.Message,
                    ["recycle"] = recycle,
                };
            }

            await ExpressionHostProtocol.WriteAsync(output, response);
            if (recycle)
                return;
        }
    }
}
