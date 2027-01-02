import { Injectable, computed, signal } from '@angular/core';
import { routeSegmentOf, withRouteSegment } from '../navigation/url-hash.util';
import { ledgerScopeFromHash, type UsageLedgerScope } from '../navigation/usage-ledger-hash';

/**
 * Sections of the single, consolidated Workspace-settings view.
 *
 * AGT-2035 folded the formerly scattered surfaces into one view with a clean
 * Global-vs-Workspace split:
 *   - Global (per-user / app-wide): `appearance` (Theme + sidebar),
 *     `updates`, `workspaces` (registry management, moved off the sidebar),
 *     `task-server` (the durable task server's URL, store, evidence git,
 *     client registry and management sweeps — AGT-1924), `remote-hosts`,
 *     `operations` (installation hosts, usage, security, and backups),
 *     `orchestrator` (the platform-global supervisor / orchestrator lifecycle
 *     flags — AGT-1812 retired their standalone modal into this section).
 *   - Workspace defaults: `caps` (the "CLI Management" hub - CLI catalog,
 *     models/routes, usage caps and completion contracts), `prompts`,
 *     `tokens` (now the single usage area), `screenshots`.
 * `overview` shows project overrides across workspaces.
 *
 * The `summary` section was removed (executive summary is a project-level
 * concern); its old deep-links now resolve to `overview` instead of crashing.
 */
export type WorkspaceSettingsSection =
  | 'overview'
  | 'standards'
  | 'changes'
  | 'models'
  | 'guardrails'
  | 'codex-runs'
  | 'notifications'
  | 'installation'
  | 'first-run'
  | 'github'
  | 'gemini'
  | 'appearance'
  | 'access'
  | 'updates'
  | 'workspaces'
  | 'task-server'
  | 'credentials'
  | 'secrets'
  | 'remote-hosts'
  | 'operations'
  | 'orchestrator'
  | 'caps'
  | 'prompts'
  | 'retention'
  | 'tokens'
  | 'screenshots';

/**
 * AGT-5022: the Increment 3 page a section shows on. Access, First run and
 * Prompts are pages of their own; every other section is a tab of the
 * Workspace settings page.
 */
export type WorkspaceSettingsPage = 'settings' | 'users' | 'installation' | 'instructions';

const SECTION_PAGES: Readonly<Partial<Record<string, WorkspaceSettingsPage>>> = {
  access: 'users',
  installation: 'installation',
  'first-run': 'installation',
  prompts: 'instructions',
};

export const WORKSPACE_SETTINGS_PAGE_TITLES: Readonly<Record<WorkspaceSettingsPage, string>> = {
  settings: 'Workspace settings',
  users: 'Users',
  installation: 'Installation',
  instructions: 'Instructions',
};

export function workspaceSettingsPage(section: string): WorkspaceSettingsPage {
  return SECTION_PAGES[section] ?? 'settings';
}

/** Card token analysis page (AGT-3267); written once so the route never drifts. */
const TOKEN_ANALYSIS_ROUTE = '/workspace/settings/tokens/analysis';
const TOKEN_USAGE_ROUTE = /^\/workspace(?:\/settings)?\/tokens(?:\/(?:claude|codex|model-calls))?$/;

export type WorkspaceTokenUsagePage = 'workspace' | 'analysis' | 'claude' | 'codex' | 'model-calls';

/**
 * Core workspace service: open/close state + URL-hash sync for the consolidated
 * Workspace-settings view. One view, one open flag, one active section.
 *
 * The view is deep-linkable so a bookmark or copy-pasted address reproduces the
 * open section. Canonical routes live below `#/workspace/settings`; legacy
 * per-overlay hashes (`#/workspace/tokens`, `#/workspace/screenshots`) remain
 * readable migration inputs. The retired `#/workspace/summary` / `#/summary`
 * aliases resolve to the overview.
 *
 * The deep link is the hash's ROUTE SEGMENT and coexists with key-value
 * segments such as the board's `filters=...` (see url-hash.util.ts):
 * reads match the route segment (never the whole hash), writes replace only
 * the route segment, and closing removes only an own route. A hash like
 * `#/workspace/settings&filters=...` therefore restores both surfaces.
 *
 * Rendering lives in `WorkspaceOverlaysComponent`; the shell just mounts that
 * component once (modal in legacy layout, inline editor tab in the studio
 * shell).
 */
