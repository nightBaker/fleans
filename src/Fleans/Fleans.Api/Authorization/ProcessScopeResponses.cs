using Fleans.Application;
using Fleans.ServiceDefaults.Authorization;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;

namespace Fleans.Api.Authorization;

/// <summary>
/// What a read answers a caller limited to some processes (#1269) for an id. A process key goes through
/// <see cref="ProcessScope.Require"/>, which <see cref="GlobalExceptionHandler"/> answers with <c>403</c>.
/// </summary>
internal static class ProcessScopeResponses
{
    /// <summary><c>404</c> for an id that is unknown or outside <paramref name="scope"/>: one body for both.</summary>
    public static IActionResult NotFoundIn(
        this ControllerBase controller, ProcessAccess access, ProcessScope scope, string operation, Guid id, string message)
    {
        if (!scope.IsAll)
            access.LogNotFound(controller.User, operation, id);
        return controller.NotFound(new ErrorResponse(message));
    }
}
