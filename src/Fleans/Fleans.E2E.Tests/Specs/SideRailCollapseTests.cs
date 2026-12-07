using Fleans.E2E.Tests.Infrastructure;
using Fleans.E2E.Tests.PageObjects;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace Fleans.E2E.Tests.Specs;

// The side rail collapses to a column of icons, keeps the choice across reloads, and expands back.
[TestClass]
[TestCategory("E2E")]
public class SideRailCollapseTests : WorkflowE2ETestBase
{
    [TestMethod]
    public async Task Rail_CollapsesToIcons_KeepsTheChoice_AndExpands()
    {
        await Page.SetViewportSizeAsync(1280, 720);
        var settings = new SettingsPage(Page);
        await settings.OpenAsync();
        var rail = Page.Locator(".orbit-rail");
        var toggle = Page.GetByTestId("rail-toggle");
        var workflows = Page.GetByTestId("nav-workflows");
        var expandedWidth = (await rail.BoundingBoxAsync())!.Width;
        await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(toggle).ToHaveAttributeAsync("aria-label", "Collapse menu");

        await toggle.ClickAsync();

        await AssertCollapsed();
        Assert.IsTrue((await rail.BoundingBoxAsync())!.Width < expandedWidth - 20, "Collapsing narrows the rail.");

        await Page.ReloadAsync();
        await BlazorPage.WaitForInteractiveAsync(Page);
        await AssertCollapsed();

        await toggle.ClickAsync();

        await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(workflows.Locator("span")).ToBeVisibleAsync();
        Assert.AreEqual(expandedWidth, (await rail.BoundingBoxAsync())!.Width, 1);

        async Task AssertCollapsed()
        {
            await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "false");
            await Expect(toggle).ToHaveAttributeAsync("aria-label", "Expand menu");
            var box = (await rail.BoundingBoxAsync())!;
            var main = (await Page.Locator(".orbit-main").BoundingBoxAsync())!;
            Assert.AreEqual(56, box.Width, 1);
            Assert.AreEqual(box.X + box.Width, main.X, 1, "The page starts where the rail ends.");
            // Icons only, yet every link keeps its name for screen readers and a hover title.
            Assert.IsTrue(await Page.EvaluateAsync<bool>("""
                () => [...document.querySelectorAll('.orbit-rail a > span')].every(s => s.getBoundingClientRect().width <= 1)
                """), "A rail label is still shown.");
            await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Workflows", Exact = true })).ToBeVisibleAsync();
            await Expect(workflows).ToHaveAttributeAsync("title", "Workflows");
        }
    }
}
