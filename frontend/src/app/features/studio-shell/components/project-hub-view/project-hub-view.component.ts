import { CodeQualityComponent } from '../../../project-detail/lazy';
import { StudioReleasesComponent } from '../../../studio-releases/lazy';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { MagazineViewComponent } from '../../../magazine/magazine-view/magazine-view';
import { TASK_REFERENCE_CHAT_PROVIDER } from '../../../../services/task-reference-chat.provider';
import { StructureViewComponent } from '../../../structure/structure-view/structure-view.component';
import { ChangeDetectionStrategy, Component, effect, inject, input, output, signal } from '@angular/core';
import {
  ProjectShellComponent,
  ProjectOverviewDashboardComponent,
  ProjectEnvironmentOverviewComponent,
  ProjectSettingsPanelComponent,
  SettingFocusDirective,
  SecurityPanelComponent,
  UxuiPanelComponent,
  ProjectObservabilityPanelComponent,
  ProjectProductRuntimePanelComponent,
  ApiStallPanelComponent,
  ProjectSteeringDocsSectionComponent,
  ProjectWikiSectionComponent,
  ProjectUrlsPanelComponent,
  ProjectGitPanelComponent,
  ProjectIntegrationPanelComponent,
  ProjectProposalsPanelComponent,
  ProjectGraphComponent,
  ProjectTestRunsPanelComponent,
  QualityStudioPanelComponent,
  OwnershipMappingPanelComponent,
} from '../../../project-detail';
import { ProjectDetailComponent } from '../../../project-detail/lazy';
import { ProjectTokenUsagePanelComponent } from '../../../project-token-usage';
import { TokenAnalysisViewComponent } from '../../../token-analysis';
import { ProjectCycleTimePanelComponent } from '../../../project-cycle-time';
import { ImprovementsPageComponent } from '../../../improvements';
import { PromptAdminPanelComponent } from '../../../orchestrator/lazy';
import { WorkspaceScreenshotsComponent } from '../../../screenshots';
import { ReleasePagesComponent } from '../../../release-pages';
import {
  DEFAULT_PROJECT_RAIL_KEY,
  ProjectRailKey,
  resolveProjectSection,
} from '../../../project-detail/components/project-shell/project-shell.config';
// Imported directly, not through the barrel, so the @defer block keeps the Deploy area out of the initial bundle.
import { ProjectDeployAreaComponent, type DeployView } from '../../../project-detail/components/project-deploy-area/project-deploy-area';
import { ProjectOverlaysService } from '../../../project-detail/state/project-overlays.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import type { WikiTabNavigationRequest, WikiTabTarget } from '../../../../core/navigation/studio-tab';
import type { WorkbenchListItem } from '../../../../models/project-docs.model';

/** Rails whose content panel is real (not the project-shell placeholder). */
const RAILS_WITH_CUSTOM_PANEL: ReadonlySet<ProjectRailKey> = new Set<ProjectRailKey>([
  'magazine',
  'overview',
  'project-urls',
  'git',
  'integration',
  'visual-evidence',
  'security',
  'proposals',
  'architecture',
  'project-graph',
  'drift',
  'uxui',
  'builds-tests',
  'quality-studio',
  'token-usage',
  'agent-activity',
  'steering',
  'wiki',
  // Nav-rebuild step 2 (T5b): Pipeline / Workflow host real content moved
  // out of Project Settings, and Prompts keeps the application-wide
  // prompt-admin surface from the Context segment.
  'workflow',
  'prompts',
  'settings',
  'orchestrator',
  'ownership-routing',
]);

/**
 * Deck tab. The per-project landing surface inside the studio
 * editor. Embeds the legacy <app-project-shell> directly so the full
 * project navigation is reachable from the tab — no separate overlay —
 * and every rail uses its real content panel where one exists.
 *
 * The rail is a collapsible-segment tree (ASS-1711): Insight / Quality /
 * Context / Config segments fold; Context contains Architecture / Wiki /
 * Agent Docs / Prompts, and Settings expands to Workspace Defaults / Project
 * Overrides.
 */
