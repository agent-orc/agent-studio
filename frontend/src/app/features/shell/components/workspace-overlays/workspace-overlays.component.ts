import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import {
  WORKSPACE_SETTINGS_PAGE_TITLES, WorkspaceOverlaysService, workspaceSettingsPage,
  type WorkspaceSettingsPage,
} from '../../../../core/workspace/workspace-overlays.service';
import { AuthSessionState } from '../../../../services/auth.service';
import { WorkspaceScreenshotsComponent } from '../../../screenshots';
import { TokenUsageSectionComponent } from '../../../tokens/lazy';
import { TaskDefaultsControlComponent } from '../../../../components/task-defaults-control/task-defaults-control';
import { CliAdminPanelComponent } from '../../../cli/lazy';
import { RemoteHostsPanelComponent } from '../../../remote-hosts/lazy';
import { CredentialInventoryComponent } from '../../../credentials/credential-inventory/credential-inventory.component';
import { GeminiKeyCardComponent } from '../../../secrets/lazy';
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
import { CollectorTelemetryComponent } from '../collector-telemetry/collector-telemetry';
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
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { InstallationOverviewComponent } from '../installation-overview/installation-overview.component';

const SECTION_LABELS = {
  overview: 'Models and CLIs',
  caps: 'CLI Management',
  guardrails: 'Quota and Guardrails (G4)',
  tokens: 'Token usage',
  orchestrator: 'Orchestrator',
  operations: 'Operations',
  screenshots: 'Visual evidence',
  notifications: 'Notifications',
  credentials: 'Credentials',
  secrets: 'Secrets',
  github: 'GitHub',
  gemini: 'Google Gemini',
  'remote-hosts': 'Environment',
  'task-server': 'Task Server',
  workspaces: 'Workspaces',
  retention: 'Retention',
  appearance: 'Appearance',
  updates: 'Updates',
} as const;

const SETTINGS_GROUPS = [
  { id: 'models', label: 'Models and CLIs', sections: ['overview', 'caps'] },
  { id: 'guardrails', label: 'Quota and Guardrails (G4)', sections: ['guardrails', 'tokens'] },
  { id: 'automation', label: 'Review and Automation', sections: ['orchestrator', 'operations', 'screenshots'] },
  { id: 'notifications', label: 'Notifications', sections: ['notifications'] },
  { id: 'security', label: 'Security and T2', sections: ['credentials', 'secrets', 'github', 'gemini', 'remote-hosts', 'task-server', 'workspaces', 'retention'] },
  { id: 'appearance', label: 'Appearance and Shortcuts', sections: ['appearance', 'updates'] },
] as const satisfies readonly {
  id: string;
  label: string;
  sections: readonly (keyof typeof SECTION_LABELS)[];
}[];

/** Installation, onboarding, Users, Instructions and the grouped Workspace settings. */
@Component({
  selector: 'app-workspace-overlays',
  standalone: true,
  imports: [TaskDefaultsControlComponent,
    GitHubAppPanelComponent,
    GeminiKeyCardComponent,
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
    CollectorTelemetryComponent,
    AccessAreaComponent,
    FirstRunChecklistComponent,
    PaneTabsComponent,
    InstallationOverviewComponent,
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
  readonly defaultCliChange = output<import('../../../../models/task.model').CliType>();
  readonly defaultModelChange = output<{ cliType: import('../../../../models/task.model').CliType; model: string; thinkingLevel: string | null }>();
  readonly openTask = output<TaskScreenshot>();
  /** Project name whose Settings rail the shell should open (bubbled up from
   *  the Token-usage section's per-project usage rows). */
  readonly openProjectSettings = output<string>();
  /** Task the shell should open in its detail panel (bubbled up from the
   *  remote-hosts panel). */
  readonly openJobDetail = output<{ jobId: string; watchPath: string; projectId?: string }>();

  readonly sectionLabels = SECTION_LABELS;
  readonly groups = SETTINGS_GROUPS;
  readonly tabs = SETTINGS_GROUPS.map(({ id, label }) => ({ id, label, testid: `workspace-settings-group-${id}` }));
  readonly activeGroup = computed(() => {
    const section = this.overlays.section();
    return SETTINGS_GROUPS.find(group => group.sections.some(key => key === section)) ?? SETTINGS_GROUPS[0];
  });
  readonly cliMode = computed<'all' | 'models' | 'quota' | null>(() => {
    switch (this.overlays.section()) {
      case 'overview': return 'models';
      case 'guardrails': return 'quota';
      case 'caps': return 'all';
      default: return null;
    }
  });

  selectGroup(id: string): void {
    const group = SETTINGS_GROUPS.find(group => group.id === id);
    if (group && group.id !== this.activeGroup().id) this.overlays.select(group.sections[0]);
  }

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
      case 'installation': return 'workspace-installation-overview';
      case 'guardrails': return 'workspace-guardrails-panel';
      case 'notifications': return 'workspace-notifications-panel';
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
      case 'gemini': return 'workspace-gemini-overlay';
      case 'remote-hosts': return 'workspace-remote-hosts-overlay';
      case 'operations': return 'workspace-operations-overlay';
      case 'first-run': return 'workspace-first-run-overlay';
      case 'orchestrator': return 'orchestrator-config-overlay';
      case 'overview': return 'workspace-settings-models-panel';
    }
  }
}
