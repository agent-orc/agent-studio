import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { formatTokens } from '../../../../services/format.util';
import type { UsageBreakdown, UsageMedianDelta } from '../../hover-inspector.model';
import { formatDelta, formatInspectorDuration, formatShare } from '../../inspector-format.util';

/**
 * Token and cost breakdown of a card or run (AGT-5028): tokens by kind,
 * cache share, calls and duration, one row per model and the difference to
 * the median of comparable cards. Rows the source lacks are left out.
 */
@Component({
  selector: 'app-usage-inspector-panel',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './usage-inspector-panel.component.html',
  styleUrl: './usage-inspector-panel.component.scss',
})
export class UsageInspectorPanelComponent {
  readonly breakdown = input.required<UsageBreakdown>();
  readonly median = input<UsageMedianDelta | null>(null);
  readonly analysisHref = input<string | null>(null);

  readonly tokens = formatTokens;
  readonly share = formatShare;

  readonly activity = computed(() => {
    const value = this.breakdown();
    const parts: string[] = [];
    if (value.calls != null) parts.push(`${value.calls} call${value.calls === 1 ? '' : 's'}`);
    if (value.durationMs != null) parts.push(formatInspectorDuration(value.durationMs));
    return parts.join(' · ');
  });

  readonly medianLabel = computed(() => {
    const value = this.median();
    if (!value) return null;
    return `${formatDelta(value.delta)} vs. ${value.basis} (${formatTokens(value.medianTokens)} tok)`;
  });

  barWidth(share: number): string {
    return `${Math.max(share * 100, 0.5).toFixed(2)}%`;
  }
}
