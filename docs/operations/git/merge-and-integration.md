# Merge and integration

## Linked conflict ownership

The source card and its linked repair share a conflict record for the same
reviewed delivery, target branch, and conflict tip. A runner claim acquires
ownership with the attempt and lease fence. While that owner can still resolve
or publish the delivery, the other card receives `linked-integration-conflict`
and the claim scan continues to the next eligible card.

Ownership is released when the owner completes, is archived, has recorded
integration or acceptance for the delivery, or replaces that delivery. A claim
or continuation that reads an existing stale owner applies the same check, so
conflicts recorded by earlier versions heal on the next admission. The linked
card can then claim under the usual rules. When the owner card is missing, a
claim releases its fence once the owning attempt has retired. A confirmed shared
publication still directs the source card to Human Review and remains available
for integration replay. A pending replacement with no new delivery retains its
fence.

While the source is in its own integration recovery round in Ready or Progress,
Studio defers repair-card creation. An existing repair waits with a reason that
names the source card and its recovery round. When the repair's owning attempt
has retired, Studio releases its fence so the source can acquire ownership. A
live repair attempt retains its fence until it retires or the delivery settles.

Each release is recorded on the source card's timeline as
`integration_conflict_owner_released`. The row identifies the conflict, former
owner, attempt, and release reason. A release whose timeline write was interrupted
is audited on retry using the same receipt ID.

See the [integration workflow](../../concepts/task-integration-and-merge-workflow.md)
for the gate, publication, and acceptance rules.
