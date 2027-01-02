using Fleans.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;

namespace Fleans.Api.Tests;

[TestClass]
public class GlobalExceptionHandlerTests
{
    [TestMethod]
    public async Task Gateway_shedding_load_answers_503()
    {
        // Arrange — a silo gateway with Fleans:LoadShedding on rejects client calls when CPU is high.
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, TestProcessAccess.ProcessRolesOn);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        // Act
        var handled = await handler.TryHandleAsync(context, new GatewayTooBusyException(), CancellationToken.None);

        // Assert
        Assert.IsTrue(handled);
        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [TestMethod]
    public async Task Engine_validation_message_reaches_the_caller()
    {
        // Arrange
        var (handler, context) = Create();

        // Act
        await handler.TryHandleAsync(context, new InvalidOperationException("Task must be claimed before completing"), CancellationToken.None);

        // Assert
        Assert.AreEqual(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.Contains("Task must be claimed before completing", Body(context));
    }

    [TestMethod]
    public async Task Framework_exception_text_stays_out_of_the_response()
    {
        // Arrange — a derived framework type whose text names an internal resource.
        var (handler, context) = Create();

        // Act
        await handler.TryHandleAsync(context, new ObjectDisposedException("NpgsqlConnection to db-internal:5432"), CancellationToken.None);

        // Assert — same status as before, without the text.
        Assert.AreEqual(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.DoesNotContain("db-internal", Body(context));
    }

    private static (GlobalExceptionHandler Handler, DefaultHttpContext Context) Create()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return (new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, TestProcessAccess.ProcessRolesOn), context);
    }

    private static string Body(DefaultHttpContext context) =>
        System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    [TestMethod]
    public async Task A_process_outside_the_callers_roles_answers_403_and_an_id_404()
    {
        // Arrange (#1269)
        var (handler, process) = Create();
        var (_, id) = Create();
        var instanceId = Guid.NewGuid();

        // Act
        await handler.TryHandleAsync(process, new ProcessOutsideScopeException("billing"), CancellationToken.None);
        await handler.TryHandleAsync(id, IdOutsideScopeException.ForInstance(instanceId), CancellationToken.None);

        // Assert
        Assert.AreEqual(StatusCodes.Status403Forbidden, process.Response.StatusCode);
        Assert.Contains("billing", Body(process));
        Assert.AreEqual(StatusCodes.Status404NotFound, id.Response.StatusCode);
        Assert.Contains($"{instanceId}", Body(id));
    }
}
