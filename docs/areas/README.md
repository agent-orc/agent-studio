---
tags: [dossiers-and-documentation, docs, guideline]
taggingStatus: tagged
---

# Area guides

Feature documentation is one Guide per product area (Owner decision E18 of
7 December 2026, AGT-4789). A Guide says what the product does today in its
area, where it is in the Studio, the commands, limits and known gaps, and links
to the plans whose current state it summarises.

Each area has one folder, `docs/areas/<area-id>/`. Its `guide.md` is the Guide;
the area glossary, when one has been written, sits beside it as `glossary.md`
([areas and tags](../system/domains/areas-and-tags.md#glossaries)).

| Area | Guide |
|---|---|
| `execution-and-runner` | [Execution and runner](execution-and-runner/guide.md) |
| `delivery-chain` | [Delivery chain](delivery-chain/guide.md) |
| `gates-and-review` | [Gates and review](gates-and-review/guide.md) |
| `observation` | [Observation](observation/guide.md) |
| `task-and-board-ui` | [Task and board UI](task-and-board-ui/guide.md) |
| `dossiers-and-documentation` | [Dossiers and documentation](dossiers-and-documentation/guide.md) |
| `websites` | [Websites](websites/guide.md) |
| `retention` | [Retention](retention/guide.md) |
| `token-economy` | [Token economy](token-economy/guide.md) |

The product area `security` has no Guide yet.

## How a Guide is kept

- **Kind and owner.** The page rule `areas/*/guide.md` in
  [`docs/app/wiki-page-rules.json`](../app/wiki-page-rules.json) gives each
  area's `guide.md` the kind `guide`; other pages of an area, such as
  [execution contract](execution-and-runner/execution-contract.md) or a
  glossary, are not Guides. The rule `areas/<area-id>` names the area team
  member as owner of every page of the area. Each `guide.md.meta.json` sidecar
  repeats kind and owner and lists contributors. The Wiki's kind filter lists
  the Guides under Guide. Editing a Guide does not require updating its sidecar.
- **Product state.** The Wiki shows the product state of each Guide with the
  shared badge. A Guide carries no hand-written version numbers.
- **Truth.** A Guide describes only what exists on the integration branch. A
  claim its author could not confirm in the code carries the marker
  "(unverified)".
- **Length.** A Guide reads in about ten minutes: tables and one diagram
  rather than long prose.
