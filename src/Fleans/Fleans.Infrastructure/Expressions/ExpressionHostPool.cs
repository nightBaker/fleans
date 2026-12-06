using System.Collections;
using System.Diagnostics;
using System.Dynamic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Fleans.Application;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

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

    // Idle slots: null until a slot's process is first needed, and after it was killed.
    private readonly Channel<HostProcess?> _idle;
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
        _idle = Channel.CreateBounded<HostProcess?>(_options.Processes);
        for (var i = 0; i < _options.Processes; i++)
            _idle.Writer.TryWrite(null);
    }

    public async Task<JToken?> Evaluate(string kind, string expression, string? format, ExpandoObject variables)
    {
        var request = ExpressionHostProtocol.Request(kind, expression, format, variables);

        // A busy silo queues evaluations; the timeout counts from when a process takes one.
        var host = await _idle.Reader.ReadAsync().ConfigureAwait(false);
        var keep = false;
        try
        {
            if (host is null || host.HasExited)
            {
                host?.Dispose();
                host = Start();
            }

            JObject response;
            try
            {
                response = await host.Call(request).WaitAsync(_options.Timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                LogKilledAfterTimeout(kind, _options.Timeout);
                throw new TimeoutException(
                    $"The {kind} did not finish within {_options.Timeout.TotalSeconds:0.###} s ({ExpressionIsolationOptions.SectionName}:Timeout); it was stopped.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                var exit = host.ExitCode;
                LogHostEnded(ex, kind, exit);
                throw new ExpressionEvaluationException(
                    $"The {kind} stopped its evaluation process (exit code {exit?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}): it ran out of memory or stack.");
            }

            if (response.Value<bool>("ok"))
            {
                keep = true;
                return response["result"];
            }

            keep = !response.Value<bool>("recycle");
            if (!keep)
                LogRecycled(kind);
            throw Rebuild(response.Value<string>("type"), response.Value<string>("message") ?? "The expression failed.");
        }
        finally
        {
            if (!keep && host is not null)
            {
                Kill(host);
                host = null;
            }
            _idle.Writer.TryWrite(host);
        }
    }

    // The silo reports the failure with the exception the expression threw in-process, where the
    // type says something to a caller (BPMN error handling only reads the message).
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
        lock (_all)
            _all.Remove(host);
        host.Kill();
    }

    public void Dispose()
    {
        lock (_all)
        {
            _disposed = true;
            foreach (var host in _all)
                host.Kill();
            _all.Clear();
        }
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

        public async Task<JObject> Call(JObject request)
        {
            await ExpressionHostProtocol.WriteAsync(process.StandardInput.BaseStream, request).ConfigureAwait(false);
            return await ExpressionHostProtocol.ReadAsync(process.StandardOutput.BaseStream).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The expression host process closed its output.");
        }

        public void Kill()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // already exited
            Dispose();
        }

        public void Dispose() => process.Dispose();
    }
}

/// <summary>An expression failed in its evaluation process with an error that has no in-process counterpart.</summary>
public sealed class ExpressionEvaluationException(string message) : Exception(message);
