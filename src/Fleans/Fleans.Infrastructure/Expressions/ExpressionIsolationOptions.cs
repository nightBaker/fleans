namespace Fleans.Infrastructure.Expressions;

/// <summary>Where C# scripts, conditions and mapping expressions run, bound from <c>Fleans:Expressions</c> (#1181).</summary>
public sealed class ExpressionIsolationOptions
{
    public const string SectionName = "Fleans:Expressions";

    /// <summary>
    /// <see cref="ExpressionIsolation.Process"/> (default): every evaluation runs in a pool of child
    /// processes (<c>Fleans.ExpressionHost</c>) with a heap limit, and one that runs past
    /// <see cref="Timeout"/> is killed. <see cref="ExpressionIsolation.None"/>: in the silo's own
    /// process, as before 1.0 — a runaway expression then keeps its thread and its memory.
    /// </summary>
    public ExpressionIsolation Isolation { get; set; } = ExpressionIsolation.Process;

    /// <summary>Child processes per silo, started on first use. Each runs one evaluation at a time. Default 2.</summary>
    public int Processes { get; set; } = 2;

    /// <summary>GC heap limit of each child process (<c>DOTNET_GCHeapHardLimit</c>), in MiB. Default 128: a script's variables are capped far below it (Fleans:Variables:MaxSizeBytes).</summary>
    public int MemoryLimitMegabytes { get; set; } = 128;

    /// <summary>The longest one evaluation may run before its process is killed. Default 10 s.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Path of <c>Fleans.ExpressionHost.dll</c>. Default: next to the running application.</summary>
    public string? HostPath { get; set; }
}

public enum ExpressionIsolation
{
    Process,
    None,
}
