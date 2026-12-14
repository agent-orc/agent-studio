# Hover inspector

Token, cost and decision popover for any chip (AGT-5028). The design record,
the data sources and the fields left out are in
[docs/design/README.md, "Hover inspector"](../../../../../docs/design/README.md#hover-inspector).

- `HoverInspectorDirective` (`[appHoverInspector]`) takes a target and opens
  `app-hover-inspector-popover` on hover (after a short intent delay) or
  focus. Escape closes it and returns focus to the chip. The popover is
  portaled into the body overlay root and placed by `OverlayPortalService`.
- Targets: `cardUsageTarget(task)` for a card, `{ kind: 'run', label, role, run }`
  for one run, `{ kind: 'decision', id }` for a decision record.
- `DecisionKeyChipsComponent` lists the decision record keys named in a text
  as anchors with the decision popover.
- `HoverInspectorDataService` loads each target on first open and caches it
  for the page; a failed or malformed answer is asked again next time.
- The feature depends only on the domain, core and shared layers, so any
  feature can attach the inspector without an import cycle.
