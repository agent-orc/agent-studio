import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, Injector, afterNextRender, effect, inject, input, output, signal } from '@angular/core';
import { WorkspaceOverlaysService } from '../../../../core/workspace/workspace-overlays.service';
import { AuthSessionState } from '../../../../services/auth.service';
import type { WorkspaceSettingsSection } from '../../../../core/workspace/workspace-overlays.service';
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
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { OverlayPortalDirective } from '@studio/ui/directives/overlay-portal.directive';
import type { WatchPathEntry } from '../../../../models/task.model';
import { SectionHeaderComponent } from '@studio/ui/components/section-header/section-header.component';
import { TreeRowComponent } from '@studio/ui/components/tree-row/tree-row.component';
import {
  StudioIconComponent,
  type StudioIconName,
} from '@studio/ui/components/studio-icon/studio-icon.component';

import { TooltipDirective } from 'coding-agent-chat/shared';

/** Rail-grouping bucket for the consolidated settings sections. */
type SettingsRailGroup = 'general' | 'global' | 'workspace';

interface SettingsRailItem {
  key: WorkspaceSettingsSection;
  label: string;
  description: string;
  icon: StudioIconName;
  group: SettingsRailGroup;
}

/**
 * The one consolidated Workspace-settings view (AGT-2035). It replaces the
 * former split between the studio-shell sidebar "Settings" panel and the
 * scattered workspace overlays: one rail + panel with a clean Global-vs-
 * Workspace grouping.
 *
 * Global group (per-user / app-wide): Appearance (Theme + Activity bar),
 * Updates, Workspaces (registry management), Task Server (the durable task
 * server's URL, store, evidence git, client registry and management sweeps -
 * AGT-1924), Environment, Orchestrator (the platform-global lifecycle flags
 * AGT-1812 moved out of their standalone modal). Workspace group
 * (defaults applied across the workspace's projects): CLI Management (the CLI
 * catalog / models / routes / usage caps / completion-contracts hub), CLI
 * Instructions, Token usage, Visual evidence.
 *
 * Each content section re-uses a stable outer test id
 * (`cli-admin-overlay`, `prompt-admin-overlay`, `workspace-tokens-overlay`,
 * `workspace-screenshots-overlay`, `orchestrator-config-overlay`, plus the new
 * appearance/updates/workspaces ids) so deep-links and specs
 * keep resolving.
 */
