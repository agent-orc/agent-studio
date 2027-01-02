---
name: operator-cards
description: Operator package for card work - archive cards, prepare cards and follow-up rounds, Owner-confirmed override batches, and triage and throughput rules.
trigger: user
mutates_code: false
mutates_queue: true
---

# Skill: Operator card work

Operator package for card work: archive cards, prepare cards and follow-up rounds, Owner-confirmed override batches, and triage and throughput rules. Read the [operator core](../operator/SKILL.md) first; it holds when to invoke, the package overview and the watch loop.

## Archive cards

Archiving is routine for the operator role and not an Owner matter (Owner
decisions 06.12.2026 and 02.01.2027). Archive any card directly, also with
unintegrated delivery, with one reason line:
`studio-op archive KEY... --reason "<why>"`. Only when the Owner raised the
level of `card.archive-override` does a card with unintegrated delivery come
back as `archive-needs-owner`; for a Completed card Studio has then already put
the request on the card, so tell the Owner and do not retry. Use the batch below
only when the Owner asks for archive overrides in one dialog. See
[studio-op Archive](../../../docs/operations/setup/studio-op.md#archive).

## Prepare cards and follow-up rounds

- Put questions for the Owner in chat, a decision card, or a Dossier with
  `data-decision-id` blocks. A question on a Ready card can be claimed before
  the Owner can see the options or act (AGT-2795).
- Give changed scope a new card linked with `supersedes` or `relatedTo`. A card
  shows the latest attempt, so repurposing it in flight hides the original
  delivery. If a delivery missed only a guard such as a route or bundle budget,
  build the next round on that result (AGT-2795).
- Name sibling cards by key in the brief, with a key, mode, delivery and order
  table for a family. References drive scheduling and review while the agent
  receives the brief and enrichment. Give concept cards that share a decision
  an explicit sequence. An edit recorded after pickup may only appear in the
  brief difference record for that run (AGT-3954).
- Tell a follow-up to preserve the runner's integration-branch merge. It is the
  fence base for commit attribution after publication. For example, “The runner
  already merged the current integration branch into your branch. Build on that
  merge and preserve its history.” See the conflict case below (AGT-3779,
  AGT-3789).
- Ask a conflict round to fetch and merge the project's integration branch with
  a merge commit and preserve the delivery commits. The runner can abort a
  conflicting merge and log `worktree-continuation-merge-deferred`. If a
  redelivery contains only the merge and attribution fails with
  `rebase-attribution-failed`, ask for fresh linear delivery commits on the
  remote integration branch (AGT-4695).
- Change the round after two identical failures. For a repeated block, quote
  the finding as the sole goal and ask for a regression test first. For a
  repeated merge conflict, use a conflict round and promote it in Ready after
  checking its lane. On the third failure, create a diagnosis card on a
  stronger model (AGT-4011, AGT-3862, AGT-2880, AGT-2954).
- Choose the model for the uncertainty of the work. Use cheaper models and
  lower thinking levels for small local changes, a strong model at high for
  weak reproductions or architecture, and independent review and gates for
  critical changes. Switch the model when the agent repeats a failure.
- Resolve a dependency park with `studio-op depends <key> <dep>...` and a
  round to read the merged contracts and build on them. A demand to deliver
  before the dependencies merge can force an incomplete implementation
  (AGT-2938).
- Describe shared-host load as load from parallel test processes. Review
  briefs for synthetic stress instructions before offering them because CPU
  burners can starve other runs (AGT-3471, AGT-3472).
- Ask for paired performance runs and a 95 % interval on a shared host
  (for example 15 pairs). Shared-host load varies between runs. If three
  rounds miss the target, log a decision for the Owner (AGT-3534, AGT-3535).
- Include data the card agent cannot read in the prompt file. Use
  `studio-op get` for the relevant facts if the card agent receives HTTP 401
  on the Task Server route (AGT-3758).

## Owner-confirmed override batches

When the Owner asks for override acceptances or archive overrides, read
[Confirm a batch in Needs you (ES-8)](../../../docs/operations/setup/operator-agent.md#confirm-a-batch-in-needs-you-es-8)
for the item schema, qualification rules and results. A token or a session
submits batches; no elevated class is needed (Owner decision 06.12.2026). Submit up to
25 items with a written reason per card using
`studio-op accept --batch items.json --source owner-chat` or
`studio-op archive --batch items.json --source owner-chat`; add `--no-wait`
to return right after the first line (batch id and link). Acceptances also
carry the review's reservation in one line. Set `--source` to the actual
instruction source.

Give the Owner the confirmation link printed by the CLI. The Owner selects
items in Needs you and confirms once: with a click at level `free` or `click`
(the defaults for overrides), with a passkey or authenticator step-up at
`second-factor`; never confirm on their behalf. The CLI waits for Studio's per-item results.
Read and log those results: deselected, changed and nonqualifying items do not
execute, and rejection or the 30-minute lapse executes nothing. After an
interruption, inspect the batch result and card timelines before submitting
again; never replay moves yourself. Ordinary green acceptance keeps the
existing `studio-op accept <card>` path.

## Triage and throughput

- Prove each claiming host accepts the model before changing a step route.
  A successful route write only records the configuration. Check host
  acceptance or an exit-zero step with the requested
  `report.commands[].model` in the settlement. Use `studio-op routing
  set-step`, read the canary receipt before extending the change, then check
  the Task Server log for `review-claim-unclaimable` after about ten minutes.
  For a stranded card, repair the route and submit the same delivery in a
  fresh round (AGT-4499).
- Use a round quoting the aspect report to repair a failed delivery.
  `POST /api/tasks/{key}/code-review` produces a local ad-hoc verdict,
  starts no remote attempt, and is cancelled with the request.
- Wait for an active review decision to finish applying before sending a fix
  round or moving the card. Check the decision and `waitingForEngineDecision`
  first because an overlapping round can still contend with the disposition
  of the old delivery. Stale applications have recovery paths (AGT-3281,
  AGT-4700, AGT-4701).
- Check `studio-op triage` before moving or continuing an Auto Review card.
  Wait for the batch to publish or release it. Moving a member out can
  abandon the batch and a new delivery can supersede its gate. Use a short
  continue to produce a fresh delivery after release, since a lane move alone
  does not create a review attempt or batch admission (AGT-3609, AGT-3612).
- Inspect a stuck delivery's diff against the integration branch, excluding
  `results/` and `logs/`, before choosing recovery. Verify empty diffs as
  superseded. Treat widespread diffs as a divergence signal (operator example
  from 26.07.2026: 15 or more folders) and confirm before archiving. Recover
  concentrated work card by card with the usual Git approval.
- Keep the watcher read-only for service restarts. Read the stall's `cause`
  and restart only for a confirmed claim outage at an idle integration point,
  since restarting can strand waiting deliveries (AGT-4693, AGT-4573).
- Free blocked dependency heads before offering more implementation work.
  Check `studio-op deps ready` because an escalated head holds the chain. Use
  read-only audits or `results/` prototypes while review and integration are
  saturated (measured 26 and 27.11.2026: 15 or more waiting cards, with
  implementation work resuming when merges took under ten minutes).
- Check claimable Ready work before pausing the operator session. Use
  `studio-op ready`, `studio-op deps ready` and `studio-op why <card>` because
  the Ready total includes work that cannot claim.
- Read refused acceptances in Human Review before deploying. Open repair
  cards for outstanding bugs and branch failures because a pre-existing
  failure on the integration branch can still block the release gate
  (AGT-3717, AGT-2786).
