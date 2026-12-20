---
tags: [execution-and-runner, architecture, correctness, docs, decision]
taggingStatus: tagged
---

# Execution contract

AGT-5038 introduces one execution contract for every executor backend that runs
a fenced coding, review or verification attempt. It wraps the existing Task
Server attempt, lease and result envelopes and adds no new authority: the Task
Server still owns claims, fences, results and lane transitions, and the
orchestration decision library is unchanged. The decided execution platform
(AGT-4731, [execution platform](../../execution-platform/index.html), sections
Execution authority and Workloads) adds the inactive Kubernetes fixture backend in AGT-5039. It implements
this same contract.

Code: [AttemptExecutionContract.cs](../../../contracts/TaskServer.Contracts/AttemptExecutionContract.cs)
(shared types and rules), [AttemptExecutor.cs](../../../contracts/TaskServer.Contracts/AttemptExecutor.cs)
(the shared operation interface), [AttemptExecutors.cs](../../../runner/Execution/AttemptExecutors.cs)
(the host executors), [AttemptExecutionChoices.cs](../../../runner/Execution/AttemptExecutionChoices.cs)
(the choice and its pre-launch record) and
[TaskServerAttemptExecutionStore.cs](../../../task-server/TaskServerAttemptExecutionStore.cs)
(the attempt record), and [KubernetesJobExecutor.cs](../../../task-server/Execution/KubernetesJobExecutor.cs)
(the DEV fixture executor).

## Executor and capability choice

Before an attempt launches, the executor that holds its lease decides which
executor runs it and which capability admitted that choice, persists the choice
on the host and records it on the Task Server attempt record.

| Field | Meaning |
| --- | --- |
| `executor` | `process`, `container` (Docker or Podman) or `kubernetes-job` (DEV fixture) |
| `capability` | The capability that admitted the choice: `attempt-containment` for host execution, `dev-kubernetes-fixture` for the operator fixture |
| `capabilityIdentity` | The capability identity: `process`, `container`, `refuse` or `kata` for the fixture |
| `enforced` | Whether the capability was a claim requirement on this host (SM-11 contained default) |
| `reason` | The host's containment reason, evidence only |
| `chosenAt` | When the host chose, evidence only |
| `image` | The pinned image for the container and Kubernetes executors |

The binding fields are `executor`, `capability`, `capabilityIdentity`,
`enforced` and `image`. `reason` and `chosenAt` never make two choices differ.

Which executor each route chooses today:

| Route | Executor | Where it records |
| --- | --- | --- |
| Coding daemon (detached CLI worker) | `process` in every containment mode; the containment verdict is the capability identity | `RemoteTaskRunner`, after the worker-launch lease renewal and before the detached worker starts |
| Review daemon (detached review worker) | `process`, as for coding | `RemoteReviewExecutor`, before the detached review worker starts |
| Verification (gate daemon commands) | `process` | `RemoteGateDaemon`, before the attempt enters `materializing` |
| `agent-host work-container run` | `container` with the pinned image | before the work container is created |
| `task-server kubernetes-fixture` | `kubernetes-job` with a pinned image and `kata` | in the fixture ledger before creating the Job |

The detached coding and review workers stay processes until provider attempt
tokens exist (SM-11); the choice records that truth next to the containment
capability that admitted the claim.

### Attempt record field

The choice is one optional field, `execution`, on the existing attempt records.
No other field changes.

| Attempt | Record | Read |
| --- | --- | --- |
| Coding | `RunDto.Execution` | `GET /api/v1/projects/{projectId}/tasks/{taskIdentity}/attempts` |
| Review | `ReviewAttemptDto.Execution` | `GET /api/v1/reviews/attempts/{attemptId}` |
| Verification | `GateAttempt.Execution` | `GET /api/v1/gates/subjects/{subjectId}` |

`execution` holds `leaseId`, `fence`, `choice` and `recordedAt`. It is stored in
the nullable column `execution_choice_json` of `runs`, `review_attempts` and
`gate_attempts`. Attempts recorded before AGT-5038, and records serialized
without the field, load with `execution` null.

### Recording the choice

| Route | Attempt |
| --- | --- |
| `POST /api/v1/runs/{runId}/execution-choice` | Coding |
| `POST /api/v1/reviews/attempts/{attemptId}/execution-choice` | Review |
| `POST /api/v1/gates/attempts/{attemptId}/execution-choice` | Verification |

Body: `AttemptExecutionChoiceRequest(executorId, instanceId, leaseId, fence, choice)`.
Response: `AttemptExecutionChoiceReceipt(attemptId, role, execution, replay)`.
A Runner principal may record only for its own executor id. The routes are
execution routes on the `start` admission path, so the public demo profile
denies them.

