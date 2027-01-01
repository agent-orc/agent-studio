# screenshots

Per-job + workspace-wide visual evidence. Files live under `<job>/results/`; the workspace reel groups by hour bucket.

## Public API

Imports via `from './features/screenshots'`. See [`index.ts`](./index.ts).

**Components**:

- `ScreenshotStripComponent` — per-job strip embedded in the protocol pane.
- `WorkspaceScreenshotsComponent` — the reel, now embedded as the "Visual evidence" section of the Workspace-settings home (status-bar "Settings" entry + `#/workspace/screenshots` deep-link).
- `PictureComparisonComponent`: before and after of one view: slider, side by side, one after the other, with numbered marks. Input: `pairs` from `GET /api/tasks/{id}/picture-pairs`. The Result of a card uses it.

**Types**: `PicturePair`, `TaskPicturePairsResponse`, `JobScreenshot`, `JobScreenshotsResponse`, `WorkspaceScreenshotsResponse`.

## Notable

- All `relativePath` values begin with `results/` (relative to the job folder).
- Workspace overlay open/close + URL hash sync lives in `core/workspace/workspace-overlays.service.ts`.
- Polling: `features/polling/services/screenshots-poll.service.ts` (10 s).
