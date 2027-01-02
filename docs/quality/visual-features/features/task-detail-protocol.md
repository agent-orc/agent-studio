# Task Detail Protocol

## Purpose

The full result appears under the run outcome on Overview. Activity holds the live transcript.

![Task detail with protocol pane](../../../assets/images/detail-protocol--pinned.png)

## Relevant State

- Route: `#/tasks/DEMO-9/overview`
- Viewport: `1440x900`
- Data state: pinned DEMO-9 task selected by the Playwright spec
- Visible state: The full result appears under the run outcome on Overview. Activity holds the live transcript.

This state matters because a reviewer should not have to reconstruct task
history from a terminal transcript. The protocol pane keeps the review story
near the task.

## How To Recreate The Screenshot

Open the pinned DEMO-9 card, select `task-pane-tab-overview`. Wait for the labelled panel to finish loading. The linked capture records the earlier layout.

## Marketing Usage

This image is available as `taskDetailProtocol` for Visual Documentation
Library copy. It should be used when the site needs to show that a screenshot
can carry route, state, and reproduction metadata.
