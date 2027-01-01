import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of } from 'rxjs';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { firstLoad } from '../../../utils/first-load';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';

/** The fields of `GET /api/usage/cockpit` the panel reads (the footer's usage snapshot). */
interface QuotaWindow { readonly id: string; readonly label: string; readonly usedPct: number | null; readonly resetLabel: string | null }
interface CockpitRead {
  readonly clis?: readonly { readonly cliId: string; readonly windows: readonly QuotaWindow[] }[];
  readonly slots?: readonly { readonly name: string; readonly occupied: number | null; readonly capacity: number | null }[];
}
/** The field of `GET /api/operator/capacity` the panel reads. */
interface CapacityRead { readonly queuedCards?: readonly { readonly project: string; readonly outcome: string }[] }

/**
 * Overview Capacity panel (AGT-5020): the weekly quota per provider and the
 * Studio's run slots (`GET /api/usage/cockpit`, read once when the Overview
 * opens), and the Ready cards whose next pickup would not run their configured
 * route (`GET /api/operator/capacity`), limited to the header's workspace;
 * quota and slots are shared by every workspace. Operator sessions only, like both reads.
 */
@Component({
  selector: 'app-work-capacity',
  imports: [FirstLoadComponent],
  templateUrl: './work-capacity.html',
  styleUrl: './work-capacity.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkCapacityComponent {
  private readonly http = inject(HttpClient);
  private readonly scope = inject(WorkspaceScopeService);
  protected readonly snapshot = firstLoad(this.http.get<CockpitRead>('/api/usage/cockpit'));
  protected readonly clis = computed(() => (this.snapshot.value()?.clis ?? [])
    .map(cli => ({ cliId: cli.cliId, window: weeklyWindow(cli.windows) }))
    .filter((row): row is { cliId: string; window: QuotaWindow } => row.window !== null));
  protected readonly slots = computed(() => (this.snapshot.value()?.slots ?? [])
    .filter(slot => slot.capacity !== null && slot.capacity > 0));
  private readonly capacity = toSignal(this.http.get<CapacityRead>('/api/operator/capacity').pipe(
    map(response => response?.queuedCards ?? []),
    catchError(() => of(null)),
  ), { initialValue: null });
  protected readonly queue = computed(() => {
    const read = this.capacity();
    if (!read) return null;
    const cards = read.filter(card => this.scope.includes(card.project));
    const fallback = cards.filter(card => card.outcome === 'fallback').length;
    const wait = cards.filter(card => card.outcome === 'wait').length;
    return { total: cards.length, fallback, wait, other: cards.length - fallback - wait };
  });

  protected percent(value: number | null): number {
    return Math.max(0, Math.min(100, Math.round(value ?? 0)));
  }
}

/** The window the footer shows: the weekly one when the CLI reports it, else its first. */
function weeklyWindow(windows: readonly QuotaWindow[]): QuotaWindow | null {
  return windows.find(window => /week/i.test(window.id) || /week/i.test(window.label)) ?? windows[0] ?? null;
}
