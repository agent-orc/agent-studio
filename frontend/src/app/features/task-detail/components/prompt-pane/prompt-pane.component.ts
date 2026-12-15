import { ChangeDetectionStrategy, Component, ViewChild, computed, effect, inject, input, linkedSignal, output, signal } from '@angular/core';
import { LayoutPanesService } from '../../services/layout-panes.service';
import type { CliType, PromptEnrichmentReport, TaskArtifact, TaskArtifactKind, TaskInfo, TaskPromptHistoryEntry, TaskTitleHistoryEntry, ReviewEvidenceEntry, ReviewEvidenceSource } from '../../../../models/task.model';
import type { CliModelInfo } from '../../../cli';
import type { TaskRefinementEntry } from '../../../run-timeline';
import type { TaskScreenshot } from '../../../screenshots/models/screenshots.model';
import { ScreenshotStripComponent } from '../../../screenshots/components/screenshot-strip/screenshot-strip.component';
import { ReviewEvidencePanelComponent } from '../protocol-pane/review-evidence-panel/review-evidence-panel.component';
import { QualityPanelComponent } from './quality-panel/quality-panel.component';
import { CodeReviewPanelComponent } from '../protocol-pane/code-review-panel/code-review-panel.component';
import { PaneHeaderComponent } from '@studio/ui/components/pane-header/pane-header.component';
import { PaneTabsComponent, type PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { DocsTabComponent } from './docs-tab/docs-tab.component';
import { TaskInspectorTabComponent } from '../protocol-pane/task-inspector-tab/task-inspector-tab.component';
import { OverviewPaneComponent } from './overview-pane/overview-pane.component';
import { TaskTimelinePaneComponent } from '../../../task-timeline/components/task-timeline-pane/task-timeline-pane.component';
import { CycleTimeTaskRunTimeComponent } from '../../../project-cycle-time';
import type { ProtocolVerdict } from '../protocol-pane/protocol-verdict';
import { TaskArtifactLinksDirective } from '../task-artifact-links/task-artifact-links.directive';
import { TestEvidenceStatusComponent, visibleTestEvidence } from '../../../test-evidence';
import { DetailKeyboardSurfaceDirective } from '../detail-keyboard-surface/detail-keyboard-surface.directive';
import { buildPromptTabs, isPromptPaneTabId, nextPromptPaneTabForJobSwitch, type PromptPaneTabId } from './prompt-tabs.model';
import { ConceptReviewTabComponent } from '../concept-review-tab/concept-review-tab.component';
export { buildPromptTabs, nextPromptPaneTabForJobSwitch } from './prompt-tabs.model';
export type { PromptPaneTabId } from './prompt-tabs.model';
import type { ResourceName } from '../../../../models/task-core.model';
import { idleResources, resourceReasonLabel, shownResourceState, type ResourceStates } from '../../state/task-resource-states';

/** Display-grouping for the Evidence tab, modeled after the reference layout. */
interface EvidenceSection {
  key: ReviewEvidenceSource;
  label: string;
  /** Optional brand-accent token; falls back to `--studio-accent`. */
  accent: 'var(--accent-2)' | 'var(--accent-3)' | 'var(--accent-4)' | 'var(--studio-accent)' | 'var(--accent-warn)';
  entries: ReviewEvidenceEntry[];
}

/**
 * The tabs of one Increment 3 task pane (AGT-5021): Brief shows Overview,
 * Prompt and Docs, Runs shows Pipeline and Timeline, Review shows Evidence
 * and Code Review, and a concept card's Concept pane its concept review.
 */
@Component({
  selector: 'app-prompt-pane',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DocsTabComponent, TaskInspectorTabComponent, OverviewPaneComponent, TaskTimelinePaneComponent, PaneHeaderComponent, PaneTabsComponent, ScreenshotStripComponent, ReviewEvidencePanelComponent, QualityPanelComponent, CodeReviewPanelComponent, TestEvidenceStatusComponent, TaskArtifactLinksDirective, DetailKeyboardSurfaceDirective, CycleTimeTaskRunTimeComponent, ConceptReviewTabComponent],
  templateUrl: './prompt-pane.component.html',
  styleUrls: ['./prompt-pane.component.scss']
})
export class PromptPaneComponent {
  @ViewChild(DetailKeyboardSurfaceDirective)
  private keyboardSurface?: DetailKeyboardSurfaceDirective;

