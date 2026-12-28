/** Screenshots feature public API. Cycle 9h / ADR-0034. */
export { ScreenshotStripComponent } from './components/screenshot-strip/screenshot-strip.component';
export { WorkspaceScreenshotsComponent } from './components/workspace-screenshots/workspace-screenshots';
export { PictureComparisonComponent } from './components/picture-comparison/picture-comparison.component';
export type { PicturePair, TaskPicturePairsResponse } from './models/picture-pairs.model';
export type {
  TaskScreenshot,
  TaskScreenshotsResponse,
  WorkspaceScreenshotsResponse,
} from './models/screenshots.model';
