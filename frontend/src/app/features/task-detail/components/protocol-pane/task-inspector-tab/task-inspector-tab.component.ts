import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { SourceCitationsComponent } from '../../../../decision-records/source-citations/source-citations.component';
import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import type { PromptEnrichmentReport } from '../../../../../models/task.model';
import type { TaskRefinementEntry } from '../../../../run-timeline';
import { resolveProtocolImageSrc } from '../protocol-image-resolver';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { enrichmentStatusTone } from './task-inspector-status';

const ENRICHMENT_EXPANDED_KEY = 'taskboard.taskInspector.enrichmentExpanded';

@Component({
  selector: 'app-task-inspector-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, SourceCitationsComponent, MarkdownViewComponent, StatusIndicatorComponent],
  templateUrl: './task-inspector-tab.component.html',
  styleUrl: './task-inspector-tab.component.scss',
})
export class TaskInspectorTabComponent {
  readonly promptMarkdown = input<string>('');
  readonly enrichmentReport = input<PromptEnrichmentReport | null>(null);
  readonly refinements = input<readonly TaskRefinementEntry[]>([]);
  readonly jobId = input<string | null>(null);
  readonly projectName = input<string | null>(null);
  readonly watchPath = input<string | null>(null);
  readonly enrichmentExpanded = signal(readEnrichmentExpanded());
  readonly decisions = computed(() => {
    const report = this.enrichmentReport();
    if (!report) return [];
    return [
      ...(report.ruleBlocks ?? []).map((rule) => ({
        key: `${rule.source}/${rule.sourcePath}`,
        title: rule.version ? `${rule.id} · v${rule.version}` : rule.id,
        status: `${rule.decision} · ${rule.reason}`,
        source: `${rule.source} · ${rule.sourcePath}`,
        digest: rule.digestSha256,
        rulePath: rule.sourcePath.startsWith('.agent-studio/') ? rule.sourcePath : null,
      })),
      ...report.candidates.map((candidate) => ({
        key: candidate.id,
        title: candidate.title || candidate.id,
        status: `${candidate.decision} · ${candidate.reason} · ~${candidate.estimatedTokens} tokens`,
        source: candidate.source,
        digest: null,
        rulePath: null,
      })),
    ];
  });


  readonly imageResolver = computed<(src: string) => string>(() => {
    const jobId = this.jobId();
    const watchPath = this.watchPath();
    return (src: string) => resolveProtocolImageSrc(src, jobId, watchPath);
  });

  actorLabel(actor: TaskRefinementEntry['actor']): string {
    switch (actor) {
      case 'operator':
        return 'Operator';
      case 'agent':
        return 'Agent';
      default:
        return 'System';
    }
  }

  formatClock(iso: string): string {
    const date = new Date(iso);
    return Number.isNaN(date.getTime())
      ? iso
      : date.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
  }

  formatDateTime(iso: string): string {
    const date = new Date(iso);
    return Number.isNaN(date.getTime()) ? iso : date.toLocaleString('en-US');
  }

  readonly statusTone = enrichmentStatusTone;

  statusLabel(status: PromptEnrichmentReport['status']): string {
    switch (status) {
      case 'enriched':
        return 'Enriched';
      case 'fallback-unenriched':
        return 'Fallback';
      case 'blocked':
        return 'Blocked';
      default:
        return 'Unchanged';
    }
  }

  toggleEnrichmentReport(): void {
    const expanded = !this.enrichmentExpanded();
    this.enrichmentExpanded.set(expanded);
    writeEnrichmentExpanded(expanded);
  }

  messageCount(report: PromptEnrichmentReport): number {
    return report.warnings.length + report.errors.length + (report.ruleWarnings?.length ?? 0);
  }

  formatCost(report: PromptEnrichmentReport): string {
    const cost = report.cost.appendedInputUsd;
    if (cost == null) return 'Unknown';
    return this.formatUsd(cost);
  }

  formatUsd(cost: number): string {
    return `$${cost.toFixed(cost > 0 && cost < 0.0001 ? 6 : 4)}`;
  }
}

function readEnrichmentExpanded(): boolean {
  if (typeof sessionStorage === 'undefined') return false;
  try {
    return sessionStorage.getItem(ENRICHMENT_EXPANDED_KEY) === '1';
  } catch {
    return false;
  }
}

function writeEnrichmentExpanded(expanded: boolean): void {
  if (typeof sessionStorage === 'undefined') return;
  try {
    sessionStorage.setItem(ENRICHMENT_EXPANDED_KEY, expanded ? '1' : '0');
  } catch {
    // Session persistence is best-effort; the disclosure still works in memory.
  }
}
