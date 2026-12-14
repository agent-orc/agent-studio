import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import {
  WORKSPACE_SETTINGS_PAGE_TITLES, WorkspaceOverlaysService, workspaceSettingsPage,
  type WorkspaceSettingsPage, type WorkspaceSettingsSection,
} from '../../../../core/workspace/workspace-overlays.service';
import { AuthSessionState } from '../../../../services/auth.service';
import { WorkspaceScreenshotsComponent } from '../../../screenshots';
import { TokenUsageSectionComponent } from '../../../tokens/lazy';
import { CliAdminPanelComponent } from '../../../cli/lazy';
import { RemoteHostsPanelComponent } from '../../../remote-hosts/lazy';
import { CredentialInventoryComponent } from '../../../credentials/credential-inventory/credential-inventory.component';
import { SecretsPanelComponent } from '../../../secrets/secrets-panel/secrets-panel.component';
import { TaskServerPanelComponent } from '../../../task-server';
import { DecisionRulesPanelComponent, OrchestratorLogicPanelComponent, PromptAdminPanelComponent, TransitionRolloutPanelComponent } from '../../../orchestrator/lazy';
// Direct path (not the studio-shell barrel) so we don't pull StudioShellComponent
// and re-form the shell <-> studio-shell import cycle (AGT-2035).
import { AppearanceSettingsComponent } from '../../../studio-shell/components/appearance-settings/appearance-settings.component';
import { UpdatesSettingsComponent } from '../../../update/lazy';
import { WorkspaceManagementComponent } from '../workspace-management/workspace-management.component';
import { RetentionAdminComponent } from '../../../retention';
import { BackupStatusPanelComponent } from '../../../backups/backup-status-panel/backup-status-panel.component';
import { ExecutionMonitorComponent } from '../execution-monitor/execution-monitor';
import { TaskServerCpuComponent } from '../task-server-cpu/task-server-cpu';
import { OperationsSecurityComponent } from '../../../project-detail/components/operations-security/operations-security';
import { AccessAreaComponent } from '../../../access/lazy';
import { FirstRunChecklistComponent } from '../first-run-checklist/first-run-checklist.component';
import { GitHubAppPanelComponent } from '../../../github-app/github-app-panel/github-app-panel.component';
import type { TaskScreenshot } from '../../../../features/screenshots';
import type { WatchPathEntry } from '../../../../models/task.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import {
  StudioIconComponent,
  type StudioIconName,
} from '@studio/ui/components/studio-icon/studio-icon.component';

interface SettingsRailItem {
  key: WorkspaceSettingsSection;
  label: string;
  description: string;
  icon: StudioIconName;
}


/**
 * Workspace settings and the pages split off it (AGT-2035, AGT-5022).
 *
 * The Studio shows one section at a time as a page beside the sidebar. Access,
 * First run and Prompts are the Users, Installation and Instructions pages;
 * every other section is a tab of the Workspace settings page, whose Overview
 * links to all of them. The retired modal overlay and its rail are gone;
 * `WorkspaceOverlaysService` keeps the section state and forwards the overlay
 * routes to the pages.
 *
 * Each content section re-uses a stable outer test id
 * (`cli-admin-overlay`, `prompt-admin-overlay`, `workspace-tokens-overlay`,
 * `workspace-screenshots-overlay`, `orchestrator-config-overlay`, plus the
 * appearance/updates/workspaces ids) so deep-links and specs keep resolving.
 */
