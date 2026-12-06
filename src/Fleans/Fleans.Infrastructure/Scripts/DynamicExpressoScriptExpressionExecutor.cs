using System.Collections.Concurrent;
using System.Dynamic;
using DynamicExpresso;
using Fleans.Application;
using Fleans.Application.Scripts;
using Microsoft.Extensions.Options;

namespace Fleans.Infrastructure.Scripts;

public class DynamicExpressoScriptExpressionExecutor : IScriptExpressionExecutor
{
    private readonly TimeSpan _scriptTimeout;

    // Text a script's variables may hold between statements (#1181): a few times what the
    // instance accepts as a result (Fleans:Variables:MaxSizeBytes), so only runaway growth trips it.
    private readonly long _maxVariableChars;

    // A timed-out script keeps its thread (see Execute). Each run holds a slot until its thread
    // really ends, so runaway scripts fail new ones instead of starving the thread pool (#1181).
    private readonly SemaphoreSlim _slots = new(Math.Max(16, Environment.ProcessorCount * 4));

    // Compiled statements, keyed by statement text — like the condition evaluator's cache.
    // A Lambda is immutable and thread-safe, so concurrent executions share it; the variables
    // are passed per call as the "_context" parameter. Unbounded: statements come from
    // deployed process definitions, not from per-instance data.
    private readonly ConcurrentDictionary<string, Lambda> _statementCache = new();

    private static readonly HashSet<string> SupportedFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "csharp", "c#", ""
    };

    public DynamicExpressoScriptExpressionExecutor()
        : this(TimeSpan.FromSeconds(10))
    {
    }

    public DynamicExpressoScriptExpressionExecutor(IOptions<WorkflowVariablesOptions> variables)
        : this(TimeSpan.FromSeconds(10), variables.Value.MaxSizeBytes)
    {
    }

    public DynamicExpressoScriptExpressionExecutor(TimeSpan scriptTimeout, int maxVariablesSizeBytes = 1024 * 1024)
    {
        _scriptTimeout = scriptTimeout;
        _maxVariableChars = 4L * maxVariablesSizeBytes;
    }

    public async Task<ExpandoObject> Execute(string script, ExpandoObject variables, string scriptFormat)
    {
        EnsureSupported(scriptFormat);

        if (string.IsNullOrWhiteSpace(script))
            return variables;

        // Note: Task.Run + WaitAsync provides a timeout for the caller, but the thread pool
        // thread continues running if the script hangs (DynamicExpresso.Eval is synchronous
        // and does not support cancellation). This executor runs in-process only with
        // Fleans:Expressions:Isolation=None; by default scripts run in Fleans.ExpressionHost
        // processes, which are killed on timeout (#1181). ExpressionSandbox bounds what a
        // statement can reach and how far the variables can grow; _slots bounds the threads.
        // A busy silo queues scripts; it never fails one for having waited.
        await _slots.WaitAsync();

        var task = Task.Run(() =>
        {
            try
            {
                foreach (var statement in SplitStatements(script))
                {
                    _statementCache.GetOrAdd(statement, CompileStatement).Invoke(variables);
                    ExpressionSandbox.EnsurePlainValues(variables, _maxVariableChars);
                }
            }
            finally
            {
                _slots.Release();
            }
        });

        await task.WaitAsync(_scriptTimeout);

        return variables;
    }

    /// <summary>
    /// Runs the script on the calling thread, with no timeout or thread limit: for the
    /// <c>Fleans.ExpressionHost</c> process, which the silo kills when a script runs too long.
    /// </summary>
    internal ExpandoObject ExecuteInline(string script, ExpandoObject variables, string scriptFormat)
    {
        EnsureSupported(scriptFormat);
        foreach (var statement in SplitStatements(script))
        {
            _statementCache.GetOrAdd(statement, CompileStatement).Invoke(variables);
            ExpressionSandbox.EnsurePlainValues(variables, _maxVariableChars);
        }
        return variables;
    }

    public void Compile(string script, string scriptFormat)
    {
        EnsureSupported(scriptFormat);

        if (string.IsNullOrWhiteSpace(script))
            return;

        foreach (var statement in SplitStatements(script))
            _statementCache.GetOrAdd(statement, CompileStatement);
    }

    internal int CachedStatementCount => _statementCache.Count;

    private static void EnsureSupported(string scriptFormat)
    {
        if (!SupportedFormats.Contains(scriptFormat))
            throw new NotSupportedException($"Script format '{scriptFormat}' is not supported. Supported formats: csharp.");
    }

    private static Lambda CompileStatement(string statement)
    {
        var interpreter = new Interpreter();
        interpreter.Reference(typeof(List<>));
        return ExpressionSandbox.Parse(interpreter, statement, new Parameter("_context", typeof(ExpandoObject)));
    }

    internal static IEnumerable<string> SplitStatements(string script)
    {
        var current = 0;
        var start = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;

        while (current < script.Length)
        {
            var c = script[current];

            if (c == '\\' && (inSingleQuote || inDoubleQuote) && current + 1 < script.Length)
            {
                current += 2; // skip escape sequence (e.g. \", \\, \')
                continue;
            }

            if (c == '\'' && !inDoubleQuote)
                inSingleQuote = !inSingleQuote;
            else if (c == '"' && !inSingleQuote)
                inDoubleQuote = !inDoubleQuote;
            else if (c == ';' && !inSingleQuote && !inDoubleQuote)
            {
                var statement = script[start..current].Trim();
                if (statement.Length > 0)
                    yield return statement;
                start = current + 1;
            }

            current++;
        }

        var last = script[start..].Trim();
        if (last.Length > 0)
            yield return last;
    }
}
