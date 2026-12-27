import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import type { CliType } from '../../../../models/task.model';
import { ConceptHelpComponent } from '../../../../components/concept-help/concept-help.component';
import type { QuotaWindow } from '../../../../features/quota';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CliUsageQuotaRow } from '../../services/cli-usage.store';
import type {
  AdHocUsageAggregate,
  TokenSummaryAggregate,
  TokenTimeline,
  WorkspaceExpensiveJob,
} from '../../models/tokens.model';
import { formatCompactTokens, formatCompactUsd } from '../../token-number-format.util';
import { modelUsageRows, modelUsageTokens, type ModelUsageRow } from '../../services/model-usage-rows';
import { IconComponent } from '../../../../components/icon/icon.component';

interface SparkPoint {
  label: string;
  total: number;
  pct: number;
}

interface ProjectUsageRow {
  project: string;
  unattributed: boolean;
  slug: string;
  orchestratorLlmCalls: number;
  totalTokens: number;
  estimatedApiCostUsd: number;
}

/**
 * Full CLI-usage detail surface: routing headroom, token trend, per-CLI
 * quota windows / model spend / top sources, and the workspace's most
 * expensive tasks. Lives embedded inside the CLI-Management panel (the
 * "Settings-Dach"), reached from the status-bar usage modal's "Manage
 * usage caps" button. The status-bar quota strip itself opens a compact
 * per-CLI <app-cli-usage-modal> on click; this grouped surface is the
 * caps-editing roof behind it.
 *
 * Purely presentational - the shared `CliUsageStore` owns the polling
 * and feeds every input; `refreshAll` / `refreshOne` bubble back so the
 * host can re-probe.
 *
 * The "By project" rows are click-targets: each emits `openProjectSettings`
 * with the project name so the shell can route to that project's Settings
 * rail. Hover still shows the compact peek; the click is the only new
 * affordance (navigation stays shell-coordinated, never a leaf-side hash
 * write).
 */
@Component({
  selector: 'app-cli-usage-detail',
  standalone: true,
  imports: [IconComponent, ConceptHelpComponent, TooltipDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './cli-usage-detail.html',
  styleUrl: './cli-usage-detail.scss',
})
export class CliUsageDetailComponent {
  /** Workspace mode keeps project attribution and task totals while account
   * windows live on the dedicated per-CLI pages. */
  readonly workspaceOnly = input(false);
  readonly quotaRows = input<CliUsageQuotaRow[]>([]);
  readonly tokens = input<TokenSummaryAggregate | null>(null);
  readonly adhoc = input<AdHocUsageAggregate | null>(null);
  readonly timeline24h = input<TokenTimeline | null>(null);
  readonly timeline7d = input<TokenTimeline | null>(null);
  readonly expensiveJobs = input<WorkspaceExpensiveJob[]>([]);
  readonly refreshing = input<Record<string, boolean>>({});
  readonly refreshingAll = input(false);

  readonly refreshAll = output<Event>();
  readonly refreshOne = output<{ cliType: CliType; event: Event }>();
  /** Project name whose Settings rail the shell should open on a row click. */
  readonly openProjectSettings = output<string>();

  /**
   * Per-project orchestrator spend, busiest first. Each row is the
   * click-target that bubbles `openProjectSettings` so the shell can route
   * to that project's Settings rail (`#/projects/<slug>/settings`).
   */
  readonly projectRows = computed<ProjectUsageRow[]>(() => {
    const rows = this.tokens()?.byProject ?? [];
    return rows
      .filter((p) => !!p.project)
      .map((p) => ({
        project: p.project,
        unattributed: p.project === 'Unattributed one-shot jobs',
        slug: this.toSlug(p.project),
        orchestratorLlmCalls: p.orchestratorLlmCalls,
        totalTokens:
          p.inputTokens + p.outputTokens + p.cacheReadTokens + p.cacheCreationTokens,
        estimatedApiCostUsd: p.estimatedApiCostUsd,
      }))
      .sort((a, b) => b.totalTokens - a.totalTokens);
  });

  /** Mirror of the shell's `toProjectSlug` so testids/deep-links line up. */
  private toSlug(name: string): string {
    return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
  }

  headroom(row: CliUsageQuotaRow): string {
    if (row.primaryPct == null) return 'unknown';
    return `${Math.max(0, 100 - row.primaryPct)}%`;
  }

  projectTooltip(project: ProjectUsageRow): string {
    return `${project.project} · ${this.formatTokens(project.totalTokens)} tokens · ${project.orchestratorLlmCalls} calls · ${this.formatUsd(project.estimatedApiCostUsd)}`
      + (project.unattributed ? '' : ' - open project settings');
  }

  limitText(window: QuotaWindow): string {
    if (window.used !== null && window.limit !== null) {
      return `${window.used} / ${window.limit}${window.unit ? ' ' + window.unit : ''}`;
    }
    return 'absolute values unavailable';
  }

  costLabel(value: number, priced: boolean): string {
    return priced ? this.formatUsd(value) : 'Unknown';
  }

  formatTokens(n: number): string {
    return formatCompactTokens(n);
  }

  formatUsd(n: number): string {
    return formatCompactUsd(n);
  }

  modelRowsFor(cliType: CliType): ModelUsageRow[] {
    return modelUsageRows(cliType, this.tokens(), this.adhoc(), 'orchestrator', false).slice(0, 5);
  }

  readonly oneShotSources = computed(() => (this.adhoc()?.bySource ?? [])
    .filter(row => ['auto-tag', 'tagging', 'tag-maintenance', 'tag-classification-evaluation',
      'title-generation', 'summary-generation',
      'prompt-enhancement', 'commit-message', 'task-spawner', 'prompt-enrichment',
      'model-qualification', 'qualification'].includes(row.source)));

  topJobs(): WorkspaceExpensiveJob[] {
    return this.expensiveJobs().slice(0, 6);
  }

  spark24h(): SparkPoint[] {
    return this.sparkByBucket(this.timeline24h(), 24);
  }

  spark7d(): SparkPoint[] {
    const timeline = this.timeline7d();
    if (!timeline) return [];
    const byDay = new Map<string, number>();
    for (const cell of timeline.cells) {
      const key = (cell.bucketStart || '').slice(0, 10);
      if (!key) continue;
      byDay.set(key, (byDay.get(key) ?? 0) + cell.total);
    }
    return this.toSparkPoints(Array.from(byDay.entries()).slice(-7));
  }

  totalTokens(row: ModelUsageRow): number {
    return modelUsageTokens(row);
  }

  private sparkByBucket(timeline: TokenTimeline | null, limit: number): SparkPoint[] {
    if (!timeline) return [];
    const byBucket = new Map<string, number>();
    for (const cell of timeline.cells) {
      byBucket.set(cell.bucketStart, (byBucket.get(cell.bucketStart) ?? 0) + cell.total);
    }
    return this.toSparkPoints(Array.from(byBucket.entries()).slice(-limit));
  }

  private toSparkPoints(entries: [string, number][]): SparkPoint[] {
    const max = Math.max(1, ...entries.map(([, total]) => total));
    return entries.map(([label, total]) => ({ label, total, pct: Math.max(3, (total / max) * 100) }));
  }
}