@Injectable({ providedIn: 'root' })
export class WorkspaceOverlaysService {
  /** Whether the consolidated Workspace-settings view is open. */
  readonly settingsOpen = signal<boolean>(false);
  /** The active section inside the view. */
  readonly section = signal<WorkspaceSettingsSection>('overview');
  readonly tokenUsagePage = signal<WorkspaceTokenUsagePage>('workspace');
  readonly tokenLedgerScope = signal<UsageLedgerScope | null>(null);
  /**
   * AGT-5022: URL slug of the project the Instructions page shows, chosen with
   * the header project picker and kept in `#/instructions?project=<slug>`;
   * null shows the instructions of the whole workspace.
   */
  readonly instructionsProject = signal<string | null>(null);

  /**
   * Back-compat read signals. Each loose overlay is now a section of the one
   * view; the shell and existing template guards keep reading these without
   * caring that the underlying state collapsed into one surface.
   */
  readonly tokensOpen = computed(() => this.settingsOpen() && this.section() === 'tokens');
  readonly screenshotsOpen = computed(() => this.settingsOpen() && this.section() === 'screenshots');
  readonly cliAdminOpen = computed(() => this.settingsOpen() && this.section() === 'caps');
  readonly promptAdminOpen = computed(() => this.settingsOpen() && this.section() === 'prompts');

  /** True iff the view is open in any section. */
  readonly anyOpen = computed(() => this.settingsOpen());

  /**
   * True iff the view is open on a section OTHER than 'caps'. The 'caps'
   * (CLI usage) section has its own dedicated "Usage" status-bar pill, so the
   * "Settings" pill must not also light up while Usage is showing — otherwise
   * both pills carry the single `--studio-accent` active fill at once (see
   * docs/quality/frontend/design-system.md, "one accent per rail").
   */
  readonly anyOpenExceptUsage = computed(() => this.settingsOpen() && this.section() !== 'caps');

  /**
   * True when the current visible state was reached by a deep-link hash, so a
   * back/forward navigation that drops the hash closes the view.
   */
  private openedViaHash = false;

  // ---------- generic view control ----------

  open(section: WorkspaceSettingsSection): void {
    this.section.set(section);
    if (section === 'tokens') this.tokenUsagePage.set('workspace');
    this.settingsOpen.set(true);
    this.openedViaHash = false;
    this.writeRoute(this.routeWithState(section));
  }

  /** Open the Instructions page for one project (URL slug) or, with null, for the workspace. */
  openInstructions(projectSlug: string | null): void {
    this.instructionsProject.set(projectSlug);
    this.open('prompts');
  }

  /** Switch the active section, opening the view first if it is closed. */
  select(section: WorkspaceSettingsSection): void {
    if (!this.settingsOpen()) {
      this.open(section);
      return;
    }
    if (this.section() === section) return;
    this.section.set(section);
    this.writeRoute(this.routeWithState(section));
  }

  selectTokenUsagePage(page: WorkspaceTokenUsagePage): void {
    this.tokenUsagePage.set(page);
    this.writeRoute(page === 'workspace'
      ? '/workspace/settings/tokens'
      : `/workspace/settings/tokens/${page}`);
  }

  close(): void {
    if (!this.settingsOpen()) return;
    this.settingsOpen.set(false);
    this.openedViaHash = false;
    this.clearOwnHash();
  }

  toggle(section: WorkspaceSettingsSection): void {
    if (this.settingsOpen() && this.section() === section) this.close();
    else this.open(section);
  }

  // ---------- view landing ----------

  openSettings(): void { this.open('overview'); }
  toggleSettings(): void { this.toggle('overview'); }

  // ---------- back-compat wrappers ----------
  // External call sites (status bar, usage hover panel, studio shell,
  // screenshot reel) still call these; they now route into the view.

