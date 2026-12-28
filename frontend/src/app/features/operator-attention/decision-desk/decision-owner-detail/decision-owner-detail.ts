import { ChangeDetectionStrategy, Component, computed, inject, input, resource } from '@angular/core';
import type { OperatorAttentionItem } from '../../models/operator-attention.model';
import { evidenceHref, evidenceValue } from '../decision-detail';
import { OwnerAcceptanceService } from '../owner-acceptance.service';

const PICTURE = /\.(png|jpe?g|webp|gif|svg)$/i;

/** The result, the pictures and the full finding of one finished card, read when its row opens. */
@Component({
  selector: 'app-decision-owner-detail',
  templateUrl: './decision-owner-detail.html',
  styleUrl: './decision-owner-detail.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionOwnerDetailComponent {
  readonly item = input.required<OperatorAttentionItem>();
  private readonly acceptance = inject(OwnerAcceptanceService);

  // The desk polls its list; only another occurrence reads the delivery again.
  private readonly occurrence = computed(() => this.item(),
    { equal: (a, b) => a.id === b.id && a.observedAt === b.observedAt });
  protected readonly detail = resource({
    params: () => this.occurrence(),
    loader: ({ params }) => this.acceptance.read(params),
  });
  private readonly value = computed(() => this.detail.hasValue() ? this.detail.value() : null);
  protected readonly text = computed(() => this.value()?.shortText?.trim() || null);
  private readonly results = computed(() => (evidenceValue(this.value()?.delivery?.results) ?? [])
    .flatMap(file => {
      const href = evidenceHref(file.link);
      return href ? [{ name: file.path, href }] : [];
    }));
  protected readonly pictures = computed(() => this.results().filter(file => PICTURE.test(file.name)));
  protected readonly files = computed(() => this.results().filter(file => !PICTURE.test(file.name)));
  protected readonly more = computed(() => (this.value()?.delivery?.totals?.results ?? 0)
    - (evidenceValue(this.value()?.delivery?.results) ?? []).length);
  /** Every fact behind the reason sentence, in the words of the review. */
  protected readonly findings = computed(() => [...new Set((this.value()?.delivery?.review.acceptanceHint?.reasons ?? [])
    .flatMap(reason => reason.facts.map(fact => fact.finding?.trim() || fact.detail)))]);
  protected readonly report = computed(() => {
    const link = this.value()?.delivery?.stop?.report;
    const href = link && evidenceHref(link);
    return href ? { label: link.label, href } : null;
  });
}
