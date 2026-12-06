using System.Collections;
using System.Diagnostics;
using System.Dynamic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using Fleans.Application;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Fleans.Infrastructure.Expressions;

/// <summary>
/// The <c>Fleans.ExpressionHost</c> processes of this silo (#1181). An expression can't be stopped
/// inside the silo: .NET can't abort a thread, and one allocation can take the whole heap. Here it
/// runs in a child process with a GC heap limit; one that runs past the timeout is killed, one that
/// exhausts its heap fails alone, and the next evaluation gets a fresh process. The children start
/// with an empty environment, so connection strings and tokens of the silo are not theirs to read.
/// </summary>
public sealed partial class ExpressionHostPool : IDisposable
{
    private readonly ExpressionIsolationOptions _options;
    private readonly int _maxVariablesBytes;
    private readonly ILogger<ExpressionHostPool> _logger;

    // One dedicated thread per process takes evaluations from this queue and talks to its process with
    // blocking pipe I/O. A process is free again the moment its answer is read, however busy the silo's
    // thread pool is: an async round trip waited for the pool twice per evaluation, which capped a
    // loaded silo far below what the processes can do (#1181 load test).
    private readonly BlockingCollection<Work> _queue = new();
    private readonly List<HostProcess> _all = [];
    private bool _disposed;

    public ExpressionHostPool(
        IOptions<ExpressionIsolationOptions> options,
        IOptions<WorkflowVariablesOptions> variables,
        ILogger<ExpressionHostPool> logger)
    {
        _options = options.Value;
        if (_options.Processes < 1)
            throw new InvalidOperationException($"{ExpressionIsolationOptions.SectionName}:Processes must be at least 1.");
        if (_options.MemoryLimitMegabytes < 32)
            throw new InvalidOperationException($"{ExpressionIsolationOptions.SectionName}:MemoryLimitMegabytes must be at least 32.");
        if (_options.Timeout <= TimeSpan.Zero)
            throw new InvalidOperationException($"{ExpressionIsolationOptions.SectionName}:Timeout must be positive.");

        _maxVariablesBytes = variables.Value.MaxSizeBytes;
        _logger = logger;
        for (var i = 0; i < _options.Processes; i++)
            new Thread(Serve) { IsBackground = true, Name = $"Fleans expression host {i}" }.Start();
    }

