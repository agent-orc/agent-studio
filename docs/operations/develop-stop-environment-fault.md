# Develop stop from an environment fault

A post-merge check that ran outside the project's reference test envelope can
go red for reasons that have nothing to do with the merged code. Before
AGT-4760 such a run stopped develop, and only repair cards could integrate
until someone lifted the stop by hand. This runbook covers how to recognise the
case and what the Owner does. The incident it comes from: on 6 December 2026 at
20:55 UTC the coding host `kori-coding` took the post-merge check of PROJ-002
without a delegated cgroup subtree, the envelope canary failed, and develop
stayed stopped.

## How Studio prevents it now

- **No execution without the envelope.** A coding host reports the envelope
  its post-merge commands get in the detail of its `coding:post-merge`
  capability (`test-envelope=worker`, `test-envelope=unavailable` or
  `test-envelope=none`). A host that reports `unavailable` only observes
  windows and places them on gate hosts; the claim route gives it no execution
  grant. An older runner that does not report the detail is judged by its
  latest receipt in the project: a receipt with `cgroupKind: unavailable`
  keeps it out until it reports a usable envelope.
- **Red without the envelope is inconclusive.** The receipt route stores a red
  receipt whose envelope has `cgroupKind: unavailable`, or whose envelope
  canary (`TestEnvelopeCanaryTests`) failed, as `inconclusive` with the reason
  `Environment fault: ...`. Triage then classifies its tests as environment or
  inconclusive, attributes no merge and never stops the line.
- **Honest stop text.** A line stop says "in the reference envelope" only when
  the receipt confirmed the reference envelope.

## How to recognise it

Any of these on the current stop:

1. The stop text (`lineStop` in `GET /api/develop-states`, or `LineStop` in
   `GET /api/runner/post-merge/projects/<project>`) names
   `TestEnvelopeCanaryTests`, or a build, prepare or base test that cannot fail
   from the merged change.
2. The red receipt behind the stop has `envelope.cgroupKind` `unavailable`, a
   `processorCount` that differs from the project's envelope, or
   `envelopeCanaryPassed: false`. Read it in
   `GET /api/runner/post-merge/projects/<project>` under `runs`.
3. The receipt's `executionHost` is a host whose `coding:post-merge` capability
   reports `test-envelope=unavailable`, or a host on an older runner image.
4. No new post-merge run follows the red one, because the tip already has a
   receipt and no eligible host is connected (`closedWindow.reason`
   `no connected execution host`).

After two hours of a stopped line, Needs you shows one item for the current
incident, titled "develop red for two hours" or "Develop stopped for two
hours". It lists the options revert, keep fixing forward, switch to strict and
"lift the develop stop as an environment fault". When the red receipt lacks the
envelope or its canary failed, the lift is the recommended option. Open typed
incidents and older questions no longer hide this item.

## What the Owner does

1. Confirm the evidence above. If the failure can be explained by a merge, do
   not lift; keep the repair or revert instead.
2. In Needs you, open the item and choose **Lift develop stop: environment
   fault**. Write the reason (for example "kori-coding ran without the
   reference envelope; canary red") and verify your second factor.
3. Studio then, in one step:
   - records the lift (actor, approving Owner, reason, run, tip and the stop
     text) in `stopLifts` of the post-merge state, the incident decision
     journal and the operator audit stream (`post-merge.stop-lift`),
   - keeps the red receipt unchanged as evidence and marks it as the
     environment fault (`inconclusiveRunId`),
   - resolves the incidents that sustained the stop or came from that run and
     archives their repair cards that never ran (a card the lane guard keeps,
     for example one waiting for integration, stays where it is),
   - clears the stop (`developState` becomes `inconclusive`), and
   - requests a fresh post-merge run of the current tip (`freshRun`). An
     eligible host runs that tip again even though it already has a receipt;
     the first measurement started after the request answers it.
4. Watch the fresh run. Green clears develop. A real failure stops the line
   again, now with envelope evidence.

The button calls `POST /api/projects/<project>/develop-check/lift-environment-stop`
with the body `{"reason": "...", "runId": null}` from the Owner's Studio session;
the route consumes a step-up verified for this request (action
`develop-stop.lift`) in the last five minutes. `runId` is
optional and defaults to the latest red receipt. A lift
of an older red receipt answers `409 newer-red-receipt`; without a stop the
answer is `409 develop-not-stopped`.

## What the operator does

An operator token alone cannot lift. `studio-op` opens an approval request for
the Owner instead:

```sh
studio-op post-merge lift-stop --project PROJ-002 --reason "kori-coding ran without the reference envelope; canary red"
# exit 12: the Owner decides approval request <id> in Studio
studio-op post-merge lift-stop --project PROJ-002 --reason "kori-coding ran without the reference envelope; canary red" --approval <id>
```

Repeat exactly the same command with `--approval` once the Owner approved it;
the approval binds the exact request. To measure the current tip again without
lifting anything (for example after a host was repaired), an operator or the
Owner asks for a fresh run:

```sh
studio-op post-merge run-again --project PROJ-002 --reason "Measure the tip on the repaired gate host"
```

Then log what happened:
`studio-op log append --kind did --project PROJ-002 --text "Develop stop lifted as environment fault (run <id>); fresh run requested."`

## Fix the host

Lifting the stop does not repair the host. A coding host that reports
`test-envelope=unavailable` needs a delegated cgroup subtree for its service
(see the shared test envelope in
[pipeline.md](../system/domains/pipeline.md#shared-test-envelope-rt-6) and the
[Linux runner host runbook](setup/linux-runner-host.md)), or post-merge
disabled (`RUNNER_POST_MERGE_ENABLED=false`) until it has one.
