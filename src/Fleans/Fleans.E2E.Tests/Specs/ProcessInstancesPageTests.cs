using Fleans.E2E.Tests.Infrastructure;
using Fleans.E2E.Tests.PageObjects;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace Fleans.E2E.Tests.Specs;

// Admin UI smoke: /process-instances/{key}[/{version}] (ProcessInstances.razor) — issue #772.
[TestClass]
[TestCategory("E2E")]
public class ProcessInstancesPageTests : WorkflowE2ETestBase
{
    [TestMethod]
    public async Task InstancesList_ShowsStatusPerInstance_AndFiltersByVersion()
    {
        // Arrange — one key, two versions; v1 has a completed and a running instance, v2 one running.
        var suffix = InlineBpmn.UniqueSuffix();
        var key = $"e2e-instances-{suffix}";
        var messageName = $"e2e-instances-msg-{suffix}";
        var xml = InlineBpmn.MessageCatch(key, messageName);

        var v1 = await ApiClient.DeployAsync(xml);
        var completed = await ApiClient.StartAsync(key, new() { ["requestId"] = $"done-{suffix}" });
        var running = await ApiClient.StartAsync(key, new() { ["requestId"] = $"wait-{suffix}" });
        await ApiClient.WaitForStateAsync(completed.WorkflowInstanceId, s => s.ActiveActivityIds.Contains("waitMessage"));
        await ApiClient.WaitForStateAsync(running.WorkflowInstanceId, s => s.ActiveActivityIds.Contains("waitMessage"));
        await ApiClient.SendMessageAsync(messageName, $"done-{suffix}");
        await ApiClient.WaitForCompletionAsync(completed.WorkflowInstanceId);

        var v2 = await ApiClient.DeployAsync(InlineBpmn.Revision(xml, 2));
        Assert.AreEqual(v1.Version + 1, v2.Version, "Redeploying the same key with changed XML must create a new version.");
        var businessId = $"order-{suffix}";
        var runningV2 = await ApiClient.StartAsync(key, new() { ["requestId"] = $"v2-{suffix}" }, businessId: businessId);
        await ApiClient.WaitForStateAsync(runningV2.WorkflowInstanceId, s => s.ActiveActivityIds.Contains("waitMessage"));

        // API state is the source of truth the page must mirror. The listing is projected
        // asynchronously (#861), so wait for it to catch up first.
        var apiAll = await ApiClient.WaitForInstancesPageAsync(
            t => ApiClient.ListInstancesAsync(key, ct: t),
            p => p.TotalCount == 3 && p.Items.Any(i => i.InstanceId == completed.WorkflowInstanceId && i.IsCompleted),
            "all three instances, the first completed");
        var apiV1 = await ApiClient.WaitForInstancesPageAsync(
            t => ApiClient.ListInstancesAsync(key, v1.Version, t), p => p.TotalCount == 2, "two v1 instances");
        var apiV2 = await ApiClient.WaitForInstancesPageAsync(
            t => ApiClient.ListInstancesAsync(key, v2.Version, t), p => p.TotalCount == 1, "one v2 instance");
        Assert.AreEqual(3, apiAll.TotalCount);
        Assert.AreEqual(2, apiV1.TotalCount);
        Assert.AreEqual(1, apiV2.TotalCount);
        Assert.IsTrue(apiAll.Items.Single(i => i.InstanceId == completed.WorkflowInstanceId).IsCompleted);

        var page = new ProcessInstancesPage(Page);

        // Act + Assert — all versions.
        await page.OpenAsync(key);
        await Expect(page.Title($"Instances — {key} (all versions)")).ToBeVisibleAsync();
        await Expect(page.Rows).ToHaveCountAsync(apiAll.TotalCount, new() { Timeout = 15_000 });
        await page.AssertInstanceStatusAsync(completed.WorkflowInstanceId, "Completed");
        await page.AssertInstanceStatusAsync(running.WorkflowInstanceId, "Running");
        await page.AssertInstanceStatusAsync(runningV2.WorkflowInstanceId, "Running");

        // Business ID column (#824): set on runningV2 only.
        await Expect(page.BusinessIdCell(runningV2.WorkflowInstanceId)).ToHaveTextAsync(businessId);
        await Expect(page.BusinessIdCell(running.WorkflowInstanceId)).ToHaveTextAsync("-");

        // State version column (#861): the journal version the completed instance's row reflects.
        var completedRow = apiAll.Items.Single(i => i.InstanceId == completed.WorkflowInstanceId);
        await Expect(page.StateVersionCell(completed.WorkflowInstanceId))
            .ToHaveTextAsync(completedRow.StateVersion.ToString());

        // Version filter: v1 only.
        await page.OpenAsync(key, v1.Version);
        await Expect(page.Title($"Instances — {key} v{v1.Version}")).ToBeVisibleAsync();
        await Expect(page.Rows).ToHaveCountAsync(apiV1.TotalCount, new() { Timeout = 15_000 });
        await page.AssertInstanceStatusAsync(completed.WorkflowInstanceId, "Completed");
        await page.AssertInstanceStatusAsync(running.WorkflowInstanceId, "Running");
        await Expect(page.Row(runningV2.WorkflowInstanceId)).ToHaveCountAsync(0);

        // Version filter: v2 only.
        await page.OpenAsync(key, v2.Version);
        await Expect(page.Rows).ToHaveCountAsync(apiV2.TotalCount, new() { Timeout = 15_000 });
        await page.AssertInstanceStatusAsync(runningV2.WorkflowInstanceId, "Running");

        // View navigates to the instance details page.
        await page.ViewInstanceAsync(runningV2.WorkflowInstanceId);
        await Expect(Page).ToHaveURLAsync(
            new System.Text.RegularExpressions.Regex($"/process-instance/{runningV2.WorkflowInstanceId:D}$"));
        await Expect(Page.GetByTestId("instance-business-id")).ToHaveTextAsync(businessId, new() { Timeout = 15_000 });
        // The header names the process (its BPMN name, else its id — here the key) rather than a generic title.
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = key, Exact = true })).ToBeVisibleAsync();
        // The compact header's breadcrumb leads back to this process's instances.
        await Expect(Page.GetByRole(AriaRole.Navigation, new() { Name = "Breadcrumb" }).GetByRole(AriaRole.Link, new() { Name = key }))
            .ToHaveAttributeAsync("href", $"/process-instances/{key}");
        // A running instance is read from its grain: the exact state, labelled live (#861).
        await Expect(Page.GetByTestId("instance-state-version")).ToHaveTextAsync(
            new System.Text.RegularExpressions.Regex(@"^v\d+ · live$"));

        // The diagram renders after an in-app navigation, with run states, and the journal lists the run.
        var details = new InstanceDetailsPage(Page);
        await Expect(details.DiagramElement("waitMessage")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-active\b"), new() { Timeout = 15_000 });
        await Expect(details.JournalEntries.Filter(new() { HasTextString = "waitMessage started" })).ToHaveCountAsync(1);

        // A completed instance is read from the read model; its diagram renders the same way.
        await page.OpenAsync(key, v1.Version);
        await page.ViewInstanceAsync(completed.WorkflowInstanceId);
        await Expect(Page).ToHaveURLAsync(
            new System.Text.RegularExpressions.Regex($"/process-instance/{completed.WorkflowInstanceId:D}$"));
        // The list's rows carry the same test id; wait until the details page has replaced them.
        await Expect(details.BpmnCanvas).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(Page.GetByTestId("instance-state-version")).ToHaveTextAsync(
            new System.Text.RegularExpressions.Regex(@"^v\d+ · read model$"), new() { Timeout = 15_000 });
        await Expect(details.DiagramElement("waitMessage")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"), new() { Timeout = 15_000 });
        await Expect(details.JournalEntries.Filter(new() { HasTextString = "waitMessage completed" })).ToHaveCountAsync(1);
        // Variables and Properties start hidden.
        await Expect(details.VariablesPanel).ToHaveCountAsync(0);
        await Expect(details.PropertiesPanel).ToHaveCountAsync(0);

        // An entry expands to the step's details; its scope link opens the Variables panel on that scope.
        var waitDetails = await details.ExpandJournalEntryAsync("waitMessage completed");
        await Expect(waitDetails).ToContainTextAsync("Completed");
        await waitDetails.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("^scope ") }).ClickAsync();
        var selectedScope = details.VariablesPanel.Locator(".instance-scope.is-selected");
        await Expect(selectedScope).ToContainTextAsync("requestId");
        await Expect(selectedScope).ToContainTextAsync($"done-{suffix}");
        // Selecting the element still leaves the Properties panel hidden, behind its rail.
        await Expect(details.PropertiesPanel).ToHaveCountAsync(0);
        await Expect(Page.GetByTestId("instance-properties-expand")).ToBeVisibleAsync();

        // The path is marked on the diagram's own sequence flows.
        await Expect(details.TakenFlows.First).ToBeAttachedAsync();

        // Replay: back at the start nothing has run; one step in, the start event is running; live again
        // restores the final state.
        await details.ReplayToStartAsync();
        await Expect(details.ReplayPosition).ToContainTextAsync("entry 0 of");
        await Expect(details.DiagramElement("waitMessage")).Not.ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-(completed|active)\b"));
        await Expect(details.TakenFlows).ToHaveCountAsync(0);
        await details.ReplayStepForwardAsync();
        await Expect(details.ReplayPosition).ToContainTextAsync("entry 1 of");
        await Expect(details.DiagramElement("start")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-active\b"));
        await details.ReplayToLiveAsync();
        await Expect(details.ReplayPosition).ToContainTextAsync("live");
        await Expect(details.DiagramElement("waitMessage")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"));

        // Refresh sits in the header next to the instance id.
        await Page.GetByTestId("instance-refresh").ClickAsync();
        await Expect(details.JournalEntries.Filter(new() { HasTextString = "waitMessage completed" })).ToHaveCountAsync(1);

        // The journal side panel hides and comes back.
        await details.CollapseJournalAsync();
        await Expect(details.Journal).ToHaveCountAsync(0);
        await details.ExpandJournalAsync();
        await Expect(details.Journal).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task LongInstance_ShowsItsFullHistory_AndDebugsPastOneJournalRead()
    {
        // Arrange — a loop long enough to prune (#1050), then waiting on a signal.
        const int iterations = 200;
        var suffix = InlineBpmn.UniqueSuffix();
        var key = $"e2e-long-{suffix}";
        var signalName = $"e2e-long-sig-{suffix}";
        await ApiClient.DeployAsync(InlineBpmn.LongLoop(key, signalName, iterations));
        var started = await ApiClient.StartAsync(key, new());

        // Act
        var running = await ApiClient.WaitForStateAsync(started.WorkflowInstanceId,
            s => s.ActiveActivityIds.Contains("waitSignal"), TimeSpan.FromMinutes(2));

        // Assert — the running instance's whole history is served, live.
        Assert.AreEqual(iterations, running.CompletedActivityIds.Count(id => id == "step"));
        var details = new InstanceDetailsPage(Page);
        await details.OpenAsync(started.WorkflowInstanceId);
        await Expect(Page.GetByTestId("instance-state-version")).ToHaveTextAsync(
            new System.Text.RegularExpressions.Regex(@"^v\d+ · live$"), new() { Timeout = 15_000 });

        await Expect(details.DiagramElement("waitSignal")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-active\b"), new() { Timeout = 15_000 });

        // Act — debug mode opens on the last of more events than one journal read holds.
        await details.ToggleDebugAsync();

        // Assert — it lists only the steps around the current one, and the note says so.
        await Expect(details.Debugger).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Expect(details.DebuggerStepsWindow).ToBeVisibleAsync(new() { Timeout = 30_000 });
        var position = await details.DebuggerPosition.InnerTextAsync();
        var match = System.Text.RegularExpressions.Regex.Match(position, @"^step (\d+) of (\d+)$");
        Assert.IsTrue(match.Success, position);
        var total = int.Parse(match.Groups[2].Value);
        Assert.IsGreaterThan(1000, total);
        await Expect(details.DebuggerSteps).ToHaveCountAsync(501);

        // The list follows the current step: to the start, the middle, and back to the end.
        await details.DebugToStartAsync();
        await Expect(details.DebuggerPosition).ToHaveTextAsync("before the first event");
        await Expect(details.DebuggerSteps).ToHaveCountAsync(500);
        await Expect(details.DebuggerSteps.First).ToContainTextAsync("Instance started");

        var middle = total / 2;
        await details.DebugGoToStepAsync(middle);
        await Expect(details.DebuggerPosition).ToHaveTextAsync($"step {middle} of {total}");
        await Expect(details.DebuggerSteps).ToHaveCountAsync(1001);

        await details.DebugToEndAsync();
        await Expect(details.DebuggerPosition).ToHaveTextAsync($"step {total} of {total}");
        await Expect(details.DebuggerSteps).ToHaveCountAsync(501);

        // Act — leave debug mode and finish the instance.
        await details.ToggleDebugAsync();
        await Expect(details.Debugger).ToHaveCountAsync(0);
        await ApiClient.SendSignalAsync(signalName);
        var completed = await ApiClient.WaitForStateAsync(started.WorkflowInstanceId, s => s.IsFromReadModel);

        // Assert — the read model has the whole history too.
        Assert.AreEqual(iterations, completed.CompletedActivityIds.Count(id => id == "step"));
        await details.OpenAsync(started.WorkflowInstanceId);
        await Expect(Page.GetByTestId("instance-state-version")).ToHaveTextAsync(
            new System.Text.RegularExpressions.Regex(@"^v\d+ · read model$"), new() { Timeout = 15_000 });
    }

    [TestMethod]
    public async Task DebugMode_StepsThroughTheJournal_WithStateAndVariableChangesPerEvent()
    {
        // Arrange — start → script (sets done = true) → end, run to completion.
        var key = $"e2e-debug-{InlineBpmn.UniqueSuffix()}";
        await ApiClient.DeployAsync(InlineBpmn.ScriptOnly(key));
        var started = await ApiClient.StartAsync(key, new() { ["orderId"] = "o-1" });
        await ApiClient.WaitForCompletionAsync(started.WorkflowInstanceId);

        var details = new InstanceDetailsPage(Page);
        await details.OpenAsync(started.WorkflowInstanceId);
        await Expect(details.DiagramElement("end")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"), new() { Timeout = 15_000 });

        // Act — debug mode lists every journal event and opens on the last one.
        await details.ToggleDebugAsync();

        // Assert — the debugger replaces the journal and the replay bar; the URL says debug mode.
        await Expect(details.Debugger).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(details.Journal).ToHaveCountAsync(0);
        await Expect(Page.GetByTestId("instance-replay")).ToHaveCountAsync(0);
        await Expect(Page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"[?&]debug=true"));
        await Expect(details.DebuggerSteps.First).ToContainTextAsync("Instance started");
        var stepCount = await details.DebuggerSteps.CountAsync();
        await Expect(details.DebuggerPosition).ToHaveTextAsync($"step {stepCount} of {stepCount}");
        await Expect(details.DebuggerSteps.Filter(new() { HasTextString = "Instance completed" })).ToHaveCountAsync(1);

        // Before the first event nothing has run.
        await details.DebugToStartAsync();
        await Expect(details.DebuggerPosition).ToHaveTextAsync("before the first event");
        await Expect(details.DiagramElement("start")).Not.ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-(completed|active)\b"));

        // The script's step: the event that recorded done = true, with the state as of that event.
        var scriptStep = details.DebuggerSteps.Filter(new() { HasTextString = "work completed" });
        await Expect(scriptStep).ToContainTextAsync("Δ");
        await scriptStep.GetByRole(AriaRole.Button).ClickAsync();
        await Expect(Page.GetByTestId("instance-debugger-event-type")).ToHaveTextAsync("ActivityCompleted");
        var change = details.DebuggerInspector.GetByTestId("instance-debugger-change").Filter(new() { HasTextString = "done" });
        await Expect(change).ToContainTextAsync("True");
        await Expect(details.DebuggerInspector.GetByTestId("instance-debugger-scope").First).ToContainTextAsync("o-1");
        await Expect(details.DiagramElement("work")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"));
        await Expect(details.DiagramElement("end")).Not.ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"));
        await Expect(Page.GetByTestId("instance-debugger-payload")).ToContainTextAsync("\"done\": true");

        // "Δ only" keeps just the events that changed a variable.
        await Page.GetByTestId("instance-debugger-changes-only").ClickAsync();
        await Expect(details.DebuggerSteps.Filter(new() { HasTextString = "spawned" })).ToHaveCountAsync(0);
        await Expect(details.DebuggerSteps.Filter(new() { HasNotTextString = "Δ" })).ToHaveCountAsync(0);
        await Page.GetByTestId("instance-debugger-changes-only").ClickAsync();
        await details.DebugToEndAsync();
        await Expect(details.DiagramElement("end")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"));

        // Leaving debug mode brings the journal back.
        await details.ToggleDebugAsync();
        await Expect(details.Debugger).ToHaveCountAsync(0);
        await Expect(details.Journal).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task InstanceDiagram_ComplexJoin_MarksBothBranchesAndEveryNodeOpensItsProperties()
    {
        // Arrange — gateways of every kind, including a complex-gateway join.
        var key = $"e2e-select-{InlineBpmn.UniqueSuffix()}";
        await ApiClient.DeployAsync(InlineBpmn.ComplexJoin(key));
        var started = await ApiClient.StartAsync(key);
        await ApiClient.WaitForCompletionAsync(started.WorkflowInstanceId);

        var details = new InstanceDetailsPage(Page);
        await details.OpenAsync(started.WorkflowInstanceId);
        await Expect(details.DiagramElement("end")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"), new() { Timeout = 15_000 });

        // The status bar, as in the editor: the instance's status, counts, zoom and the pointer position.
        var status = Page.GetByTestId("instance-status");
        await Expect(status).ToContainTextAsync("Completed");
        await Expect(status).ToContainTextAsync("journal entries");
        Assert.AreEqual(10, (await status.BoundingBoxAsync())!.Height, 0.01);
        await Expect(status.Locator("[data-orbit-zoom]")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d+%$"));
        await details.BpmnCanvas.HoverAsync();
        await Expect(status.Locator("[data-orbit-cursor]")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^X -?\d+ · Y -?\d+$"));

        // Both branches' tokens reached the join, so both flows into it are marked taken — every flow ran.
        await Expect(details.TakenFlows).ToHaveCountAsync(6);
        foreach (var flow in new[] { "f4", "f5" })
            await Expect(details.DiagramElement(flow)).ToHaveClassAsync(
                new System.Text.RegularExpressions.Regex(@"\bbpmn-flow-taken\b"));

        // The Properties panel stays behind its rail while elements are picked, so the canvas keeps its size.
        foreach (var id in new[] { "start", "fork", "taskA", "end", "join" })
        {
            // Act
            await details.DiagramElement(id).ClickAsync(new() { Force = true });

            // Assert — the element is selected and has properties to show (a rail to open them).
            await Expect(details.DiagramElement(id)).ToHaveClassAsync(
                new System.Text.RegularExpressions.Regex(@"\bbpmn-selected\b"));
            await Expect(Page.GetByTestId("instance-properties-expand")).ToBeVisibleAsync();
        }

        // The complex-gateway join's properties open with its activation condition.
        await details.ShowPropertiesAsync();
        await Expect(details.PropertiesPanel).ToContainTextAsync("ComplexGateway");
        var condition = await details.PropertiesPanel.Locator("fluent-text-area").First
            .EvaluateAsync<string>("el => el.value");
        StringAssert.Contains(condition, "_nroftoken");
    }

    [TestMethod]
    public async Task InstanceDiagram_WithoutLayoutInTheBpmn_IsLaidOutAndDrawn()
    {
        // Arrange — a process deployed with no <bpmndi:BPMNDiagram> (as written by hand or by code).
        var key = $"e2e-nodi-{InlineBpmn.UniqueSuffix()}";
        await ApiClient.DeployAsync(InlineBpmn.ScriptOnly(key));
        var started = await ApiClient.StartAsync(key);
        await ApiClient.WaitForCompletionAsync(started.WorkflowInstanceId);

        // Act
        var details = new InstanceDetailsPage(Page);
        await details.OpenAsync(started.WorkflowInstanceId);

        // Assert — every element is drawn, with run state and the path on its flows.
        foreach (var id in new[] { "start", "work", "end" })
            await Expect(details.DiagramElement(id)).ToHaveClassAsync(
                new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"), new() { Timeout = 15_000 });
        await Expect(details.TakenFlows).ToHaveCountAsync(2);
    }

    [TestMethod]
    public async Task InstanceDiagram_FlowsWithoutEdgesInTheBpmn_AreDrawn()
    {
        // Arrange — shapes have DI but the sequence flows don't (a hand-edited file).
        var key = $"e2e-noedge-{InlineBpmn.UniqueSuffix()}";
        await ApiClient.DeployAsync(InlineBpmn.ScriptShapesOnly(key));
        var started = await ApiClient.StartAsync(key);
        await ApiClient.WaitForCompletionAsync(started.WorkflowInstanceId);

        // Act
        var details = new InstanceDetailsPage(Page);
        await details.OpenAsync(started.WorkflowInstanceId);

        // Assert — both flows are drawn and carry the taken path.
        await Expect(details.DiagramElement("end")).ToHaveClassAsync(
            new System.Text.RegularExpressions.Regex(@"\bbpmn-completed\b"), new() { Timeout = 15_000 });
        await Expect(details.TakenFlows).ToHaveCountAsync(2);
    }
}
