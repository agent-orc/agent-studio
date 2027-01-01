# Contracts

Durable contracts that code, CLIs, and agents must respect.

| File | Contract |
|---|---|
| [studio-board.md](studio-board.md) | Board lane totals, progressive loading, and delivery card lookups. |
| [studio-releases.md](studio-releases.md) | Studio release ancestry, revision observations and card live state. |
| [product-state.md](product-state.md) | Product state of cards, documents and repository files (planned, on develop, released, live), `GET /api/product-state`, the deploy release to product version mapping and the shared badge. |
| [agent-task.md](agent-task.md) | App-owned task lifecycle boundary copied into watched targets. |
| [agent-contract-pattern.md](agent-contract-pattern.md) | Contract-bounded agent pattern and self-heal limits. |
| [filesystem.md](filesystem.md) | Job-folder layout, lane catalog, and on-disk shape. |
| [protocol-style.md](protocol-style.md) | `status.md`, activity markers, attachments, results, and image retention. |
| [run-outcome.md](run-outcome.md) | Post-run classification shared by lane routing and UI surfacing. |
| [review-plane.md](review-plane.md) | Review Plane claim/report/replay endpoints: two-phase report hand-off, idempotent replay, and stale-lease claim requeue. |
| [deploy-host-api.md](deploy-host-api.md) | Deploy host claim, lease-bound step log and report routes, snapshot payload, and secret resolution. |
| [host-enrollment-api.md](host-enrollment-api.md) | Host enrollment request, Owner approval, and one-time credential redemption. |
| [remote-run-result.md](remote-run-result.md) | Immutable infrastructure scenario result assembled from authoritative Task Server and Runner evidence. |
| [ui-task-pipeline.md](ui-task-pipeline.md) | Iterative UI routing, per-iteration visual evidence, cap, and Part 2 Human Gate marker. |
| [loop-inventory.md](loop-inventory.md) | Re-entry, retry, and loop breaker registry. |
| [code-patterns.md](code-patterns.md) | Code-pattern drift watchlist read by analysis services. |
| [runtime-prompts.md](runtime-prompts.md) | Runtime prompt precedence, review companions, project override comparison, call telemetry, and cost boundaries. |
| [wiki-tree.md](wiki-tree.md) | Wiki physical docs tree, mutation, rendering, and history contract. |
| [operations-backchannel.md](operations-backchannel.md) | Service principals, outbound agents, task permits and one-box parity gates. |
| [operator-api.md](operator-api.md) | Operator section of the API reference: continue with the card's result ref, the batch isolation guard, requeue and eject. |
| [model-selection-api.md](model-selection-api.md) | Selection ledger read, active, effective, and runner-scoped ingestion routes. |