  openTokens(): void { this.open('tokens'); }
  closeTokens(): void { this.close(); }
  toggleTokens(): void { this.toggle('tokens'); }

  openScreenshots(): void { this.open('screenshots'); }
  closeScreenshots(): void { this.close(); }
  toggleScreenshots(): void { this.toggle('screenshots'); }

  openCliAdmin(): void { this.open('caps'); }
  closeCliAdmin(): void { this.close(); }
  toggleCliAdmin(): void { this.toggle('caps'); }

  openPromptAdmin(): void { this.open('prompts'); }
  closePromptAdmin(): void { this.close(); }
  togglePromptAdmin(): void { this.toggle('prompts'); }

  /**
   * AGT-1812: open the platform-global orchestrator / supervisor lifecycle
   * flags. This is the new home of the retired standalone "Orchestrator config"
   * modal — the header Dev-tools entry and the orchestrator side-sheet gear both
   * route here now.
   */
  openOrchestrator(): void { this.open('orchestrator'); }
  toggleOrchestrator(): void { this.toggle('orchestrator'); }

  /**
   * Reconcile open state with the current URL hash. Call once on app boot and
   * on every `hashchange` event. A recognised section route opens (or
   * switches) the view; dropping a route that opened the view closes it.
   * Matching happens on the hash's route segment, so key-value segments such
   * as `filters=...` neither hide the deep link nor get disturbed by it.
   */
  syncFromHash(): void {
    this.tokenLedgerScope.set(ledgerScopeFromHash(window.location.hash));
    const route = routeSegmentOf(window.location.hash) ?? '';
    const routePath = route.split('?')[0];
    const section = this.sectionForRoute(routePath);
    if (section) {
      this.tokenUsagePage.set(this.tokenUsagePageForRoute(route));
      if (section === 'prompts') {
        const query = new URLSearchParams(route.slice(routePath.length + 1));
        this.instructionsProject.set(query.get('project')?.trim() || null);
      }
      if (this.section() !== section) this.section.set(section);
      if (!this.settingsOpen()) this.settingsOpen.set(true);
      this.openedViaHash = true;
      const tokenPage = this.tokenUsagePage();
      const canonicalRoute = section === 'tokens' && tokenPage !== 'workspace'
        ? `/workspace/settings/tokens/${tokenPage}`
        : this.routeForSection(section);
      if (routePath !== canonicalRoute) {
        this.writeRoute(canonicalRoute + route.slice(routePath.length));
      }
    } else if (this.settingsOpen() && this.openedViaHash) {
      this.settingsOpen.set(false);
      this.openedViaHash = false;
    }
  }

  private sectionForRoute(route: string): WorkspaceSettingsSection | null {
    if (route === TOKEN_ANALYSIS_ROUTE || TOKEN_USAGE_ROUTE.test(route)) return 'tokens';
    switch (route) {
      case '/workspace/settings/models': return 'models';
      case '/workspace/settings/changes': return 'changes';
      case '/workspace/settings/standards': return 'standards';
      case '/workspace/screenshots': return 'screenshots';
      case '/workspace/settings/screenshots': return 'screenshots';
      // Retired CLI settings aliases resolve to CLI Management.
      case '/workspace/settings/cli-sessions':
      case '/workspace/settings/cli-paths':
      case '/workspace/settings/working-memory':
      case '/workspace/settings/caps':
      case '/workspace/caps': return 'caps';
      // AGT-5022: Instructions, Users and Installation are pages of their
      // own; the overlay routes below them forward there.
      case '/instructions':
      case '/workspace/settings/prompts':
      case '/workspace/prompts': return 'prompts';
      case '/workspace/settings/retention': return 'retention';
      case '/users':
      case '/workspace/settings/access': return 'access';
      case '/workspace/settings/appearance': return 'appearance';
      case '/workspace/settings/updates': return 'updates';
      case '/workspace/settings/workspaces': return 'workspaces';
      case '/workspace/settings/task-server': return 'task-server';
      case '/workspace/settings/credentials': return 'credentials';
      case '/workspace/settings/secrets': return 'secrets';
      case '/installation': return 'installation';
      case '/installation/setup':
      case '/workspace/settings/first-run': return 'first-run';
      case '/workspace/settings/github': return 'github';
      case '/workspace/settings/gemini': return 'gemini';
      case '/workspace/settings/environment':
      case '/workspace/settings/execution-hosts':
      case '/workspace/settings/remote-hosts': return 'remote-hosts';
      case '/workspace/settings/operations': return 'operations';
      // Retired project-source catalogue: old bookmarks land safely on Overview.
      case '/workspace/settings/overview': return 'models';
      case '/workspace/settings/project-sources': return 'overview';
      case '/workspace/settings/codex-runs': return 'codex-runs';
      case '/workspace/settings/guardrails': return 'guardrails';
      case '/workspace/settings/notifications': return 'notifications';
      case '/workspace/settings/orchestrator': return 'orchestrator';
      // Retired 'summary' aliases resolve to the overview (migration: no
      // crash); `/settings` is the Increment 3 prototype's address of the page.
      case '/workspace/summary':
      case '/summary':
      case '/settings':
      case '/workspace/settings': return 'overview';
      default: return null;
    }
  }