@Component({
  selector: 'app-project-hub-view',
  standalone: true,
  imports: [
    CodeQualityComponent,
    StudioReleasesComponent,
    MagazineViewComponent,
    StructureViewComponent,
    ProjectShellComponent,
    ProjectEnvironmentOverviewComponent,
    ProjectDetailComponent,
    ProjectOverviewDashboardComponent,
    ProjectDeployAreaComponent,
    ProjectSettingsPanelComponent,
    SettingFocusDirective,
    SecurityPanelComponent,
    UxuiPanelComponent,
    ProjectTokenUsagePanelComponent,
    TokenAnalysisViewComponent,
    ProjectCycleTimePanelComponent,
    ImprovementsPageComponent,
    ProjectObservabilityPanelComponent,
    ProjectProductRuntimePanelComponent,
    ApiStallPanelComponent,
    ProjectSteeringDocsSectionComponent,
    ProjectWikiSectionComponent,
    ProjectUrlsPanelComponent,
    ProjectGitPanelComponent,
    ProjectIntegrationPanelComponent,
    ProjectProposalsPanelComponent,
    ProjectGraphComponent,
    ProjectTestRunsPanelComponent,
    QualityStudioPanelComponent,
    OwnershipMappingPanelComponent,
    PromptAdminPanelComponent,
    WorkspaceScreenshotsComponent,
    ReleasePagesComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [TASK_REFERENCE_CHAT_PROVIDER],
  templateUrl: './project-hub-view.component.html',
  styleUrl: './project-hub-view.component.scss',
})
export class ProjectHubViewComponent {
  readonly projectSlug = studioProjectSlug;
  private readonly overlays = inject(ProjectOverlaysService);
  private readonly tabState = inject(StudioTabStateService);

  readonly projectName = input.required<string>();
  /** Immutable registry identity used when child views serialize shareable URLs. */
  readonly projectId = input<string | null>(null);
  /** Optional initial rail; defaults to "overview" if absent or unknown. */
  readonly initialSection = input<string>('overview');
  /** Exact Wiki destination owned by this shell tab. */
  readonly wikiTarget = input<WikiTabTarget | undefined>();
  /** Exact Project Pipeline row requested by a task-detail activation link. */
  readonly pipelineStepId = input<string | undefined>();
  /** AGT-3580: setting field a remedy link focuses on the Settings rail. */
  readonly settingKey = input<string | undefined>();

  /** Bubbles to the parent so it can navigate when a row link is clicked. */
  readonly qualityFollowUp = output<{ title: string; prefill: string }>();
  readonly openTask = output<{ jobId: string; watchPath: string }>();

  readonly activeRail = signal<ProjectRailKey>(DEFAULT_PROJECT_RAIL_KEY);
  readonly deployView = signal<DeployView>('overview');
  readonly selectedRelease = signal<{ project: string; id: string } | null>(null);

  openOperationsRelease(id: string): void {
    this.setRail('deploy');
    this.selectedRelease.set({ project: this.projectName(), id });
  }

  constructor() {
    effect(() => {
      const target = resolveProjectSection(this.initialSection());
      const requested = new URLSearchParams(window.location.hash.split('?')[1] ?? '').get('view');
      const deepLinked = ['history', 'releases', 'operations', 'runbooks', 'telemetry'].includes(requested ?? '')
        ? requested as DeployView : null;
      this.deployView.update(view => target.deployView === 'steps' ? 'steps' : deepLinked && target.rail === 'deploy'
        ? deepLinked : (view === 'steps' ? 'overview' : view));
      this.activeRail.set(target.rail);
    });
  }

  hasCustomPanel(rail: ProjectRailKey): boolean {
    if (this.isSettingsRail(rail)) return true;
    if (rail === 'project-graph') return true;
    return RAILS_WITH_CUSTOM_PANEL.has(rail);
  }

  /** Settings and its tree sub-pages all render the one real settings panel. */
  isSettingsRail(rail: ProjectRailKey): boolean {
    return rail === 'settings' || rail.startsWith('settings/');
  }

  setRail(requested: ProjectRailKey): void {
    this.selectedRelease.set(null);
    const projectName = this.projectName();
    const { rail, deployView } = resolveProjectSection(requested);
    if (rail === 'deploy') this.deployView.set(deployView);
    this.activeRail.set(rail);
    this.tabState.open({
      kind: 'hub',
      projectName,
      // The hub tab keeps Deploy's Run steps view as its `pipeline` section.
      section: deployView === 'steps' ? 'pipeline' : rail,
      ...(rail === 'wiki' ? { wikiTarget: { kind: 'overview' } as const } : {}),
    });
  }

  /** Entering or leaving Run steps updates the tab section and thereby the route. */
  onDeployView(view: DeployView): void {
    const runSteps = view === 'steps';
    const changed = runSteps !== (this.deployView() === 'steps');
    this.deployView.set(view);
    if (changed) this.tabState.open({ kind: 'hub', projectName: this.projectName(), section: runSteps ? 'pipeline' : 'deploy' });
  }

  openWikiTarget(request: WikiTabNavigationRequest): void {
    this.tabState.open({
      kind: 'hub',
      projectName: this.projectName(),
      section: 'wiki',
      wikiTarget: request.target,
    }, request.reuse);
  }

  /**
   * Open the orchestrator feed overlay (same target as the legacy
   * project-shell feed button).
   */
  openFeed(): void {
    this.overlays.openOrchFeed(this.projectName());
  }

  openFeedFromDetail(intent: string): void {
    void intent;
    this.overlays.openOrchFeed(this.projectName());
  }

  openReport(report: { reportId: string }): void {
    this.overlays.openAnalysisReport(this.projectName(), report.reportId);
  }

  /**
   * AGT-2067 — open a configured URL as an embedded preview tab from the
   * Project URLs management page. Same `url-preview` tab the Explorer row
   * opens (open-or-focus by key), so both entry points land on one tab.
   */
  openUrlPreview(url: { id: string }): void {
    if (url.id === 'repo') {
      this.tabState.open({ kind: 'hub', projectName: this.projectName(), section: 'git' });
      return;
    }
    this.tabState.open({ kind: 'url-preview', projectName: this.projectName(), urlId: url.id }, 'new');
  }

  openWorkbench(workbench: WorkbenchListItem): void {
    if (!workbench.valid) return;
    this.tabState.open({
      kind: 'workbench',
      projectName: this.projectName(),
      workbenchId: workbench.id,
      title: workbench.title,
      key: workbench.key ?? undefined,
    }, 'replace-current');
  }

  /** Deck closes when the user closes the editor tab; the in-rail button only collapses navigation. */
  closeShell(): void {
    /* legacy output hook: ProjectShell owns navigation collapse internally */
  }

  onSecurityFollowUp(evt: unknown): void { void evt; }
  onSecurityOpenEvidence(evt: unknown): void { void evt; }
  onSecurityAuditQueued(evt: unknown): void { void evt; }
  onUxuiFollowUp(evt: unknown): void { void evt; }
  onUxuiActionQueued(evt: unknown): void { void evt; }
}