  readonly markdown = input<string>('');
  readonly history = input<TaskPromptHistoryEntry[]>([]);
  readonly titleHistory = input<TaskTitleHistoryEntry[]>([]);
  readonly reviewEvidence = input<ReviewEvidenceEntry[]>([]);
  readonly otherReviewEvidence = computed(() => this.reviewEvidence().filter(entry => !entry.id.startsWith('quality-studio:')));
  readonly screenshots = input<TaskScreenshot[]>([]);
  readonly artifacts = input<TaskArtifact[]>([]);
  readonly job = input<TaskInfo | null>(null);
  /** The tabs of the pane this instance renders, first tab first. */
  readonly tabIds = input<readonly PromptPaneTabId[]>(['overview']);
  readonly sectionHeading = input<string | null>(null);
  readonly panelId = input('pane-prompt-panel');
  readonly ariaLabel = input('Task pane tabs');
  readonly enrichmentReport = input<PromptEnrichmentReport | null>(null);
  readonly refinements = input<readonly TaskRefinementEntry[]>([]);
  readonly isRunning = input(false);
  readonly jobId = input<string | null>(null);
  readonly archived = input(false);
  readonly watchPath = input<string | null>(null);
  readonly availableModels = input<readonly CliModelInfo[]>([]);
  /** Optimistic CLI + model values from the deck, so the Pipeline's core row
   *  reflects a fresh change before the detail re-fetch (ADR-0046). */
  readonly cliTypeOverride = input<CliType | null | undefined>(undefined);
  readonly modelOverride = input<string | null | undefined>(undefined);
  /** The tab the Studio route or the last tab choice asks for; used when this pane shows it. */
  readonly routeTab = input<PromptPaneTabId | null>(null);
  readonly runOutcome = input<ProtocolVerdict | null>(null);

  readonly artifactLinkContext = computed(() => ({
    jobId: this.jobId(),
    watchPath: this.watchPath(),
  }));

  readonly save = output<string>();
  readonly evidenceAcknowledge = output<{ entry: ReviewEvidenceEntry; acknowledged: boolean }>();
  readonly evidenceCreateFollowup = output<ReviewEvidenceEntry>();
  /** Forwarded from the Overview tab's compact References section after a
   *  successful reference write so the parent can re-fetch the detail. */
  readonly referencesChanged = output<void>();
  readonly activeTabChange = output<PromptPaneTabId>();
  readonly retryResource = output<ResourceName>();
  readonly retryScreenshots = output<void>();
  readonly retryArtifacts = output<void>();
  readonly screenshotsLoadError = input(false);
  readonly artifactsLoadError = input(false);
  readonly resourceStates = input<ResourceStates>(idleResources());
  readonly reviewAttemptRequested = output<string>();

  /**
   * The active tab: the routed tab when this pane shows it, else the pane's
   * first tab. A switch to another task lands on the first tab again; within
   * the same task (refreshes, status updates) the selected tab persists.
   */
  readonly activeTab = linkedSignal<PromptPaneTabId>(() => {
    const routeTab = this.routeTab();
    const tabs = this.tabIds();
    return routeTab && tabs.includes(routeTab) ? routeTab : tabs[0];
  });
  readonly docFocusRequest = signal<{ kind?: TaskArtifactKind; fileName?: string; requestId: number } | null>(null);
  readonly docsTaskKey = signal<string | null>(null);
  readonly codeReviewTaskKey = signal<string | null>(null);
  readonly evidenceTaskKey = signal<string | null>(null);
  private documentRequestId = 0;

  private lastJobKey: string | null = null;
  private resetTabOnJobSwitch = effect(() => {
    const key = this.job()?.taskKey ?? null;
    const tabs = this.tabIds();
    const routed = this.routeTab();
    const initialTab = routed && tabs.includes(routed) ? routed : tabs[0];
    const nextTab = nextPromptPaneTabForJobSwitch(this.activeTab(), this.lastJobKey, key, initialTab);
    if (nextTab !== this.activeTab()) {
      this.activeTab.set(nextTab);
    }
    this.lastJobKey = key;
  });

  /** The host loads each tab's resources (history, review evidence) from this. */
  private readonly announceTab = effect(() => {
    if (!this.sectionHeading()) this.activeTabChange.emit(this.activeTab());
  });

