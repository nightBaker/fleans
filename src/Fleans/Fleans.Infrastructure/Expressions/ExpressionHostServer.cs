using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Scripts;

namespace Fleans.Infrastructure.Expressions;

/// <summary>
/// The loop of a <c>Fleans.ExpressionHost</c> process: reads requests from the silo, evaluates them
/// one at a time with the in-process evaluators, answers each. It stops when the silo closes the
/// pipe, and after running out of memory, so a damaged heap is never reused.
/// </summary>
public static class ExpressionHostServer
{
    public static void Run(Stream input, Stream output, int maxVariablesBytes)
    {
        // No timeout of its own: the silo kills this process when an evaluation runs too long.
        var scripts = new DynamicExpressoScriptExpressionExecutor(System.Threading.Timeout.InfiniteTimeSpan, maxVariablesBytes);
        var conditions = new DynamicExpressoConditionExpressionEvaluator();
        var mappings = new DynamicExpressoMappingExpressionEvaluator();

        while (ExpressionHostProtocol.Read(input) is { } body)
        {
            byte[] response;
            var recycle = false;
            try
            {
                var request = ExpressionHostProtocol.ReadRequest(body);
                var expression = request.Expression;
                var variables = request.Variables;
                object? result = request.Kind switch
                {
                    ExpressionHostProtocol.Script => scripts.ExecuteInline(expression, variables, request.Format ?? ""),
                    ExpressionHostProtocol.Condition => conditions.Evaluate(expression, variables).GetAwaiter().GetResult(),
                    ExpressionHostProtocol.Mapping => mappings.Evaluate(expression, variables),
                    _ => throw new NotSupportedException($"Unknown expression kind '{request.Kind}'."),
                };
                response = ExpressionHostProtocol.Success(result);
            }
            catch (Exception ex)
            {
                var error = ex is AggregateException { InnerException: { } inner } ? inner : ex;
                recycle = error is OutOfMemoryException or InsufficientExecutionStackException;
                response = ExpressionHostProtocol.Failure(
                    error.GetType().FullName,
                    error is OutOfMemoryException
                        ? "The expression ran out of memory (Fleans:Expressions:MemoryLimitMegabytes)."
                        : error.Message,
                    recycle);
            }

            ExpressionHostProtocol.Write(output, response);
            if (recycle)
                return;
        }
    }
}
