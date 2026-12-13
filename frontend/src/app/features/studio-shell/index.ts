export { StudioShellComponent } from './studio-shell.component';
export type {
  ShellPanesVisible,
  StudioLaneOption,
  StudioTabPager,
  StudioTabTriage,
} from './components/studio-tab-actions/studio-tab-actions.component';
export { ProjectHubUrlService } from './services/project-hub-url.service';
export { ThemeService } from './services/theme.service';
// Hash routing, tab state, task tab scope and panel posture live in
// core/navigation since frontend layering F02; import them from there.
// NB: AppearanceSettingsComponent is intentionally NOT re-exported here. The
// consolidated settings view (shell feature) mounts it via a direct path so it
// does not pull StudioShellComponent through this barrel and re-form the
// shell <-> studio-shell import cycle (AGT-2035).
