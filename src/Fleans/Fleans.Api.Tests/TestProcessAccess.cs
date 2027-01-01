using Fleans.ServiceDefaults.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleans.Api.Tests;

internal static class TestProcessAccess
{
    /// <summary>Authentication off: every caller may touch every process.</summary>
    public static ProcessAccess AuthOff { get; } = Create(authEnabled: false);

    /// <summary>Authentication and process roles on.</summary>
    public static ProcessAccess ProcessRolesOn { get; } = Create(authEnabled: true);

    private static ProcessAccess Create(bool authEnabled) => new(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ProcessAccess.EnabledKey] = "true" })
            .Build(),
        authEnabled, NullLogger<ProcessAccess>.Instance);
}
