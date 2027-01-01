---
title: Test a Process Before You Deploy It
description: Check a BPMN process in three steps — simulate it in the editor, validate the file with the CLI, and run it on a test environment.
---

Fleans has no unit-test framework for BPMN files. Check a process in three steps, each catching what the
previous one cannot.

## 1. Simulate it in the editor

[Simulation](/fleans/guides/editor/#simulation) moves a token through the diagram in your browser. Use it
to check the **shape** of the process: every path reaches an end, parallel branches join, each boundary
event leads somewhere. Nothing is deployed, and scripts and conditions are not evaluated: you pick the
branch yourself.

## 2. Validate the files in CI

```bash
fleans validate processes/
```

[`fleans validate`](/fleans/guides/gitops/#commands) needs no server. It checks that each file is valid XML
with one executable process and that no two files deploy the same one. It does **not** check that the engine
supports every element. Run it on every pull request.

## 3. Deploy to a test environment and run it

Only a server compiles the scripts and conditions and rejects unsupported elements, so deploy to a test
installation first; the [Quick Start](/fleans/guides/quick-start/) bundle is enough.

```bash
fleans plan processes/ --server http://localhost:8081
fleans apply processes/ --server http://localhost:8081
```

Then run each path once over the [REST API](/fleans/reference/api/):

1. Start an instance with test variables: `POST /Execution/start`.
2. Play the outside world: complete a waiting plain or service task with `POST /Execution/complete-activity`, claim
   and complete a [user task](/fleans/guides/user-tasks/) through `/UserTasks` (`complete-activity` refuses
   those), and send a message with `POST /Execution/message`. To follow an error path, fail a task with
   `POST /Execution/fail-activity`.
3. Read `GET /Instances/{id}/state` and compare the completed activities and the variables with what you
   expect. The [instance page](/fleans/guides/instances/#instance-page) shows the same on the diagram.

Connect a test worker for each service-task type, or complete those tasks over REST in its place. Timers run
in real time, so give a test version of the process short durations.

Once it works, [promote the version](/fleans/guides/deployments/#environments-and-promotion) or run
`fleans apply` against production.
