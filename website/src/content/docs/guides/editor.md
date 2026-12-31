---
title: BPMN Editor
description: Multi-tab BPMN editor in the Admin UI — palette, structure, validation hints, context menus, XML mode, and deploy.
---

The Admin UI ships with an embedded BPMN editor (powered by [bpmn-js](https://bpmn.io/toolkit/bpmn-js/))
that lets you open several diagrams at once, switch between them without losing work,
and deploy any open diagram as a new process version.

Open it at `/editor` on the admin UI — <http://localhost:8080/editor> with the
[Compose bundle](/fleans/guides/self-host-docker-compose/). `/editor/{processKey}` opens the latest
version of a deployed process.

## Layout

| Area | What it does |
|---|---|
| **Toolbar** | Process ID (click to rename) with a version pill — `v3` when the tab matches a deployed version, `v3 · draft` once edited, `draft` before the first deploy. The mode switch (**Modeling**, **Simulation**, **XML**, **History**), then New Diagram, Import BPMN, Download XML and Deploy. |
| **Elements** (left) | Start, end, user/service/script task, call activity, exclusive and parallel gateway, timer and message event, sub-process, pool, data object and comment. Click a tile and then the canvas, or drag the tile onto the canvas. Every other BPMN element is one *Change type* away (right-click menu). In a diagram with pools the engine runs the executable pool's process; lanes, message flows and data objects are kept in the BPMN but don't affect execution. |
| **Structure** (left) | Every flow node, left to right, indented inside sub-processes. Click a row to select and scroll to it. |
| **Validation** (left) | Modelling hints counted as errors and warnings; **Show problems** lists them, and the elements get a `!` / `?` badge on the canvas. |
| **Canvas tools** | Select, pan, connect, lasso, make space, undo/redo; a zoom bar (−, %, +, fit) bottom-left and a minimap bottom-right (click or drag it to move the view). |
| **Inspector** (right) | The selected element's properties. With nothing selected: element/flow/problem counts and the keyboard shortcuts. |
| **Status bar** | *Draft · kept in this browser* (changed since opened or deployed), *In sync with vN*, element and flow counts, pointer coordinates, zoom. |

Drag the left edge of the **Inspector** to change its width. The width stays the same when you select
another element or switch diagram tabs within the editor. It is limited to 280–640 pixels and further
restricted on smaller windows to leave room for the diagram. You can also focus the divider and use
**Left/Right** arrow keys to adjust it, **Home** for the minimum or **End** for the maximum. Resizing does
not change the BPMN model. The divider is hidden in the mobile, stacked layout.

To give the diagram more room, hide either side panel with the arrow button at its top; a narrow rail stays
at the edge of the window, and clicking it brings the panel back. Panels stay hidden when you switch diagram
tabs. The **Inspector** comes back on its own when it is needed: in **Simulation** and **History**, when you
open the AI assistant, and on **Open properties** (`Ctrl I`). Reloading the page shows both panels again.

An empty diagram shows an *Empty process* card with **Add start event** and **Import .bpmn**. If the
connection to the server drops, a *No connection to the server* dialog shows the retry countdown; your
open tabs are kept in the browser. On screens narrower than 768px the editor is view-only (browse,
simulate, compare); edit on a wider screen.

The validation hints catch common modelling mistakes while you draw — a process without a start event, a
gateway branch with no condition that isn't the default flow, a timer/message/signal without a definition,
a call activity without a process key (errors); unreachable steps, dead ends, empty scripts (warnings).
They don't block a deploy: the engine still validates the BPMN when you click **Deploy**, and the deploy
dialog shows the hint counts so you can double-check first. That validation compiles every condition and
script: if one does not compile, the deploy is rejected and the error banner names the flow or activity and
the parser message.

:::caution[Deploys, but the token waits]
The palette offers every BPMN element. The engine rejects at deploy most of the ones it can't run (send,
receive and business-rule tasks, message end events, a task with two outgoing flows), but a few
unsupported elements, such as an ad-hoc sub-process, are **silently dropped** with their sequence flows —
check [BPMN Support](/fleans/concepts/bpmn-support/) before you use an element. A few shapes
deploy cleanly and then simply wait, because they expect someone outside the engine:

- a plain task, a manual task, or a service task with no type waits for `POST /Execution/complete-activity`;
- a service task with a type waits for a [worker](/fleans/guides/external-workers/) of that type to connect;
- an extension element in the wrong namespace (for example a `fleans:` prefix bound to another URI) is ignored.

See [BPMN Support](/fleans/concepts/bpmn-support/) for every element and
[Instance stays Running](/fleans/reference/troubleshooting-common-issues/#instance-stays-running-the-token-doesnt-move)
for a checklist.
:::

## Input/Output mapping

Select a task, sub-process, transaction, call activity or event and the inspector shows an
**Input/Output mapping** section that writes [`fleans:ioMapping`](/fleans/concepts/activities/io-mapping/):

- **Inputs** appear only where the engine accepts them: tasks, sub-processes, transactions, call
  activities, intermediate throw events and end events. **Outputs** appear only on tasks,
  sub-processes, transactions, call activities, intermediate catch events, boundary events and start
  events. Gateways and event sub-processes have no section.
- Each row is a **source** and a **target**. A source starting with `=` is a C# expression
  (`=order.Total * 2`); any other source is a string literal. The target must be a variable name
  (`^[a-zA-Z_][a-zA-Z0-9_]*$`). A row that would be rejected at deploy shows a red hint.
- If the element already has a `zeebe:ioMapping` (for example from Camunda Modeler), new rows go into
  it with the same prefix; otherwise the editor creates `fleans:ioMapping`. Removing the last row
  removes the empty container.
- **Service tasks:** inputs declared by the selected plugin's parameter schema stay in the plugin's
  typed fields; the section lists outputs and any other inputs.
- **Call activities** have a second section, **Child process mappings**, for the call activity's own
  `fleans:inputMapping` / `fleans:outputMapping` (what crosses into and out of the child process).
  The two sections never edit each other's entries.

On the instance page the same sections are read-only.

Service tasks list plugins by [category](/fleans/concepts/custom-tasks/#categories-and-private-plugins) once
at least one plugin has a category; the rest are under *Other*. A private plugin is listed only when the task's
process is on its allow-list. If the task already uses a private plugin its process can't use, the panel warns
that deploying will be rejected.

## Context menus and shortcuts

Right-click anything on the canvas:

- **An element** — Cut, Copy, Duplicate · **Change type** (searchable list of every BPMN type the element
  can become) · **Attach boundary event** (tasks, call activities, sub-processes) · **Align** (several
  elements selected) · Add comment, Edit label, Open properties, **Simulate from here** · Delete.
- **Empty canvas** — Paste, **Paste here** (at the click point) · **Add element** at the click point ·
  Select all · Fit to screen, Zoom to 100% · **Export** as `.bpmn` or `.svg` · Show XML.
- **A sequence flow** — Set condition…, Make/unset default flow · Re-route, Edit label · Reverse direction
  (greyed out when BPMN rules forbid it, e.g. into a start event) · Delete.

The canvas is a single tab stop; once it has focus:

| Keys | Action |
|---|---|
| `Shift F10` / Menu key | Open the context menu for the selection — `↑ ↓` move, `→ ←` open/close a submenu, `Enter` runs, `Esc` closes |
| `Ctrl D` | Duplicate |
| `Ctrl X` / `Ctrl C` / `Ctrl V` | Cut / copy / paste |
| `Ctrl I` | Focus the inspector |
| `F2` | Edit the label |
| `Ctrl E` | XML mode |
| `Shift 1` | Fit to screen |
| `H` / `L` / `S` / `C` | Pan / lasso / make space / connect (bpmn-js defaults) |

On macOS use `⌘` for `Ctrl`.

## Simulation

**Simulation** (mode switch, or *Simulate from here* in an element's right-click menu) does a dry run of
the open diagram in your browser: a token walks the sequence flows, finished steps turn green, the flows
it took animate, and steps waiting for input glow amber. Nothing is deployed and scripts and conditions
are not evaluated, so where the process branches or waits, **you** decide in the right-hand panel: pick a
gateway branch, complete a user task, trigger a catch event, or fire a boundary event. Parallel gateways
wait for all their branches; expanded sub-processes run their contents. Play / pause, step, restart and
1× / 2× / 5× speed are in the bar above the canvas; the log lists every step. The diagram is read-only
while simulating — **Stop** or **Modeling** returns to editing.

## History

**History** lists the deployed versions of the tab's process and compares the tab with one of them
(by default the version the tab was opened from). Added elements get a green `+`, changed ones an amber
`~`, and the panel lists every change with old → new values (name, condition, script, timer, message,
called process, default flow, …); removed elements are listed too. **Open** opens a version in a new tab.
The diagram is read-only in this mode.

## Working together and deploying

When someone else has the same process open in the editor, their avatar appears next to the version pill,
and the element they have selected carries an "XY editing" chip. **Deploy** in the toolbar opens a dialog with a checklist: the
BPMN converts, modelling hints, whether you simulated this exact diagram, and whether a **newer version was
deployed** since you opened yours. In that case you can **Compare** with it (History mode), **Take theirs**
(open it in a tab) or **Deploy mine anyway**. Tick **Deploy disabled** to deploy without letting new
instances start — enable the process on the Workflows page once it has been reviewed. Click **Deploy** in the
dialog to deploy (**Request deployment** when deploys need approvals). After deploying, the dialog links to
the new version's instances (**View instances**).

When the cluster requires [deploy approvals](/fleans/guides/deployments/), the button reads **Request
deployment**: add a note for the reviewers and submit. Nothing deploys until enough other people approve
the request on the **Deployments** page; the dialog links to it.

The **Process assistant** card (top-right of the canvas) suggests fixes for common gaps — a user task
without an escalation timer, a path without an end event, a gateway branch without a condition or default
— and applies them in one click (Undo reverts them). It works from rules, not an AI service.
**Show** selects the referenced element, scrolls it into view and highlights its outline for three
seconds. **Later** hides just that suggestion; **Dismiss all** hides all current suggestions, including
those not yet displayed. Dismissing suggestions does not edit the diagram or disable validation, and
new suggestions for other elements can still appear.

If you don't want the card at all, click **Don't show again**. The choice is remembered in this browser
for every diagram; validation and the quick fixes under **Show problems** keep working. To get the card
back, turn on **Settings → Process assistant suggestions**.

## AI assistant

When your Fleans installation has an assistant service configured, the toolbar shows **AI assistant**.
It opens a chat in the inspector column where you describe a new process ("approval process with a 4h
escalation timer") or a change to the open one ("add a timer to the approval task"). The reply streams in
as it is written; when it contains a diagram, the editor first checks it the way a deploy would and, if it
doesn't pass, asks the assistant to fix it (up to twice). A diagram that passes is applied to the open tab
right away, which marks the tab as a draft; one that doesn't pass never changes your diagram.

- **Apply changes automatically** — on by default, and this browser remembers your choice. Turn it off to
  decide each time: every proposal then offers **Replace current**, which needs no confirmation because the
  diagram before it stays in **History**.
- **Open in new tab** — on every proposal: opens it as a new draft tab, where the chat continues.
- **Apply** — shown when a proposal is not applied, for example after an undo. If you switched to **XML**
  while the assistant was answering, the proposal waits for you here; go back to **Modeling** to apply it.
  **Simulation** and **History** replace the chat, which stops an answer in progress.

**Undo last change**, under the assistant's latest reply, brings back the diagram before it. Press it again to
keep going back. **History** in the panel lists every state of this tab, newest first, with the current one
marked: the diagram before the first change, each assistant change with your request, your own edits, and
each restore. **Restore** brings any of them back. Nothing is deleted when you do this, so you can always
return to the state you left. Edits you made by hand are saved as a **Manual edits** entry the moment the
assistant's next change, or a restore, would replace them.

History is kept per diagram tab, in this browser tab only. It survives a reload, and it's gone when you close
the browser tab or the diagram tab; it is never sent to the assistant service or to the server. Each diagram
tab keeps up to 50 entries and about 2 MB, and the panel says when the oldest have been dropped. If the browser
refuses to store more, the panel warns you and History keeps working until you reload. **Ctrl Z** works on your
edits since the last assistant change or restore; use History to go back further.

The assistant never deploys a diagram: review it, simulate it, and use **Deploy** as usual. Each tab has its
own chat. If the assistant service keeps chats, the panel shows **Chats**, **New chat** and **Delete chat**:
a tab's chat comes back after a reload, you can reopen an earlier one in any tab, and **Rename** in the list
changes a chat's title. Otherwise the chat is
kept until you reload the page (the diagrams themselves stay in the browser).

Some assistant services can also act on your projects, for example open a merge request or run a load test.
The panel then shows what the agents are doing. Before anything changes, it shows a card with what will happen and when
the request expires: **Run** goes ahead, **Cancel** refuses, and nothing runs until you press one. Long-running work gets a card with its
status, a link if the service gives one, and **Cancel job**, and the card keeps updating while the panel is open.
After a reload, jobs and the approvals the service still reports come back; an approval that is no longer open says so when you answer it.

Errors — sign-in
expired, rate limited, service unavailable, timeouts — are shown in the panel and the editor stays usable.
The chat needs **Modeling** mode, and while it is open the inspector shows it instead of the selected
element's properties; close it with **×** or the toolbar button.

The assistant is **opt-in and not part of Fleans**: an administrator points the Admin UI at a service that
implements the [assistant backend contract](/fleans/reference/assistant-backend-contract/)
(`Fleans:Assistant:Endpoint`, Helm `assistant.endpoint`). Your messages, the open diagram and the list of
registered custom-task plugins its process may use are sent to that service, and possibly on to the AI provider it uses.
Without an endpoint the button is hidden and nothing is sent.

## XML mode

**XML** in the mode switch shows the diagram's BPMN XML. Edit it and click **Apply to diagram** (or switch
back to **Modeling**) to import your changes; **Discard changes** reverts the text. While the XML has
unapplied edits, switching tabs, New Diagram, Import and Deploy are disabled so nothing gets lost. If the
XML doesn't parse, the editor stays in XML mode with the parser's error and the diagram keeps its last
good state. **Download XML** in XML mode downloads the text exactly as shown.

## Why tabs?

Most real workflows are built as a family of processes — a parent plus a handful of
called children, or a set of variants that share conventions. Jumping between them by
opening and closing the single-diagram editor page forced constant context switches
and made accidentally losing in-progress edits easy.

Tabs solve that: each diagram you open stays in a tab until you explicitly close it,
unsaved changes are flagged, and the browser warns you if you try to leave with dirty
tabs. Tabs also survive a page refresh — they are persisted to the browser's
`localStorage` (key `fleans.editor.tabs.v1`).

## How to use it

<figure class="arch-diagram" style="--arch-ratio: 580 / 718; max-width: 620px; margin-inline: auto">
  <iframe data-arch-src="/fleans/diagrams/editor-deploy.html" src="/fleans/diagrams/editor-deploy.html?embed=1" title="BPMN editor deploy sequence" loading="lazy"></iframe>
  <figcaption>Open a diagram in a tab, edit it with tabs saved to localStorage, then deploy it to create a new process version and clear the tab's dirty flag. <a href="/fleans/diagrams/editor-deploy.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

### Open a diagram

You can open a diagram in a new tab three ways:

1. **New Diagram** — button in the editor toolbar, creates a blank canvas in a fresh tab.
2. **Import BPMN** — button in the editor toolbar, opens a file picker and imports
   the selected `.bpmn` / `.xml` file into a new tab.
3. **From the Workflows list** — clicking **Edit** on a workflow row in `/workflows` opens that
   version's BPMN XML in a new tab. If the same `(processKey, version)` is already
   open, the existing tab is activated instead of duplicated.

### Switch, close, and dirty indicator

- **Click a tab** to switch to it. The editor saves the outgoing tab's XML into memory,
  then loads the incoming tab's XML.
- **Click the `×`** on a tab to close it. If the tab has unsaved changes (indicated by
  the `●` dirty dot next to the label), you'll be asked to confirm before discarding.
- **The editor never shows zero tabs** — closing the last one falls back to a fresh
  blank diagram.
- **Deploying a tab** clears its dirty flag, because the deployed XML becomes the
  new "last saved" snapshot for that tab.

### Limit

You can keep up to **10 tabs** open at once. Attempting to open an 11th shows an
error bar (*"Tab limit reached (10). Close a tab to open another."*) and is a no-op.
This cap keeps browser memory use bounded — `bpmn-js` diagrams are cheap in localStorage,
but each live in-memory tab also carries its most recent XML snapshot.

### Persistence

- Tabs are saved to `localStorage` under `fleans.editor.tabs.v1` after every mutation
  (open / close / switch / dirty flip / deploy / process-ID rename).
- On reload, the editor restores every tab with its last-known XML and re-activates
  whichever tab was active. The URL parameter (`/editor/{processKey}`) still takes
  precedence — it opens that workflow on top of the restored set (or activates it
  if already open).
- Persistence is per-browser, not per-user — tabs do **not** roam across devices.
- `beforeunload` shows the browser's standard "unsaved changes" warning whenever
  any tab is dirty.

## Diagram style

**Settings → Diagram Style** switches how the editor and the instance viewer draw diagrams:

- **Orbit** (default) — a dotted canvas with rounded task cards labelled by kind (`USER`, `SERVICE`,
  `SCRIPT`, `CALL`, …): start events green, end events red, gateways amber, timer and message events
  violet, error events red. It follows the Admin UI's light/dark setting and accent colour. In the
  instance viewer, run state is drawn as in the editor's simulation: completed steps turn green with a
  ✓ badge, the active step glows in the accent colour with a token dot, failed steps are red with a
  `!` badge and the sequence flows the run took animate.
- **Classic** — the standard bpmn-js look, tinted to match the Admin UI theme.
- **Archify** — a gridded canvas, monospace labels, and nodes coloured by kind. It follows the
  Admin UI's light/dark setting: dark slate in dark mode, near-white in light mode.

A process deployed without a diagram layout (no `<bpmndi:BPMNDiagram>`, as BPMN written by hand or
generated by code often is) is laid out automatically when the editor or the instance viewer opens it;
saving it from the editor stores that layout. If the diagram places its elements but leaves out some
sequence flows, associations or message flows, those are drawn as straight or elbow lines between
their elements (and a warning naming them goes to the browser console).

The choice is stored in your browser and applies the next time a diagram is opened.
It only affects how diagrams are displayed and is never written to the BPMN XML.

In the Archify style, node colour shows what kind of step it is:

| Colour | Elements |
|---|---|
| Cyan | User and manual tasks |
| Green | Script, service, business-rule and plain tasks |
| Violet | Subprocesses, call activities, transactions |
| Amber | Timer events |
| Orange | Message and signal events, send/receive tasks |
| Red | Error, escalation, compensation, cancel and terminate events |
| Grey | Gateways, plain start/end events, conditional and link events, data and annotations |

Run state in the instance viewer uses colours outside this table: green for a completed step, blue
for the active step, a solid red fill for a failed one, grey dashes for a cancelled one.

Next to the diagram, the instance viewer shows a **Journal** like the simulation's log: every step's
start and outcome (completed, failed with its error, cancelled), newest first, timed from the
instance's start. Click an entry to replay the diagram to that moment and select the step. Its
chevron expands the step's details: type, status, created / started / completed timestamps, the error
or cancellation reason, a link to a child instance, the conditions evaluated on its outgoing flows,
a link to its variable scope, and — for a compensable activity — its compensation status with the
variables captured when it completed.

The **Replay** bar floating over the diagram's top left plays the journal back like the simulation bar: play/pause,
step back and forward, jump to the start or back to the live state, drag the slider to any entry,
and pick a speed (1×, 2×, 5×). While replaying, the diagram shows the run as of the current entry —
which steps were done, running, failed or cancelled, and the sequence flows taken so far — and later
entries are dimmed in the journal. The path the run
took is marked on the diagram's own sequence flows.

The **Variables** panel lists the current values of every variable scope and the steps that use it;
the selected element's scope comes first and is outlined (an entry's scope link opens it there).

The **Journal**, **Variables** and element **Properties** panels each have a hide button (›) in
their header; a hidden panel leaves a slim rail at the edge — click it to bring the panel back.
Variables and Properties start hidden.

The page header shows the process's name (its BPMN `name`, else its id) with the instance's status,
state version and id; the **Refresh** button next to the id reloads the instance. The diagram fills
the window down to a status bar like the editor's: the instance's status, how many activity instances
and journal entries it has, the pointer's diagram coordinates and the zoom.

### Debug mode

The **Debug** button in the header switches the instance viewer to step through the instance's
event journal one event at a time. That journal is the record the engine itself rebuilds the instance
from. The **Debugger** panel takes the place of the Journal, Variables and Replay bar, and the URL
gets `?debug=true`, so you can share a link that opens in debug mode. With sign-in on, Debug needs the
`debugger` or `admin` [role](/fleans/reference/authorization/): without it there is no button, and a
shared link opens the normal view.

- **Steps** — every journal event, oldest first, numbered by journal version: instance started, an
  element spawned / started / completed / failed / cancelled, variables merged into a scope, a
  condition evaluated, a fork token added, a user task claimed, a compensation handler spawned, and so
  on. An event that changed variables is marked **Δn**. Click an event to go to it and select its element.
  On an instance with more than 1,001 events, the list shows the 500 events either side of the current
  one, and the slider and controls still reach them all.
- **Controls** — before the first event, previous, next, last event, and a slider. With the panel
  focused, ← and → step too. **Δ only** keeps just the events that changed a variable, and previous
  and next then jump between those events.
- **Inspector** — for the current event: its type, time and element; **Variable changes** (each
  value added, changed from → to, or removed with its scope); the elements **active at this step**;
  **Variables at this step**, the value of every scope as it was then, with the just-changed names
  highlighted; and the raw **Event payload**.

The diagram shows the instance as of the current event: which elements are done, running, failed or
cancelled, and the flows taken so far. Each state is rebuilt by replaying the journal up to that event,
so it is exactly what the engine had then. **Refresh** reads the journal again: if you are on the last
event you move to the new last event, so you can follow a running instance. Close the panel (✕) or press
**Debug** again to go back to the normal view.

Colours set on an element by another modeler (for example Camunda Modeler's colour picker) are kept
and override the scheme.

## Best practice

- Open a **parent CallActivity process and its child in separate tabs** before
  wiring `input`/`output` mappings. Swapping between tabs lets you verify both
  sides of the contract without losing either diagram.
- **Deploy before closing.** The dirty dot makes an unsaved tab obvious, but it's
  easier to never produce one — deploy a stable version as soon as you're happy
  with edits, then keep iterating.
- **Name your process ID first.** The tab label follows the process ID, so a
  meaningful ID gives you a recognizable tab without the auto-generated
  `Untitled-N` label.

## Known limitations

- bpmn-js `importXML` rebuilds the diagram-js graph each time you switch tabs.
  For moderately sized diagrams (~100 elements) the swap is imperceptible; very
  large diagrams may have a perceptible hitch. Pre-warming is out of scope for
  this release.
- Opening a **CallActivity's called process** in a new tab via double-click inside
  the editor is not yet wired up — for now, navigate back to `/workflows` and
  open the child from there. Tracked as a follow-up.
