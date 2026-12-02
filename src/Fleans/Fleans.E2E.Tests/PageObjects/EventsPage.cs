using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Fleans.E2E.Tests.PageObjects;

/// <summary>
/// Wraps Fleans.Web's <c>/events</c> page (<c>Events.razor</c>): five sections
/// projecting registered start events and active message/signal subscriptions, each paged
/// (#754). The page re-queries on Refresh, search, or event delivery; the E2E SQLite file is shared,
/// so specs search for their own unique suffix to keep their rows on the first page.
/// </summary>
public sealed class EventsPage
{
    private readonly IPage _page;

    public EventsPage(IPage page)
    {
        _page = page;
    }

    public ILocator Header => _page.GetByText("Registered Events", new() { Exact = true });

    public ILocator RefreshButton => _page.GetByTestId("events-refresh");

    public ILocator SearchInput => _page.GetByTestId("events-search").Locator("input");

    public ILocator MessageStartGrid => _page.GetByTestId("events-message-start-grid");
    public ILocator SignalStartGrid => _page.GetByTestId("events-signal-start-grid");
    public ILocator ConditionalStartGrid => _page.GetByTestId("events-conditional-start-grid");
    public ILocator MessageSubscriptionsGrid => _page.GetByTestId("events-message-subscriptions-grid");
    public ILocator SignalSubscriptionsGrid => _page.GetByTestId("events-signal-subscriptions-grid");

    public ILocator DeliveryStatus => _page.GetByTestId("events-delivery-status");

    public async Task SendMessageAsync(string name)
    {
        await MessageSubscriptionRow(name).GetByTestId("events-send-message").ClickAsync();
        await _page.GetByTestId("events-delivery-confirm").ClickAsync();
    }

    public async Task BroadcastSignalAsync(string name)
    {
        await SignalSubscriptionRow(name).GetByTestId("events-send-signal").ClickAsync();
        await _page.GetByTestId("events-delivery-confirm").ClickAsync();
    }

    public async Task OpenAsync(string heading = "Registered Events")
    {
        await BlazorPage.GotoInteractiveAsync(_page, "/events");
        await Expect(_page.GetByText(heading, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(RefreshButton).ToBeVisibleAsync();
    }

    /// <summary>Filters every section by <paramref name="text"/> (bound on <c>change</c>).</summary>
    public async Task SearchAsync(string text)
    {
        await SearchInput.FillAsync(text);
        await SearchInput.PressAsync("Enter");
    }

    public async Task RefreshAsync()
    {
        await RefreshButton.ClickAsync();
    }

    public ILocator MessageStartRow(string messageName) => BlazorPage.GridRows(MessageStartGrid, messageName);
    public ILocator SignalStartRow(string signalName) => BlazorPage.GridRows(SignalStartGrid, signalName);
    public ILocator ConditionalStartRow(string processKey) => BlazorPage.GridRows(ConditionalStartGrid, processKey);
    public ILocator MessageSubscriptionRow(string messageName) => BlazorPage.GridRows(MessageSubscriptionsGrid, messageName);
    public ILocator SignalSubscriptionRow(string signalName) => BlazorPage.GridRows(SignalSubscriptionsGrid, signalName);

    /// <summary>Clicks Refresh until <paramref name="rows"/> resolves to <paramref name="expectedCount"/> rows.</summary>
    public Task RefreshUntilCountAsync(ILocator rows, int expectedCount) =>
        BlazorPage.RefreshUntilCountAsync(RefreshAsync, rows, expectedCount);

    /// <summary>
    /// The truncated GUID cell for <paramref name="id"/> (8 chars + "…"); the full value is in
    /// the FluentTooltip anchored to the span's id.
    /// </summary>
    public ILocator TruncatedId(ILocator row, Guid id) =>
        row.Locator($"span[id$='-{id:D}']");
}