@Component({
  selector: 'app-workspace-overlays',
  standalone: true,
  imports: [
    GitHubAppPanelComponent,
    TokenUsageSectionComponent,
    WorkspaceScreenshotsComponent,
    CliAdminPanelComponent,
    RemoteHostsPanelComponent,
    CredentialInventoryComponent,
    SecretsPanelComponent,
    TaskServerPanelComponent,
    PromptAdminPanelComponent,
    OrchestratorLogicPanelComponent,
    TransitionRolloutPanelComponent,
    DecisionRulesPanelComponent,
    AppearanceSettingsComponent,
    UpdatesSettingsComponent,
    WorkspaceManagementComponent,
    RetentionAdminComponent,
    BackupStatusPanelComponent,
    OperationsSecurityComponent,
    TaskServerCpuComponent,
    ExecutionMonitorComponent,
    AccessAreaComponent,
    FirstRunChecklistComponent,
    StudioIconComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-overlays.component.html',
  styleUrl: './workspace-overlays.component.scss',
})
export class WorkspaceOverlaysComponent {
  readonly overlays = inject(WorkspaceOverlaysService);
  readonly auth = inject(AuthSessionState);
  private readonly projectLookup = inject(ProjectLookupService);
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  readonly openTask = output<TaskScreenshot>();
  /** Project name whose Settings rail the shell should open (bubbled up from
   *  the Token-usage section's per-project usage rows). */
  readonly openProjectSettings = output<string>();
  /** Task the shell should open in its detail panel (bubbled up from the
   *  remote-hosts panel). */
  readonly openJobDetail = output<{ jobId: string; watchPath: string; projectId?: string }>();

  /** Overview first, then the sections in their former rail order. */
  readonly railItems: readonly SettingsRailItem[] = [
    { key: 'overview', label: 'Overview', description: 'Everything in one place.', icon: 'grid' },
    { key: 'first-run', label: 'Installation', description: 'First-run checklist: set up access, a project, an execution host, and a proof card.', icon: 'list' },
    { key: 'appearance', label: 'Appearance', description: 'Theme, token set and sidebar. Applies to you everywhere.', icon: 'sun' },
    { key: 'access', label: 'Users', description: 'Users, groups, service accounts, API tokens, role bindings, and runner enrollments.', icon: 'settings' },
    { key: 'updates', label: 'Updates', description: 'Keep this instance in sync with stable.', icon: 'refresh' },
    { key: 'workspaces', label: 'Workspaces', description: 'Manage every workspace and its projects.', icon: 'folder' },
    { key: 'task-server', label: 'Task Server', description: 'Connected URL, workspace store, evidence git, client registry, and management sweeps.', icon: 'file' },
    { key: 'credentials', label: 'Credentials', description: 'Required access, observed custody, expiry and gaps across the installation.', icon: 'check' },
    { key: 'secrets', label: 'Secrets', description: 'Write-only secrets per workspace, project and environment, with versions, rotation, revocation and audit.', icon: 'check' },
    { key: 'github', label: 'GitHub', description: 'Connect the GitHub App that gives every host short-lived repository tokens.', icon: 'link' },
    { key: 'remote-hosts', label: 'Environment', description: 'Machines, services, connections, health, and repository access.', icon: 'activity' },
    { key: 'operations', label: 'Operations', description: 'Hosts, usage, security and backups.', icon: 'activity' },
    { key: 'orchestrator', label: 'Orchestrator', description: 'Platform-global supervisor, meta-cycle, and auto-intervention lifecycle flags.', icon: 'bot' },
    { key: 'caps', label: 'CLI Management', description: 'What CLIs and models are available, their fallback routes, usage caps and completion contracts.', icon: 'cli' },
    { key: 'prompts', label: 'Instructions', description: 'Prompts, skills, agent docs and team member charters with owner and release history; runtime prompt defaults and overrides.', icon: 'code' },
    { key: 'retention', label: 'Retention', description: 'Artifact rules, previews, archive runs, and full backups.', icon: 'archive' },
    { key: 'tokens', label: 'Token usage', description: 'The single usage area: token spend across every project.', icon: 'activity' },
    { key: 'screenshots', label: 'Visual evidence', description: 'Screenshots captured by tasks across all projects.', icon: 'eye' },
  ];

  /** The tabs of the Workspace settings page: every section that has no page of its own. */
  readonly settingsItems: readonly SettingsRailItem[] = this.railItems.filter(item => workspaceSettingsPage(item.key) === 'settings');

  /** The sections surfaced as cards on the overview landing, including the pages split off it. */
  readonly contentItems: readonly SettingsRailItem[] = this.railItems.filter(item => item.key !== 'overview');

  readonly page = computed<WorkspaceSettingsPage>(() => workspaceSettingsPage(this.overlays.section()));
  readonly pageTitle = computed(() => WORKSPACE_SETTINGS_PAGE_TITLES[this.page()]);

  /** The project the Instructions page shows, resolved from its route slug; null is the whole workspace. */
  readonly instructionsProjectName = computed<string | null>(() => {
    const slug = this.overlays.instructionsProject();
    if (!slug) return null;
    const names = [
      ...this.projectLookup.allProjects().map(project => project.displayName),
      ...this.watchPaths().map(entry => entry.name),
    ];
    return names.find(name => studioProjectSlug(name) === slug) ?? null;
  });

  /** Outer test id of the active panel, preserved per section so legacy
   *  deep-link specs keep resolving against the same hook. */
  panelTestid(): string {
    switch (this.overlays.section()) {
      case 'caps': return 'cli-admin-overlay';
      case 'prompts': return 'prompt-admin-overlay';
      case 'retention': return 'workspace-retention-overlay';
      case 'tokens': return 'workspace-tokens-overlay';
      case 'screenshots': return 'workspace-screenshots-overlay';
      case 'appearance': return 'workspace-appearance-overlay';
      case 'access': return 'workspace-access-overlay';
      case 'updates': return 'workspace-updates-overlay';
      case 'workspaces': return 'workspace-management-overlay';
      case 'task-server': return 'workspace-task-server-overlay';
      case 'credentials': return 'workspace-credentials-overlay';
      case 'secrets': return 'workspace-secrets-overlay';
      case 'github': return 'workspace-github-overlay';
      case 'remote-hosts': return 'workspace-remote-hosts-overlay';
      case 'operations': return 'workspace-operations-overlay';
      case 'first-run': return 'workspace-first-run-overlay';
      case 'orchestrator': return 'orchestrator-config-overlay';
      case 'overview': return 'workspace-settings-overview-panel';
    }
  }
}
