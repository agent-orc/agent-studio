# Companion PWA (placeholder)

This folder is a deliberate placeholder. The PWA is the next deliverable in the companion-app rollout; it is not implemented yet.

When implemented it will be:

- A small Angular 21 standalone app, separate from `frontend/`.
- Read endpoint: `GET <relay>/state`.
- Write endpoints: `POST <relay>/commands`.
- Auth: bearer token entered on first launch and stored in localStorage.
- One dashboard screen (pipeline + tokens + open decisions) plus a decision-answer modal and a new-task form.

The contract it must satisfy lives in [`docs/concepts/companion-app-design.md`](../../docs/concepts/companion-app-design.md). [ADR-0018](../../docs/system/architecture/decisions/adr-archive.md) holds the architecture decision.

The relay remains available as reference code and can be exercised with `curl`. The backend sync service and its settings have been removed.
