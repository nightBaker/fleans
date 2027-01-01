---
title: Choosing a Task Type and Gateway
description: Two decision tables — which task type runs a step (plain, script, user, service), and which gateway splits or joins the flow (exclusive, parallel, inclusive, event-based, complex).
---

Most modelling questions come down to two choices: **who does the work in a step**, and **how the
flow splits and joins**. The tables below answer both and link to the page that covers each element
in full. Every element listed here is supported; the [BPMN Support](/fleans/concepts/bpmn-support/)
matrix lists the rest, including the task types rejected at deploy.

## Which task type?

Ask who finishes the step and how long it takes.

| The step is done by… | Use | How it completes |
|---|---|---|
| A short calculation on workflow variables (set a flag, add up a total) | [Script task](/fleans/concepts/activities/tasks/#script-task) (`scriptFormat="csharp"`) | The engine runs it and moves on at once. A script that throws fails the task. |
| A JavaScript (or other non-C#) script | [Script task](/fleans/concepts/activities/tasks/#other-script-languages) with that `scriptFormat` | A worker plugin runs it outside the engine. |
| Code you own: calling an API, charging a card, sending an email | [Service task with a `type`](/fleans/guides/external-workers/) | The engine pushes it to a worker connected over gRPC, which reports success or failure. Retries and timeouts are your worker's and your model's business — see [Error Handling](/fleans/guides/error-handling/#retries). |
| A ready-made integration (REST call, Camunda external-task client, JavaScript) | Service task with the plugin's `type` | The [fleans-plugins](/fleans/concepts/custom-tasks/#ready-made-plugins-fleans-plugins) image runs it. |
| A person: approve, review, fill in data | [User task](/fleans/guides/user-tasks/) | Someone claims and completes it over REST or in the admin UI. |
| A system that reports back later over REST, with no gRPC worker | [Plain task](/fleans/concepts/activities/tasks/#plain-task) or a service task without a `type` | It waits until something calls `POST /Execution/complete-activity`. |
| An event from outside (a payment arrived, a document was signed) | Not a task: a [message catch event](/fleans/guides/message-correlation/) | Waits until a message with the matching correlation value is sent. |
| A whole sub-flow, reused or repeated | [Call activity or sub-process](/fleans/guides/call-activities-and-subprocesses/), or [multi-instance](/fleans/guides/multi-instance-activities/) for one step per item of a list | Ends when the inner flow ends. |

Rules of thumb:

- **Script tasks are for glue, not for I/O.** A script is a list of C# expressions that runs inside
  the engine with a 10-second limit; anything that talks to another system belongs in a service
  task.
- **Prefer a typed service task over a plain task** when you write the code that does the work:
  the engine hands the work out and tracks it, so your service does not have to learn instance and
  activity ids from somewhere else.
- **Use a user task only when a person decides.** A step a person merely triggers in another system
  is usually a message catch event.

## Which gateway?

A gateway is the only element that may split or join the flow — a task with two outgoing flows is
rejected at deploy. Ask how many of the outgoing paths should run.

| You want… | Use | Split | Join |
|---|---|---|---|
| Exactly one path, chosen by data (approve or reject) | [Exclusive gateway](/fleans/guides/gateways-and-conditions/#exclusive-gateway--pick-one-path) | The first condition that is true, in BPMN order; the default flow if none is. | Passes each token straight through. |
| Every path, at the same time (ship and invoice) | [Parallel gateway](/fleans/guides/gateways-and-conditions/#parallel-gateway--all-paths-then-wait-for-all) | All outgoing flows, no conditions. | Waits for a token on every incoming flow. |
| Every path whose condition holds (notify by email and/or SMS) | [Inclusive gateway](/fleans/guides/gateways-and-conditions/#inclusive-gateway--every-path-whose-condition-holds) | Each flow whose condition is true; the default flow if none is. | Waits for every token still on its way. |
| One path, chosen by whichever event comes first (reply or timeout) | [Event-based gateway](/fleans/guides/gateways-and-conditions/#event-based-gateway--whichever-event-comes-first) | Each outgoing flow leads to a catch event; the first to fire wins and the others are cancelled. | — |
| A join that continues before all branches arrive (2 of 3 approvals) | [Complex gateway](/fleans/guides/gateways-and-conditions/#complex-gateway--continue-after-n-of-m) | Conditional outgoing flows. | Continues when its `activationCondition` holds. |

Rules of thumb:

- **Join with the same kind of gateway you split with.** A parallel split joined by an exclusive
  gateway lets every branch through on its own, so the steps after the join run more than once.
- **Keep exclusive conditions mutually exclusive** and give the gateway a default flow; otherwise a
  token that matches nothing fails the gateway, and the instance with it unless an error boundary
  catches it.
- **Waiting is not a gateway's job.** To wait for a time, use a [timer](/fleans/guides/gateways-and-conditions/#timers);
  to wait for an outside event, use a message or [signal](/fleans/guides/gateways-and-conditions/#signals)
  catch event. Put an event-based gateway in front only when several of them race.

## See also

- [Tasks](/fleans/concepts/activities/tasks/) — every task type with its BPMN XML.
- [Gateways, Timers and Signals](/fleans/guides/gateways-and-conditions/) — conditions, default
  flows and examples.
- [Error Handling](/fleans/guides/error-handling/) — boundary events, retries and compensation.