@Component({
  selector: 'app-workspace-overlays',
  standalone: true,
  imports: [
    NgTemplateOutlet,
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
    SectionHeaderComponent,
    TreeRowComponent,
    StudioIconComponent,
    TooltipDirective,
    OverlayPortalDirective,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-overlays.component.html',
  styleUrl: './workspace-overlays.component.scss',
})
export class WorkspaceOverlaysComponent {
  readonly overlays = inject(WorkspaceOverlaysService);
  readonly auth = inject(AuthSessionState);
  /** Render inside the Studio editor tab instead of as a modal dialog. */
  readonly inline = input(false);
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  readonly openTask = output<TaskScreenshot>();
  /** Project name whose Settings rail the shell should open (bubbled up from
   *  the Token-usage section's per-project usage rows). */
  readonly openProjectSettings = output<string>();
  /** Task the shell should open in its detail panel (bubbled up from the
   *  remote-hosts panel). */
  readonly openJobDetail = output<{ jobId: string; watchPath: string; projectId?: string }>();


  private readonly modalStack = inject(ModalStackService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private previousFocus: HTMLElement | null = null;
  private modalDisposer: (() => void) | null = null;
  readonly collapsedGroups = signal<ReadonlySet<SettingsRailGroup>>(new Set());

  /** Rail order: overview first, then the Global group, then the Workspace group. */
  readonly railItems: readonly SettingsRailItem[] = [
    { key: 'overview', label: 'Overview', description: 'Everything in one place, split into Global and Workspace.', icon: 'grid', group: 'general' },
    { key: 'first-run', label: 'First-run checklist', description: 'Set up access, a project, an execution host, and a proof card.', icon: 'list', group: 'general' },
    { key: 'appearance', label: 'Appearance', description: 'Theme and activity-bar side. Applies to you everywhere.', icon: 'sun', group: 'global' },
    { key: 'access', label: 'Access', description: 'Users, groups, service accounts, API tokens, role bindings, and runner enrollments.', icon: 'settings', group: 'global' },
    { key: 'updates', label: 'Updates', description: 'Keep this instance in sync with stable.', icon: 'refresh', group: 'global' },
    { key: 'workspaces', label: 'Workspaces', description: 'Manage every workspace and its projects.', icon: 'folder', group: 'global' },
    { key: 'task-server', label: 'Task Server', description: 'Connected URL, workspace store, evidence git, client registry, and management sweeps.', icon: 'file', group: 'global' },
    { key: 'credentials', label: 'Credentials', description: 'Required access, observed custody, expiry and gaps across the installation.', icon: 'check', group: 'global' },
    { key: 'secrets', label: 'Secrets', description: 'Write-only secrets per workspace, project and environment, with versions, rotation, revocation and audit.', icon: 'check', group: 'global' },
    { key: 'github', label: 'GitHub', description: 'Connect the GitHub App that gives every host short-lived repository tokens.', icon: 'link', group: 'global' },
    { key: 'remote-hosts', label: 'Environment', description: 'Machines, services, connections, health, and repository access.', icon: 'activity', group: 'global' },
    { key: 'operations', label: 'Operations', description: 'Hosts, usage, security and backups.', icon: 'activity', group: 'global' },
    { key: 'orchestrator', label: 'Orchestrator', description: 'Platform-global supervisor, meta-cycle, and auto-intervention lifecycle flags.', icon: 'bot', group: 'global' },
    { key: 'caps', label: 'CLI Management', description: 'What CLIs and models are available, their fallback routes, usage caps and completion contracts.', icon: 'cli', group: 'workspace' },
    { key: 'prompts', label: 'Instructions', description: 'Prompts, skills, agent docs and team member charters with owner and release history; runtime prompt defaults and overrides.', icon: 'code', group: 'workspace' },
    { key: 'retention', label: 'Retention', description: 'Artifact rules, previews, archive runs, and full backups.', icon: 'archive', group: 'workspace' },
    { key: 'tokens', label: 'Token usage', description: 'The single usage area: token spend across every project.', icon: 'activity', group: 'workspace' },
    { key: 'screenshots', label: 'Visual evidence', description: 'Screenshots captured by tasks across all projects.', icon: 'eye', group: 'workspace' },
  ];

  readonly railGroups: readonly SettingsRailGroup[] = ['general', 'global', 'workspace'];

  /** Human labels for the rail group headers. */
  readonly groupLabels: Record<SettingsRailGroup, string> = {
    general: 'General',
    global: 'Global',
    workspace: 'Workspace',
  };

  /** The sections surfaced as cards on the overview landing. */
  get contentItems(): readonly SettingsRailItem[] {
    return this.railItems.filter(i => i.key !== 'overview');
  }

  railItemsFor(group: SettingsRailGroup): readonly SettingsRailItem[] {
    return this.railItems.filter(item => item.group === group);
  }

  isGroupCollapsed(group: SettingsRailGroup): boolean {
    return this.collapsedGroups().has(group);
  }

  setGroupCollapsed(group: SettingsRailGroup, collapsed: boolean): void {
    const next = new Set(this.collapsedGroups());
    if (collapsed) next.add(group);
    else next.delete(group);
    this.collapsedGroups.set(next);
  }

  constructor() {
    // One modal-stack registration tracks the whole view so Escape and
    // backdrop ordering behave like the other studio modals.
    effect(() => {
      const open = this.overlays.settingsOpen();
      if (this.inline()) {
        this.modalDisposer?.();
        this.modalDisposer = null;
        return;
      }
      if (open && !this.modalDisposer) {
        this.previousFocus = document.activeElement as HTMLElement | null;
        afterNextRender(() => {
          if (!this.overlays.settingsOpen() || this.inline() || this.modalDisposer) return;
          this.modalDisposer = this.modalStack.push('workspace-settings', () => this.overlays.close(), {
            dialog: () => document.querySelector<HTMLElement>('[data-testid="workspace-settings-overlay"] [role="dialog"]'),
            backgroundRoot: () => document.querySelector<HTMLElement>('[data-testid="workspace-settings-overlay"]'),
          });
          document.querySelector<HTMLElement>('[data-testid="workspace-settings-close"]')?.focus();
          this.modalStack.refreshModalScope();
        }, { injector: this.injector });
      } else if (!open && this.modalDisposer) {
        this.modalDisposer();
        this.modalDisposer = null;
        const opener = this.previousFocus;
        this.previousFocus = null;
        queueMicrotask(() => { if (opener?.isConnected) opener.focus(); });
      }
    });
    this.destroyRef.onDestroy(() => {
      this.modalDisposer?.();
      this.modalDisposer = null;
    });
  }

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

  onBackdrop(event: Event): void {
    if (event.target === event.currentTarget) this.overlays.close();
  }
}
