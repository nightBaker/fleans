using System.Net;
using System.Net.Http.Headers;

namespace Fleans.Cli.Tests;

[TestClass]
public class FleansApiClientTests
{
    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(2, 4)]
    [DataRow(3, 8)]
    public void RetryDelay_WithoutRetryAfter_DoublesEachTry(int attempt, int seconds)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        Assert.AreEqual(TimeSpan.FromSeconds(seconds), FleansApiClient.RetryDelay(response, attempt));
    }

    [TestMethod]
    public void RetryDelay_TakesRetryAfter_ButWaitsAtMostAMinute()
    {
        using var shortWait = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortWait.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        using var longWait = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longWait.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
        using var pastDate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        pastDate.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.AreEqual(TimeSpan.FromSeconds(7), FleansApiClient.RetryDelay(shortWait, 0));
        Assert.AreEqual(FleansApiClient.MaxRetryDelay, FleansApiClient.RetryDelay(longWait, 0));
        Assert.AreEqual(TimeSpan.Zero, FleansApiClient.RetryDelay(pastDate, 0));
    }
}
