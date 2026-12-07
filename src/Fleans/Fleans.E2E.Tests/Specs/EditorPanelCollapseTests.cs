using Fleans.E2E.Tests.Infrastructure;
using Fleans.E2E.Tests.PageObjects;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace Fleans.E2E.Tests.Specs;

// The editor's Elements panel and inspector hide to a rail and come back, as on the process page.
[TestClass]
[TestCategory("E2E")]
public class EditorPanelCollapseTests : WorkflowE2ETestBase
{
    [TestMethod]
    public async Task SidePanels_HideToARail_WidenTheCanvas_AndComeBack()
    {
        await Page.SetViewportSizeAsync(1600, 1000);
        var editor = new EditorPage(Page);
        await editor.OpenAsync();
        await editor.LoadXmlAsync(InlineBpmn.ScriptShapesOnly("collapse-" + InlineBpmn.UniqueSuffix()));
        await Page.Locator(".djs-shape[data-element-id='work']").ClickAsync();
        await Expect(Page.Locator(".editor-inspector .properties-panel")).ToBeVisibleAsync();
        var beforeXml = await editor.GetXmlAsync();
        var canvasWidth = (await Page.Locator(".editor-canvas").BoundingBoxAsync())!.Width;

        await Page.GetByTestId("editor-left-collapse").ClickAsync();
        await Page.GetByTestId("editor-inspector-collapse").ClickAsync();

        await Expect(Page.GetByTestId("editor-left")).ToBeHiddenAsync();
        await Expect(Page.Locator(".editor-inspector")).ToBeHiddenAsync();
        await Expect(Page.GetByTestId("editor-left-expand")).ToBeVisibleAsync();
        await Expect(Page.GetByTestId("editor-inspector-expand")).ToBeVisibleAsync();
        Assert.IsTrue((await Page.Locator(".editor-canvas").BoundingBoxAsync())!.Width > canvasWidth + 300,
            "Hiding both side panels widens the canvas.");
        await Page.WaitForFunctionAsync("""
            () => Math.abs(window.bpmnEditor._modeler.get('canvas').viewbox().outer.width
                - document.querySelector('.editor-canvas').clientWidth) < 1
            """);

        await Page.GetByTestId("editor-left-expand").ClickAsync();
        await Page.GetByTestId("editor-inspector-expand").ClickAsync();

        await Expect(Page.Locator(".orbit-palette")).ToBeVisibleAsync();
        await Expect(Page.Locator(".editor-inspector .properties-panel")).ToBeVisibleAsync();
        await Expect(Page.GetByTestId("editor-left-expand")).ToHaveCountAsync(0);
        await Expect(Page.GetByTestId("editor-inspector-expand")).ToHaveCountAsync(0);
        Assert.AreEqual(beforeXml, await editor.GetXmlAsync(), "Hiding panels must not change BPMN XML.");
    }

    [TestMethod]
    public async Task HiddenInspector_ComesBack_OnOpenProperties_AndInSimulation()
    {
        await Page.SetViewportSizeAsync(1600, 1000);
        var editor = new EditorPage(Page);
        await editor.OpenAsync();
        await editor.LoadXmlAsync(InlineBpmn.ScriptShapesOnly("collapse-" + InlineBpmn.UniqueSuffix()));
        await Page.Locator(".djs-shape[data-element-id='work']").ClickAsync();
        await Expect(Page.Locator(".editor-inspector .properties-panel")).ToBeVisibleAsync();

        // Ctrl+I ("Open properties") shows the inspector and focuses its first field.
        await Page.GetByTestId("editor-inspector-collapse").ClickAsync();
        await Expect(Page.Locator(".editor-inspector")).ToBeHiddenAsync();
        // The selection survives hiding; give the canvas (where bpmn-js listens for keys) the focus back.
        await Page.Locator("#editor-canvas").FocusAsync();
        await Page.Keyboard.PressAsync("ControlOrMeta+i");
        await Expect(Page.Locator(".editor-inspector .properties-panel")).ToBeVisibleAsync();
        await Page.WaitForFunctionAsync(
            "() => document.querySelector('.editor-inspector .properties-panel').contains(document.activeElement)");

        // Simulation's panel lives in the inspector: entering it shows a hidden inspector.
        await Page.GetByTestId("editor-inspector-collapse").ClickAsync();
        await Expect(Page.Locator(".editor-inspector")).ToBeHiddenAsync();
        await Page.GetByTestId("editor-mode-simulation").ClickAsync();
        await Expect(Page.GetByTestId("editor-sim-panel")).ToBeVisibleAsync();
        await Expect(Page.GetByTestId("editor-inspector-expand")).ToHaveCountAsync(0);
    }
}
