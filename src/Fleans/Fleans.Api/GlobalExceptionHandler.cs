using Fleans.Application;
using Fleans.Application.Grains;
using Fleans.Domain.Errors;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Fleans.Api;

public partial class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger, ProcessAccess access) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title, detail) = MapException(exception);

        if (statusCode >= 500)
            LogUnhandledException(exception);
        else if (detail != exception.Message && exception is not BadRequestActivityException)
            LogHiddenExceptionDetail(exception, statusCode);

        // A write that named something outside the caller's process roles (#1269).
        if (exception is ProcessOutsideScopeException refused)
            access.LogRefused(httpContext.User, OperationOf(httpContext), refused.ProcessDefinitionKey);
        else if (exception is IdOutsideScopeException notFound)
            access.LogNotFound(httpContext.User, OperationOf(httpContext), notFound.Id);

        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Instance = httpContext.Request.Path
        }, cancellationToken);

        return true;
    }

    // The exception handler middleware clears the request's endpoint and keeps it in this feature.
    private static string OperationOf(HttpContext httpContext) =>
        httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint?.Metadata
            .GetMetadata<ControllerActionDescriptor>()?.ActionName ?? httpContext.Request.Path;

    private static (int StatusCode, string Title, string Detail) MapException(Exception exception) =>
        exception switch
        {
            ProcessOutsideScopeException ex => (403, "Forbidden", ex.Message),
            BadRequestActivityException ex => (400, "Bad Request", ex.GetActivityErrorState().Message),
            ArgumentException ex           => (400, "Bad Request", Detail(ex, "The request is not valid.")),
            KeyNotFoundException ex        => (404, "Not Found", Detail(ex, "The requested resource was not found.")),
            InvalidOperationException ex   => (409, "Conflict", Detail(ex, "The request conflicts with the current state.")),
            WorkflowInstanceStaleException ex => (503, "Service Unavailable", ex.Message),
            // A silo gateway shedding load (Fleans:LoadShedding) rejects the call before it runs.
            Orleans.Runtime.GatewayTooBusyException => (503, "Service Unavailable",
                                               "The cluster is overloaded. Retry later."),
            _                              => (500, "Internal Server Error",
                                               "An unexpected error occurred. See server logs for details.")
        };

    /// <summary>
    /// The message goes to the caller only when Fleans wrote it: the base exception types the
    /// engine throws for validation, or a Fleans exception type. A derived framework type
    /// (ObjectDisposedException, a database provider's error) keeps its status code, but its
    /// text, which can name hosts, files or SQL, stays in the log.
    /// </summary>
    private static string Detail(Exception exception, string fallback)
    {
        var type = exception.GetType();
        var own = type == typeof(ArgumentException)
            || type == typeof(KeyNotFoundException)
            || type == typeof(InvalidOperationException)
            || type.Assembly.GetName().Name?.StartsWith("Fleans", StringComparison.Ordinal) == true;
        return own ? exception.Message : fallback;
    }

    [LoggerMessage(EventId = 8100, Level = LogLevel.Error,
        Message = "Unhandled exception in request pipeline")]
    private partial void LogUnhandledException(Exception exception);

    [LoggerMessage(EventId = 8101, Level = LogLevel.Warning,
        Message = "Request failed with status {StatusCode}; the exception text was not returned to the caller")]
    private partial void LogHiddenExceptionDetail(Exception exception, int statusCode);
}
