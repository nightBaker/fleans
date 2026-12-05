using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;

namespace Fleans.Mcp;

/// <summary>
/// Role check for an MCP tool (#1177): the policy its REST counterpart requires
/// (<see cref="Fleans.ServiceDefaults.Authorization.FleansPolicies"/>), evaluated for the caller
/// of the current MCP request. With authentication off every policy allows everyone.
/// </summary>
public sealed class McpAccess(IHttpContextAccessor httpContextAccessor, IAuthorizationService authorization)
{
    public async Task RequireAsync(string policy)
    {
        var user = httpContextAccessor.HttpContext?.User
            ?? throw new McpException("Access denied: the request has no caller.");
        if (!(await authorization.AuthorizeAsync(user, policy)).Succeeded)
            throw new McpException($"Access denied: this tool requires the {policy} policy.");
    }
}
