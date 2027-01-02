import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { shortModelName } from '../../../../../services/format.util';
import { counted } from '../../models/round-text';
import type { LookupResult, VoiceLookup } from '../../../../voice-conversation';

const CARD_KEY = /^[A-Z][A-Z0-9]*-\d+$/;
const MARKS: Readonly<Record<LookupResult['mark'], { label: string; tone: StatusTone }>> = {
  proven: { label: 'Proven', tone: 'success' },
  derived: { label: 'Derived', tone: 'info' },
  unknown: { label: 'Not found out', tone: 'warning' },
};
const STATES: Readonly<Record<VoiceLookup['state'], { label: string; tone: StatusTone }>> = {
  checking: { label: 'Checking', tone: 'running' },
  done: { label: 'Answered', tone: 'success' },
  stopped: { label: 'Stopped', tone: 'neutral' },
  failed: { label: 'Failed', tone: 'danger' },
};

/** One question to the strong model: its progress, then the checked answer. This box counts; the voice sums it up. */
@Component({
  selector: 'app-round-lookup',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-lookup.html',
  styleUrl: './round-lookup.scss',
})
export class RoundLookupComponent {
  readonly lookup = input.required<VoiceLookup>();
  readonly now = input.required<number>();
  readonly stopLookup = output<number>();

  protected readonly state = computed(() => {
    const { result, state } = this.lookup();
    return result ? MARKS[result.mark] ?? MARKS.unknown : STATES[state];
  });
  protected readonly facts = computed(() => {
    const { model, startedAt, endedAt } = this.lookup();
    const seconds = Math.max(0, Math.floor(((endedAt ?? this.now()) - startedAt) / 1000));
    return [model ? shortModelName(model) : null, counted(seconds, 'second', 'seconds')].filter(Boolean).join(', ');
  });
  protected readonly sources = computed(() => (this.lookup().result?.sources ?? []).map(name => ({
    name, href: CARD_KEY.test(name) ? withRouteSegment(window.location.hash, `/tasks/${name}`) : null,
  })));
}