  private rememberVisitedTabs = effect(() => {
    const key = this.job()?.taskKey;
    if (this.activeTab() === 'description' && key) this.docsTaskKey.set(key);
    if (this.activeTab() === 'code-review' && key) this.codeReviewTaskKey.set(key);
    if (this.activeTab() === 'evidence' && key) this.evidenceTaskKey.set(key);
  });

  tabProblem(name: ResourceName): string | null {
    const state = shownResourceState(this.resourceStates()[name]);
    return ['error', 'stale', 'unavailable'].includes(state.phase)
      ? resourceReasonLabel(state.reason) : null;
  }

  setTab(tab: PromptPaneTabId): void {
    if (!this.tabIds().includes(tab)) return;
    this.activeTab.set(tab);
    if (this.sectionHeading()) this.activeTabChange.emit(tab);
  }

  /**
   * Consume a cross-pane tab request (e.g. the git pane's commit-row
   * code-review badge, AGT-1995). Reading the shared layout signal here
   * rather than taking an imperative call means a request raised while this
   * pane was hidden is still honoured: the pane re-renders on reveal and
   * this effect picks the pending request up on creation, then clears it.
   */
  private readonly layout = inject(LayoutPanesService);
  private readonly requestedTabEffect = effect(() => {
    const requested = this.layout.requestedPromptTab();
    if (!requested || !this.tabIds().includes(requested)) return;
    this.onPromptTabChange(requested);
    const anchor = this.layout.requestedPromptAnchor();
    if (anchor) this.docFocusRequest.set(anchor as { kind?: TaskArtifactKind; fileName?: string; requestId: number });
    this.layout.requestedPromptTab.set(null);
    this.layout.requestedPromptAnchor.set(null);
  });

  /** Type-safe bridge from the generic pane-tabs `tabChange` event. */
  onPromptTabChange(id: string): void {
    if (isPromptPaneTabId(id)) this.setTab(id);
  }

  openDocument(fileName: string): void {
    if (!this.tabIds().includes('description')) {
      this.layout.openPromptTab('description', undefined, fileName);
      return;
    }
    this.setTab('description');
    this.docFocusRequest.set({ fileName, requestId: ++this.documentRequestId });
    this.focusTabSurface();
  }

  focusTabSurface(): void {
    this.keyboardSurface?.focus();
  }

  /** Total visual-evidence count for the Evidence-tab badge. */
  readonly visualEvidenceCount = computed(() => this.screenshots().length);
  readonly testEvidence = computed(() => {
    const job = this.job();
    return job ? visibleTestEvidence(job) : null;
  });

  /** Total document count for the Docs-tab badge (only shown when > 1). */
  readonly filesCount = computed(() => this.artifacts().length);

  /**
   * Tab definitions for the shared {@link PaneTabsComponent}.
   * NB: the `description` id is preserved (with its `prompt-tab-description`
   * testid) for backward-compat with pre-F48 specs; the user-facing label
   * is now "Docs" since the tab leads with readable outcomes while preserving
   * access to every supported source file in the job folder.
   */
  readonly promptTabs = computed<readonly PaneTabDef[]>(() =>
    buildPromptTabs(this.tabIds(), this.filesCount(), this.visualEvidenceCount()));

  /** Evidence entries grouped into the reference's Evidence-tab sections. */
  readonly evidenceSections = computed<EvidenceSection[]>(() => {
    const entries = this.reviewEvidence();
    const sections: EvidenceSection[] = [
      { key: 'code-review',    label: 'Code Review',  accent: 'var(--accent-3)', entries: [] },
      { key: 'security-audit', label: 'Security',     accent: 'var(--accent-warn)', entries: [] },
      { key: 'task-check',     label: 'Task Checks',  accent: 'var(--accent-2)', entries: [] },
      { key: 'human-note',     label: 'Human Notes',  accent: 'var(--accent-4)', entries: [] },
      { key: 'other',          label: 'Other',        accent: 'var(--studio-accent)', entries: [] },
    ];
    const byKey = new Map(sections.map(s => [s.key, s]));
    for (const e of entries) byKey.get(e.source)?.entries.push(e);
    return sections.filter(s => s.entries.length > 0);
  });

  /** Maps severity to its semantic treatment class. */
  severityClass(sev: ReviewEvidenceEntry['severity']): string {
    return sev === 'high' ? 'pass-fail' : sev === 'warn' ? 'pass-defer' : 'pass-info';
  }
}
