# Backend cut plan: data files

Measured on develop `2bc014b29da926e4125a6bbabd41f2aff954638a` on 6 December 2026.
[analysis/run.sh](../analysis/run.sh) regenerates every file; definitions are in
[analysis/README.md](../analysis/README.md).

| File | Content |
|---|---|
| `summary.json` | Headline numbers: binding quality, areas, cycles, Shared list size, change coupling, recompile model. |
| `areas.csv` | One row per area: files, lines, declared types, role, inbound and outbound files, cards of the window, cycle membership. |
| `edges.csv` | One row per area pair: referencing files, references, symbols, top-level types, internal symbols and references by use (member, static access, signature, constructor parameter, field, new, inherit, attribute, body). |
| `edge-types.csv` | One row per area pair and target type: shape, lines, files, references, symbols, internal references, main use. |
| `cycles.json` | Strongly connected components at 1, 2, 3, 5, 10, 20 and 30 referencing files. |
| `shared-to-feature.csv` | Every reference from Shared to a feature area with file, first line, source type, target symbol and use. |
| `composition.csv` | Per area: Host registrations (and those of internal types), registrations in the area, module calls from the Host, route mapping calls, Host service-locator reads. |
| `change-coupling.csv` | Area pairs changed in the same card during the window. |
| `test-usage.csv` | backend.Tests and runner.Tests files and references per backend area. |
| `rough-vs-measured.csv` | The rough file counts by type names next to the compiler measurement. |
| `cut-plan.csv`, `cut-plan.json` | The 20 ordered steps: upward references, fixes, files touched, internal symbols, effort, risk, recompile figures, project sizes. |
| `cut-plan-actions.csv` | Every planned fix per step: move down, move up or interface, with type, owning area, kind, shape, lines, from and to project, file. |
| `loose-areas.csv` | The 42 areas outside the rough 16-area core, each extracted alone from the state after the Host step, ranked. |
| `recompile-model.csv` | Mean, median and 90th percentile compiled lines per backend card after each step, with and without test projects. |
| `graph-before.svg`, `graph-after.svg`, `recompile-steps.svg` | The figures of the Dossier. |
| `map/` | Raw analyzer output: files, DI registrations, module calls, route mapping calls, service-locator reads, run summary. |
| `coupling/` | Raw change-coupling output: commits, cards with areas and declaration changes, area frequencies, pairs, claim check. |
