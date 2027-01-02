using Fleans.Application;
using Fleans.ServiceDefaults.Authorization;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;

namespace Fleans.Api.Authorization;

/// <summary>What the API answers a caller limited to some processes (#1269), logged in one place.</summary>
internal static class ProcessScopeResponses
{
    /// <summary>
    /// <c>403</c> for a process key outside <paramref name="scope"/>, whether or not the process
    /// exists; <c>null</c> when the caller may go on.
    /// </summary>
    public static IActionResult? RefuseOutside(
        this ControllerBase controller, ProcessAccess access, ProcessScope scope, string operation, string processDefinitionKey)
    {
        if (scope.Contains(processDefinitionKey))
            return null;
        access.LogRefused(controller.User, operation, processDefinitionKey);
        return controller.StatusCode(StatusCodes.Status403Forbidden,
            new ErrorResponse($"The caller has no role for process '{processDefinitionKey}'"));
    }

    /// <summary><c>404</c> for an id that is unknown or outside <paramref name="scope"/>: one body for both.</summary>
    public static IActionResult NotFoundIn(
        this ControllerBase controller, ProcessAccess access, ProcessScope scope, string operation, Guid id, string message)
    {
        if (!scope.IsAll)
            access.LogNotFound(controller.User, operation, id);
        return controller.NotFound(new ErrorResponse(message));
    }
}
