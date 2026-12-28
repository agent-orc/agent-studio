import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { evidenceHref } from '../decision-detail';
import { DecisionOwnerDetailComponent } from '../decision-owner-detail/decision-owner-detail';
import type { WaitingRow } from '../decision-waiting';

/** AGT-5490: what one finished card changed, why it waits for the Owner, and its evidence in place. */
@Component({
  selector: 'app-decision-owner-reason',
  imports: [DisclosureMarkerComponent, DecisionOwnerDetailComponent],
  templateUrl: './decision-owner-reason.html',
  styleUrl: './decision-owner-reason.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionOwnerReasonComponent {
  readonly row = input.required<WaitingRow>();
  protected readonly item = computed(() => this.row().decision!.item);
  protected readonly acceptance = computed(() => this.item().ownerAcceptance);
  protected readonly checkHref = computed(() => {
    const check = this.acceptance()?.laterCheck;
    return check ? evidenceHref({ label: check.sentence, href: check.href }) : null;
  });
  protected readonly open = signal(false);
}