  private tokenUsagePageForRoute(route: string): WorkspaceTokenUsagePage {
    // Only routes accepted by sectionForRoute reach this method.
    if (route === TOKEN_ANALYSIS_ROUTE) return 'analysis';
    if (route.endsWith('/claude')) return 'claude';
    if (route.endsWith('/model-calls')) return 'model-calls';
    if (route.endsWith('/codex')) return 'codex';
    return 'workspace';
  }

  private routeForSection(section: WorkspaceSettingsSection): string {
    switch (section) {
      case 'models': return '/workspace/settings/models';
      case 'changes': return '/workspace/settings/changes';
      case 'standards': return '/workspace/settings/standards';
      case 'tokens': return '/workspace/settings/tokens';
      case 'screenshots': return '/workspace/settings/screenshots';
      case 'caps': return '/workspace/settings/caps';
      case 'prompts': return '/instructions';
      case 'retention': return '/workspace/settings/retention';
      case 'access': return '/users';
      case 'appearance': return '/workspace/settings/appearance';
      case 'updates': return '/workspace/settings/updates';
      case 'workspaces': return '/workspace/settings/workspaces';
      case 'task-server': return '/workspace/settings/task-server';
      case 'credentials': return '/workspace/settings/credentials';
      case 'secrets': return '/workspace/settings/secrets';
      case 'installation': return '/installation';
      case 'first-run': return '/installation/setup';
      case 'codex-runs': return '/workspace/settings/codex-runs';
      case 'guardrails': return '/workspace/settings/guardrails';
      case 'notifications': return '/workspace/settings/notifications';
      case 'github': return '/workspace/settings/github';
      case 'gemini': return '/workspace/settings/gemini';
      case 'remote-hosts': return '/workspace/settings/environment';
      case 'operations': return '/workspace/settings/operations';
      case 'orchestrator': return '/workspace/settings/orchestrator';
      case 'overview': return '/workspace/settings';
    }
  }

  /** The canonical route of a section plus the page state it carries (the Instructions project). */
  private routeWithState(section: WorkspaceSettingsSection): string {
    const route = this.routeForSection(section);
    const project = section === 'prompts' ? this.instructionsProject() : null;
    return project ? `${route}?project=${encodeURIComponent(project)}` : route;
  }

  /** Swap the hash's route segment for `route`, keeping all other segments. */
  private writeRoute(route: string): void {
    const target = withRouteSegment(window.location.hash, route);
    if (window.location.hash !== target) {
      try {
        history.replaceState(null, '', window.location.pathname + window.location.search + target);
      } catch { /* ignore */ }
    }
  }

  /** Remove an own route segment, keeping foreign segments (e.g. filters). */
  private clearOwnHash(): void {
    const route = routeSegmentOf(window.location.hash);
    if (route && this.sectionForRoute(route.split('?')[0])) {
      const target = withRouteSegment(window.location.hash, null);
      try {
        history.replaceState(null, '', window.location.pathname + window.location.search + target);
      } catch { /* ignore */ }
    }
  }
}