| Case | Answer |
| --- | --- |
| First choice for a live lease | 200, `replay` false |
| Same binding again for the same lease and fence (a lost reply) | 200, `replay` true, the stored record unchanged |
| Another binding for the same fence | 409 `execution-choice-conflict` |
| Lease, fence, executor or instance differs from the attempt authority, or the lease is no longer live for a first choice | 409 `stale-fence` |
| Unknown attempt | 404 `not-found` |
| Principal is another runner | 403 `runner-identity-mismatch` |

A higher fence (a takeover) records its own choice; the lower fence can no
longer write.

### Host side

The host persists the choice in `$RUNNER_STATE_DIR/execution-choices/<role>-<attempt>-f<fence>.json`
before it calls the Task Server. A daemon that restarts before launch reads
that file instead of deciding again, so its repeated record is a replay even if
the host configuration changed meanwhile. Files older than 14 days are removed
when a new choice is written.

| Task Server answer | Host behaviour |
| --- | --- |
| Recorded or replayed | Launch |
| Transient failure (network, timeout, 5xx) | Retry, three attempts in total |
| Definitive refusal (403, 404 `not-found`, 409) | Do not launch; coding releases through its prelaunch authority path, review and verification report an infrastructure failure under their lease |
| Route not mapped (an older Task Server or the monolith) | Log once per attempt, launch |
| Any other failure after the retries | Log, launch with the host-persisted choice; the record then shows no choice, like an older record |

The choice is evidence beside the lease, not authority, so only a refusal of
the attempt authority stops a launch. The legacy monolith lease path has no
attempt record for the choice and skips the call.

## Operations

`IAttemptExecutor` ([AttemptExecutor.cs](../../../contracts/TaskServer.Contracts/AttemptExecutor.cs))
keys every operation by `AttemptExecutionKey(attemptId, leaseId, fence)`.

| Operation | Contract |
| --- | --- |
| Submit | Persists the choice in the host ledger, then starts the backend. The same attempt and fence again returns the recorded state and never launches twice. A higher fence takes over and stops the older run. A lower fence, or the same fence with another lease, is `StaleFence`; another binding for the same fence is `ChoiceConflict`; a choice for another executor is `ExecutorUnavailable`. |
| Lookup | Returns the state, the choice (null for an entry written before the choice existed) and the reason. A submitted or running entry that no live backend owns becomes `Lost`. Kubernetes reconciles the surviving Job after controller restart. |
| Cancel | Moves a submitted, running or exited attempt to `Cancelled` and returns after the backend run has stopped and cleaned up. Cancelling a collected or terminal attempt changes nothing. A cancelled run never reports a result, even when its backend finishes late. |
| Collect result | Null while the attempt runs. After exit it moves the attempt to `Collected` and returns outcome, exit code, payload and digest. Collecting again, also after a restart, returns the same digest. A cancelled or lost attempt has no result (`ResultMissing`). |
| Acknowledge | Confirms the collected result by digest and moves the attempt to `Acknowledged`. Repeating it with the same digest is idempotent; another digest is `ResultConflict`; nothing collected is `ResultMissing`. |

The executor ledger lives in its state directory, one entry per attempt
and one payload per fence. The payload is written before the entry names its
digest, and every write replaces the file atomically.

## States

```text
 Submitted --> Running --> Exited --> Collected --> Acknowledged
     |            |          |
     |            |          +--> Cancelled
     +------------+--> Cancelled
     +------------+--> Lost
```

| State | Meaning | Terminal |
| --- | --- | --- |
| `Submitted` | Choice persisted, backend starting | no |
| `Running` | Backend running for this fence | no |
| `Exited` | Backend finished, result stored | no |
| `Collected` | Caller took the result | no |
| `Acknowledged` | Caller confirmed the result | yes |
| `Cancelled` | Cancelled or superseded before collection | yes |
| `Lost` | No live executor owns the run, or the backend failed without a result; an infrastructure outcome for the existing decision and replay rules | yes |

## Error classes

| Class | Code | When |
| --- | --- | --- |
| `StaleFence` | `stale-fence` | A lower fence, or the same fence with another lease |
| `ChoiceConflict` | `execution-choice-conflict` | Another executor or capability binding for a fence that already chose |
| `UnknownAttempt` | `unknown-attempt` | No entry for the attempt, or a fence higher than the recorded one |
| `ResultMissing` | `result-missing` | A cancelled or lost attempt, an unreadable payload, or acknowledgement before collection |
| `ResultConflict` | `result-conflict` | Another digest than the recorded one, or a stored payload that no longer matches its digest |
| `ExecutorUnavailable` | `executor-unavailable` | The choice names another executor than the one asked to run it |

## Implementations

| Executor | Backend | Used by |
| --- | --- | --- |
| `ProcessAttemptExecutor` | `WorkProcessExecutor`: a bounded process tree (Linux process group or cgroup, Windows Job Object) | The process baseline of `agent-host work-container proof` |
| `ContainerAttemptExecutor` | `WorkContainerExecutor`: one fresh Docker or Podman work container per attempt; its receipt is the result payload | `agent-host work-container run` |
| `KubernetesJobExecutor` | One finite restricted Job in `studio-dev-jobs`, with a fixed fixture command and per-Pod start grant | Explicit `task-server kubernetes-fixture` operator command |

