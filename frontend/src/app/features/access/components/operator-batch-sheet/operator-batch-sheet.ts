import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { routeSegmentOf, withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { formatAccessTime } from '../../models/access.model';
import { instructionSourceLabel, isUntrustedSource } from '../../models/operator-approval.model';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { OperatorBatchesService } from '../../services/operator-batches.service';
import type { OperatorBatch, OperatorBatchItem } from '../../models/operator-batch.model';
import { AccessOperatorApprovalsComponent } from '../access-operator-approvals/access-operator-approvals.component';

@Component({
  selector: 'app-operator-batch-sheet',
  imports: [OwnerStepUpComponent, DialogComponent, AccessOperatorApprovalsComponent],
  templateUrl: './operator-batch-sheet.html',
  styleUrl: './operator-batch-sheet.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OperatorBatchSheetComponent {
  readonly service = inject(OperatorBatchesService);
  readonly focused = signal<string | null>(null);
  readonly single = signal(false);
  readonly selected = signal<ReadonlySet<number>>(new Set());
  readonly batch = computed(() => this.service.batches().find(batch => batch.id === this.focused()));
  readonly pending = computed(() => this.service.batches().filter(batch => batch.state === 'pending'));
  readonly time = formatAccessTime;
  readonly sourceText = instructionSourceLabel;
  readonly untrusted = isUntrustedSource;
  readonly executed = computed(() => this.batch()?.items.filter(item => item.state === 'executed').length ?? 0);
  /** AGT-4743: the items the Owner can select; the others say why not. */
  readonly selectable = computed(() => this.batch()?.items.filter(item => !item.refusal).map(item => item.index) ?? []);
  readonly allSelected = computed(() => this.selectable().length > 0
    && this.selectable().every(index => this.selected().has(index)));
  readonly classLabels: Readonly<Partial<Record<string, string>>> = {
    'cards.accept-override': 'Accept with review reservations',
    'cards.archive-override': 'Archive without protected delivery',
  };
  readonly close = () => {
    this.focused.set(null);
    this.service.stepUp.set(null);
    this.single.set(false);
    this.selected.set(new Set());
    const route = routeSegmentOf(window.location.hash);
    if (!route) return;
    const [path, query] = route.split('?');
    const parameters = new URLSearchParams(query ?? '');
    parameters.delete('batch');
    parameters.delete('approval');
    const hash = withRouteSegment(window.location.hash, `${path}${parameters.size ? `?${parameters}` : ''}`);
    window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search + hash);
  };

  constructor() {
    const follow = async () => {
      await this.service.load();
      const query = new URLSearchParams(routeSegmentOf(window.location.hash)?.split('?')[1] ?? '');
      this.single.set(query.has('approval'));
      const batch = this.service.batches().find(batch => batch.id === query.get('batch'));
      if (batch) this.open(batch);
    };
    void follow();
    window.addEventListener('hashchange', follow);
    const poll = setInterval(() => { if (this.focused()) void this.service.load(); }, 5000);
    inject(DestroyRef).onDestroy(() => { window.removeEventListener('hashchange', follow); clearInterval(poll); });
  }

  open(batch: OperatorBatch): void {
    this.service.stepUp.set(null);
    this.focused.set(batch.id);
    this.selected.set(new Set(batch.items.filter(item => !item.refusal).map(item => item.index)));
  }
  toggleAll(checked: boolean): void {
    this.select(new Set(checked ? this.selectable() : []));
  }
  toggle(index: number, checked: boolean): void {
    const next = new Set(this.selected());
    if (checked) next.add(index); else next.delete(index);
    this.select(next);
  }
  /** Another selection is another decision, so a waiting confirmation is dropped. */
  private select(items: ReadonlySet<number>): void {
    this.service.stepUp.set(null);
    this.selected.set(items);
  }
  link(item: OperatorBatchItem): string {
    return window.location.pathname + withRouteSegment('', `/tasks/${encodeURIComponent(item.request.card)}`);
  }
  async decide(approve: boolean): Promise<void> {
    const batch = this.batch();
    if (!batch || this.service.busy()) return;
    const agent = batch.principalName ?? batch.actor;
    const count = this.selected().size;
    const decision = this.service.target(batch.id, [...this.selected()], approve, approve
      ? `You confirm: run ${count} ${count === 1 ? 'item' : 'items'} of this batch by ${agent}.` : `You confirm: reject this batch by ${agent}.`);
    // A batch at a lower level can still be refused when the level was raised since; the service then asks too.
    if (batch.level === 'second-factor') this.service.stepUp.set(decision);
    else await this.service.decide(decision);
  }
}
