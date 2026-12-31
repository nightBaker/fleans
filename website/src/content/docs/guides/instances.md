---
title: Workflows and Instances
description: Find a deployed process, start and disable it, and follow one running instance — its journal, replay, variables and debug mode.
---

The Admin UI (`http://localhost:8080` with the [Quick Start](/fleans/guides/quick-start/) bundle) shows
what is deployed and what is running. With sign-in on, a page shows only the buttons your
[role](/fleans/reference/authorization/) allows.

## Workflows page

**Workflows** lists every deployed process with its latest version; expand a row to see the older ones.
Search by process key at the top. Each row has these actions:

| Button | What it does |
|---|---|
| **Edit** | Opens that version in the [BPMN editor](/fleans/guides/editor/). |
| **Start** | Starts an instance of that version. The dialog takes a [business id](/fleans/reference/api/#business-id) and the initial variables as a JSON object. |
| **Instances** | Lists the instances of that version. |
| **Migrate** | Moves running instances of that version to another version — see [Instance Migration](/fleans/guides/instance-migration/). |
| **Promote** | Sends the version to another environment, when [environments](/fleans/guides/deployments/#environments-and-promotion) are configured. |
| **Disable** / **Enable** | Stops or allows new instances of the whole process, not of one version. Running ones continue — see [what disabling stops](/fleans/reference/api/#disabling-and-enabling-a-process). |

## Instance list

The list shows each instance's business id, status (*Pending*, *Running*, *Completed*, *Failed* or
*Cancelled*) and its created, started and completed times in UTC, newest first. Sort by any of the three
times. The rows come from the read model, which lags a running instance by a moment; **State version** is
the journal version a row reflects. **View** opens the instance.

## Instance page

The diagram shows where the instance is: completed, active, failed and cancelled steps are
[coloured](/fleans/guides/editor/#diagram-style), and the path taken is marked.

Next to the diagram, the page shows a **Journal** like the simulation's log: every step's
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

## Debug mode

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

## Custom Tasks page

**Custom Tasks** lists the task types connected workers offer, with their versions, parameters, category,
visibility and the processes allowed to use a private one. It refreshes every five seconds, so it is the
quickest check that a [worker](/fleans/guides/external-workers/) has connected.

## See also

- [Events Page](/fleans/guides/events-page/) — registered start events and waiting subscriptions.
- [Error Handling](/fleans/guides/error-handling/) — why an instance fails and how to model the recovery.
- [REST API](/fleans/reference/api/) — the same data and actions for scripts.