`agent-host work-container run` keeps its receipt output and exit codes. Two
differences follow from the contract: running the same attempt file again for
the same fence prints the recorded receipt (or the lost state) instead of
starting a second container, and a host stop prints the durable receipt of the
stopped container after cancellation.

The coding, review and verification daemons keep their existing detached
worker and command paths; they record the choice before launch as described
above. Moving their launch, reattachment and result collection behind the
contract, with dispatch by recorded choice, belongs to the follow-up card
"Run review, integration and coding attempts as Jobs".

## Kubernetes fixture (AGT-5039)

The fixture command uses a synthetic verification attempt (`attempt-id`, lease
`dev-fixture-lease`, fence `1`) and its own durable state directory. The regular
Task Server host starts no Job controller. The adapter uses the existing
`Lost` infrastructure outcome for scheduler, admission and runtime failures.
The existing orchestration decision boundary owns retry admission and a caller
must supply a higher fence for a new attempt. The fixture command itself runs
one attempt. See the [DEV install runbook](../../operations/agt-dev/install.md#12-run-the-dev-kubernetes-fixture)
for the explicit command and permission setup.

- Submit persists the choice, deterministic name (derived from attempt and
  fence), callback URL, token and creation intent before calling Kubernetes.
  The Job and Pod carry `studio.agent/attempt-id`. A label lookup precedes
  each create and validates the name, lease, fence, binding digest and any
  recorded Job UID. The binding includes the pinned image, runtime class,
  callback URL and fixture grant token. A conflicting binding refuses the
  operation. An uncertain absent create holds a 30-second request window
  (the create request has a 10-second API deadline) before resubmission or
  confirmation of cancellation.
- The Kubernetes API reads the Pod owner Job UID and Pod UID. The fixture
  starts by posting its downward-API Pod UID to the controller's `/start`
  callback with the per-fence bearer token. A successful response follows
  the durable grant write. Repeating the request with the same token and
  Pod UID replays the grant. Another Pod UID is refused even if the Job
  controller starts a replacement. The trusted fixture then prints
  `studio-fixture-ok:<pod-uid>` and exits; only a successful granted Pod of
  the sealed Job can supply that result.
- The fixture has a 60-second scheduling/start-grant deadline and a
  180-second active deadline. Eviction, lost node, invalid runtime class,
  failed Job or missing granted Pod settle as `Lost`. When runtime admission
  prevents any Pod from being created, the scheduling deadline settles the
  attempt. An API outage leaves the state `Submitted` or `Running` with
  reason `kubernetes-api-uncertain`; recovery rechecks the label even after
  a deadline, and can recover a completed result.
- Cancellation records intent before a UID-preconditioned foreground
  deletion and confirms `Cancelled` after the Job and its Pods are absent.
  An interrupted deletion leaves cancellation pending and forbids new grants
  or collection. A higher fence completes old-resource cleanup first;
  a collected old result requires acknowledgement before takeover.
- A successful result is staged in a per-fence `.result` file before the
  ledger records its SHA-256 digest and `Exited`. Collection and
  acknowledgement use the existing states and errors. Acknowledgement is
  persisted before foreground deletion. If the delete reply is lost,
  repeating acknowledgement finishes cleanup without changing the result.
  Cancelling a terminal `Lost`, `Cancelled` or `Acknowledged` fixture also
  resumes unfinished cleanup while preserving its terminal state.
- The fixture ledger uses `<sha256(attempt-id)>.json` and
  `<deterministic-job-name>.result` in the operator's state directory. A
  single controller holds `controller.lock`. Entries without the choice or
  fixture binding load as `Lost` when active. The ledger contains the scoped
  fixture grant token and must stay in the operator's protected directory.

## Conformance

`AttemptExecutorConformanceTests` (runner.Tests) runs every case against all three
executors: the normal path to acknowledgement, a lost submit reply, a restart
with a lost and a finished attempt, duplicate results across restarts,
cancellation, ledger entries written without a choice, and a choice for another
executor. `KubernetesJobExecutorTests` additionally exercises the production
REST transport over a fake Kubernetes API, including uncertain create,
controller restart, duplicate Pod grants, deadlines, failure mapping,
foreground cleanup and the rendered Pod. `AttemptExecutionChoiceRecorderTests` covers the host record (lost
reply, restart, older Task Server, refusals) and `AttemptExecutionChoiceTests`
(task-server.Tests) covers the attempt record for coding, review and
verification, including records from before the field existed.

## Not in this contract

- Dispatch of real coding, review, integration, release and post-merge attempts
  to Kubernetes and production activation.
- Runtime and node cost measurements: card "Qualify runtime and node costs".
