# Task Detail Evidence

## Purpose

Team groups review findings and follow-up actions. Pictures is a gallery with one scene per view: switches for before and after, desktop and phone, light and dark, and the facts whether the reviewer judged the picture and when it was taken. The Result on Overview shows the first scene with the same switches. Tests holds the evidence status and quality panel.

![Task detail evidence tab](../../../assets/images/detail-evidence--pinned.png)

The large landing-page variant combines the same task evidence with the review
verdict and explicit operator decision:

![Landing-page task decision detail](../../../assets/images/presentation/08-landing-task-detail--dark--pinned.png)

## Relevant State

- Manifest id: `task-detail-evidence`
- Landing manifest id: `landing-task-decision-detail`
- Route: `#/tasks/DEMO-9/team`
- Viewport: `1440x900`
- Data state: pinned DEMO-9 task selected from the running product board
- Visible state: Team groups review findings and follow-up actions. Tests holds the evidence status and quality panel.
- Gallery: `#/tasks/DEMO-9/pictures`, and `#/tasks/<key>/pictures/<scene>` for one scene. A card without pictures says whether it changes no interface or whether its delivery lacks them.

## How To Recreate The Screenshot

Open the pinned DEMO-9 card, select `task-pane-tab-team`, then select `prompt-tab-evidence`. Wait for the labelled panel to finish loading. The linked capture records the earlier layout.

`frontend/e2e/task-detail/pictures-tab.spec.ts` captures the gallery and the Result from fixture data at 1440 and 390 px in both themes. Set `JOB_RESULTS_DIR` to choose where the pictures go.

## Marketing Usage

Use this image to show that evidence is first-class task data, not a
post-hoc screenshot pasted somewhere else.
