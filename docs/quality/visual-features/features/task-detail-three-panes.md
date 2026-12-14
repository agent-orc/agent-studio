# Task Detail With Evidence Panes

## Purpose

The task detail on its Changes pane shows the Git evidence under the task
header, the deck and the four summary tiles (AGT-5021). It is the review
posture of the product: the human reads the request in Brief, the result in
Result and the repository evidence in Changes without losing the task.

![Task detail on its Changes pane](../../../assets/images/detail-three-panes--pinned.png)

## Relevant State

- Route: `/tasks/DEMO-9`
- Viewport: `1440x900`
- Data state: pinned DEMO-9 task selected by the Playwright spec
- Visible state: the task header, the summary tiles and the Changes pane

This state matters because review is not only a yes/no decision. It is a small
investigation across task intent, run summary, and code evidence; the pane tabs
keep each one a click away.

## How To Recreate The Screenshot

Manifest id: `task-detail-three-panes`

```sh
./scripts/visual-docs/generate.sh
```

The Playwright spec:

1. Opens `/`.
2. Opens the preferred pinned DEMO-9 task card.
3. Opens the Changes pane (`task-pane-tab-changes`).
4. Waits for `pane-git`.
5. Captures `docs/assets/images/detail-three-panes--pinned.png`.

## Marketing Usage

This image is used as `reviewTaskEvidenceGit` in the marketing site. It should
support claims about reviewable work, evidence, Git context, and the
Plus-One/Plus-N developer pattern.
