# screenshots

Per-job + workspace-wide visual evidence. Files live under `<job>/results/`; the workspace reel groups by hour bucket.

## Public API

Imports via `from './features/screenshots'`. See [`index.ts`](./index.ts).

**Components**:

- `ScreenshotStripComponent`: the strip and its full-screen view inside the workspace reel.
- `WorkspaceScreenshotsComponent` — the reel, now embedded as the "Visual evidence" section of the Workspace-settings home (status-bar "Settings" entry + `#/workspace/screenshots` deep-link).
- `PictureComparisonComponent`: before and after of one view: slider, side by side, one after the other, with numbered marks. Input: `pairs`. An entry of the Journal uses it.
- `PictureFrameComponent` and `PictureMarksComponent`: one picture with its numbered marks, and the texts of the marks. The comparison and the gallery of a card (`features/task-detail/tabs/pictures`, AGT-5869) share them.

**Types**: `PicturePair`, `PictureMark`, `JobScreenshot`, `JobScreenshotsResponse`, `WorkspaceScreenshotsResponse`.

## Notable

- All `relativePath` values begin with `results/` (relative to the job folder).
- Workspace overlay open/close + URL hash sync lives in `core/workspace/workspace-overlays.service.ts`.
- The pictures of one card come as scenes from `GET /api/tasks/{id}/pictures`; `features/task-detail` reads them.
