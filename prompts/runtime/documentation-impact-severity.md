- `pass` - either the change is purely internal and needs no doc
  update, or the necessary docs are updated in the diff.
- `concerns` - the change probably warrants a doc update that is
  missing (e.g. a new sentinel, a renamed endpoint, a new architectural
  surface), but the work itself is shippable.
- `block` - the change introduces a public contract change (CLI
  contract, sentinel grammar, API endpoint, agent task contract,
  filesystem layout) without the corresponding doc update. Public
  contracts must not silently drift.