    /// <summary>
    /// Evaluates in a host process; <paramref name="readResult"/> reads the result from the response.
    /// The task completes on a pool thread, never on the caller's scheduler, so waiting on it
    /// synchronously cannot deadlock.
    /// </summary>
    public Task<T?> Evaluate<T>(string kind, string expression, string? format, ExpandoObject variables,
        Func<JsonReader, T> readResult)
    {
        var work = new Work<T>(kind, ExpressionHostProtocol.Request(kind, expression, format, variables), readResult);
        try
        {
            // A busy silo queues evaluations; the timeout counts from when a process takes one.
            _queue.Add(work);
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(ExpressionHostPool));
        }
        return work.Task;
    }

    private void Serve()
    {
        HostProcess? host = null;
        try
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                if (host is null || host.HasExited)
                {
                    if (host is not null)
                        Forget(host);
                    try
                    {
                        host = Start();
                    }
                    catch (Exception ex)
                    {
                        host = null;
                        work.Fail(ex);
                        continue;
                    }
                }

                if (!Run(host, work))
                {
                    Kill(host);
                    host = null;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // the pool was disposed
        }
    }

    /// <summary>One evaluation on <paramref name="host"/>; false when the process must be replaced.</summary>
    private bool Run(HostProcess host, Work work)
    {
        var timedOut = 0;
        byte[] body;
        using (new Timer(_ =>
               {
                   if (Interlocked.Exchange(ref timedOut, 1) == 0)
                       host.Terminate();
               }, null, _options.Timeout, System.Threading.Timeout.InfiniteTimeSpan))
        {
            try
            {
                body = host.Call(work.Request);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException
                                           or InvalidOperationException)
            {
                if (Interlocked.Exchange(ref timedOut, 1) == 1)
                {
                    LogKilledAfterTimeout(work.Kind, _options.Timeout);
                    work.Fail(new TimeoutException(
                        $"The {work.Kind} did not finish within {_options.Timeout.TotalSeconds:0.###} s ({ExpressionIsolationOptions.SectionName}:Timeout); it was stopped."));
                    return false;
                }

                var exit = host.ExitCode;
                LogHostEnded(ex, work.Kind, exit);
                work.Fail(new ExpressionEvaluationException(
                    $"The {work.Kind} stopped its evaluation process (exit code {exit?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}): it ran out of memory or stack."));
                return false;
            }
        }

        // Claim the timer's flag: if it fired just as the answer arrived, the process is gone.
        var alive = Interlocked.Exchange(ref timedOut, 1) == 0;
        var keep = work.Complete(body);
        if (!keep)
            LogRecycled(work.Kind);
        return keep && alive;
    }

    private abstract class Work(string kind, byte[] request)
    {
        public string Kind { get; } = kind;
        public byte[] Request { get; } = request;

        /// <summary>Completes the caller's task from the response; false when the process must be replaced.</summary>
        public abstract bool Complete(byte[] body);

        public abstract void Fail(Exception ex);
    }

    private sealed class Work<T>(string kind, byte[] request, Func<JsonReader, T> readResult) : Work(kind, request)
    {
        private readonly TaskCompletionSource<T?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T?> Task => _completion.Task;

        public override bool Complete(byte[] body)
        {
            ExpressionHostProtocol.HostResponse<T> response;
            try
            {
                response = ExpressionHostProtocol.ReadResponse(body, readResult);
            }
            catch (Exception ex)
            {
                _completion.SetException(ex); // the answer was not the expected kind of value
                return true;
            }

            if (response.Ok)
            {
                _completion.SetResult(response.Result);
                return true;
            }

            _completion.SetException(Rebuild(response.Type, response.Message ?? "The expression failed."));
            return !response.Recycle;
        }

        public override void Fail(Exception ex) => _completion.TrySetException(ex);
    }

    private static Exception Rebuild(string? type, string message) => type switch
    {
        "System.DivideByZeroException" => new DivideByZeroException(message),
        "System.OverflowException" => new OverflowException(message),
        "System.FormatException" => new FormatException(message),
        "System.InvalidCastException" => new InvalidCastException(message),
        "System.NullReferenceException" => new NullReferenceException(message),
        "System.ArgumentException" => new ArgumentException(message),
        "System.ArgumentNullException" => new ArgumentNullException(null, message),
        "System.ArgumentOutOfRangeException" => new ArgumentOutOfRangeException(null, message),
        "System.IndexOutOfRangeException" => new IndexOutOfRangeException(message),
        "System.Collections.Generic.KeyNotFoundException" => new KeyNotFoundException(message),
        "System.InvalidOperationException" => new InvalidOperationException(message),
        "System.NotSupportedException" => new NotSupportedException(message),
        "System.TimeoutException" => new TimeoutException(message),
        "Microsoft.CSharp.RuntimeBinder.RuntimeBinderException" => new RuntimeBinderException(message),
        _ => new ExpressionEvaluationException(message),
    };

    private HostProcess Start()
    {
        var hostPath = _options.HostPath ?? Path.Combine(AppContext.BaseDirectory, "Fleans.ExpressionHost.dll");
        if (!File.Exists(hostPath))
            throw new InvalidOperationException(
                $"Fleans.ExpressionHost.dll was not found at '{hostPath}'. Reference the Fleans.ExpressionHost project from the host, " +
                $"set {ExpressionIsolationOptions.SectionName}:HostPath, or set {ExpressionIsolationOptions.SectionName}:Isolation=None.");

        var start = new ProcessStartInfo(Muxer())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(hostPath);
        start.ArgumentList.Add(_maxVariablesBytes.ToString(CultureInfo.InvariantCulture));

        // An empty environment, then only what the runtime and culture-sensitive formatting need.
        var inherited = Environment.GetEnvironmentVariables();
        start.Environment.Clear();
        foreach (DictionaryEntry e in inherited)
        {
            var name = (string)e.Key;
            if (IsInherited(name))
                start.Environment[name] = (string?)e.Value;
        }
        start.Environment["DOTNET_GCHeapHardLimit"] = ((long)_options.MemoryLimitMegabytes * 1024 * 1024).ToString("X", CultureInfo.InvariantCulture);
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_GCgen0size"] = "0x1000000"; // 16 MiB: a small child heap
        start.Environment["DOTNET_EnableDiagnostics"] = "0";  // no diagnostics socket in /tmp
        start.Environment["DOTNET_NOLOGO"] = "1";

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("The expression host process did not start.");
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                LogHostError(e.Data);
        };
        process.BeginErrorReadLine();

        var host = new HostProcess(process);
        lock (_all)
        {
            if (_disposed)
            {
                host.Kill();
                throw new ObjectDisposedException(nameof(ExpressionHostPool));
            }
            _all.Add(host);
        }
        LogStarted(process.Id);
        return host;
    }

    private static bool IsInherited(string name) =>
        name is "TZ" or "LANG" or "LANGUAGE" or "DOTNET_ROOT" or "SystemRoot" or "windir" or "TEMP" or "TMP"
        || name.StartsWith("LC_", StringComparison.Ordinal)
        || name.StartsWith("DOTNET_SYSTEM_GLOBALIZATION_", StringComparison.Ordinal);

    // The dotnet muxer of the running runtime: `dotnet exec` runs the host on it.
    private static string Muxer()
    {
        var name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet";
        if (Path.GetFileName(Environment.ProcessPath) == name)
            return Environment.ProcessPath!;

        // <root>/shared/Microsoft.NETCore.App/<version>/
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(Path.Combine(runtimeDir, "..", "..", ".."));
        var muxer = Path.Combine(root, name);
        if (File.Exists(muxer))
            return muxer;

        var fromEnv = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (fromEnv is not null && File.Exists(Path.Combine(fromEnv, name)))
            return Path.Combine(fromEnv, name);

        throw new InvalidOperationException($"The dotnet muxer was not found next to the runtime ({root}); set DOTNET_ROOT.");
    }

    private void Kill(HostProcess host)
    {
        Forget(host);
        host.Kill();
    }

    private void Forget(HostProcess host)
    {
        lock (_all)
            _all.Remove(host);
        host.Dispose();
    }

    public void Dispose()
    {
        lock (_all)
        {
            if (_disposed)
                return;
            _disposed = true;
            _queue.CompleteAdding();
            foreach (var host in _all)
                host.Kill();
            _all.Clear();
        }
        // Evaluations nobody took yet fail rather than hang.
        while (_queue.TryTake(out var work))
            work.Fail(new ObjectDisposedException(nameof(ExpressionHostPool)));
    }

    [LoggerMessage(EventId = 14900, Level = LogLevel.Debug, Message = "Expression host process {ProcessId} started")]
    private partial void LogStarted(int processId);

    [LoggerMessage(EventId = 14901, Level = LogLevel.Warning,
        Message = "A {Kind} ran longer than {Timeout}; its expression host process was killed")]
    private partial void LogKilledAfterTimeout(string kind, TimeSpan timeout);

    [LoggerMessage(EventId = 14902, Level = LogLevel.Warning,
        Message = "The expression host process ended while evaluating a {Kind} (exit code {ExitCode})")]
    private partial void LogHostEnded(Exception ex, string kind, int? exitCode);

    [LoggerMessage(EventId = 14903, Level = LogLevel.Warning,
        Message = "A {Kind} ran out of memory; its expression host process is replaced")]
    private partial void LogRecycled(string kind);

    [LoggerMessage(EventId = 14904, Level = LogLevel.Debug, Message = "Expression host: {Line}")]
    private partial void LogHostError(string line);

    /// <summary>One child process and its pipes; it runs one call at a time.</summary>
    private sealed class HostProcess(Process process) : IDisposable
    {
        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public int? ExitCode
        {
            get
            {
                try { return process.WaitForExit(500) ? process.ExitCode : null; }
                catch (InvalidOperationException) { return null; }
            }
        }

        public byte[] Call(byte[] request)
        {
            ExpressionHostProtocol.Write(process.StandardInput.BaseStream, request);
            return ExpressionHostProtocol.Read(process.StandardOutput.BaseStream)
                ?? throw new EndOfStreamException("The expression host process closed its output.");
        }

        public void Kill()
        {
            Terminate();
            Dispose();
        }

        /// <summary>Ends the process; a blocked read of its output then ends too.</summary>
        public void Terminate()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // already exited
        }

        public void Dispose() => process.Dispose();
    }
}

/// <summary>An expression failed in its evaluation process with an error that has no in-process counterpart.</summary>
public sealed class ExpressionEvaluationException(string message) : Exception(message);
