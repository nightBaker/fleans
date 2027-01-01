namespace Fleans.Domain.Tests;

/// <summary>
/// The process runs in the given time zone until disposed (TZ, which .NET reads on Linux and macOS);
/// callers must be <c>[DoNotParallelize]</c>. Linked into the other test projects that need it.
/// </summary>
internal sealed class ServerTimeZone : IDisposable
{
    private readonly string? _before = Environment.GetEnvironmentVariable("TZ");

    public ServerTimeZone(string id) => Set(id);

    public void Dispose() => Set(_before);

    private static void Set(string? id)
    {
        Environment.SetEnvironmentVariable("TZ", id);
        TimeZoneInfo.ClearCachedData();
    }
}
