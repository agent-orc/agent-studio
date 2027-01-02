# Domain Maps

Current system-of-record maps for the major runtime domains.

| File | Owns |
|---|---|
| [runner.md](runner.md) | Pickup, CLI run loop, outcome policy, supervisor loops, recovery, and migrated attempt authority. |
| [pipeline.md](pipeline.md) | Pre/core/post steps, pipeline history, step contracts, and cost. |
| [tasks.md](tasks.md) | Job folders, lanes, API mutations, task access, review evidence, attribution, and standalone legacy migration. |
| [orchestrator.md](orchestrator.md) | Orchestrator decisions, failure interventions, attribution, feed events, and project sessions. |
| [review.md](review.md) | Remote Review subject material, aspect evidence, verdict citations, grading, and acceptance-rail behavior. |
| [frontend.md](frontend.md) | Angular surfaces, design system, polling, optimistic mutation, and Playwright proof. |
| [cli.md](cli.md) | CLI adapters, stream parsing, prompt handoff, quota probes, and models. |
| [model-routing-policy.md](model-routing-policy.md) | Canonical model and thinking-level tiers, weighted selection, correctness floors, benchmark evidence, and quota handling. |
| [areas-and-tags.md](areas-and-tags.md) | Areas, their glossaries, area and facet tags, tag storage per subject, and the area/tag filters. |
| [magazine.md](magazine.md) | Magazine articles per installation, workspace and project: revisioned store under `.magazine/`, API, `magazine.read` and `magazine.write`, audit (MAG-1). |
| [tokens.md](tokens.md) | Token aggregation domain contract and bus-backed shims. |
| [token-pricing.md](token-pricing.md) | Single per-model price table and cost derivation. |
| [code-quality.md](code-quality.md) | Code-quality measurement of a commit: size, complexity, changes, repairs, links between parts, rule findings, trend, storage and the runner schedule. |
