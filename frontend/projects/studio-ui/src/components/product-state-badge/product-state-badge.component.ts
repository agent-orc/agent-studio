import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '../status-indicator/status-indicator.component';
import {
  productStateDetail,
  productStateLabel,
  productStateTone,
  type ProductStateValue,
} from './product-state';

/**
 * The one product-state badge (AGT-4785): "Live on Production · 0.9.5",
 * "Released · 0.9.5", "On develop", "Planned" or "Changed on develop, not
 * released", on the shared status indicator. The tooltip lists every
 * environment with its release and product version, planned environments that
 * do not run the object yet, card counts and the object's own files. Cards,
 * documents, Wiki pages, instructions and releases reuse it with an entry of
 * `GET /api/product-state`.
 *
 *   <sui-product-state-badge [value]="entry" />
 */
@Component({
  selector: 'sui-product-state-badge, app-product-state-badge',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './product-state-badge.component.html',
  styleUrl: './product-state-badge.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProductStateBadgeComponent {
  readonly value = input.required<ProductStateValue>();
  /** Icon and text without the chip, for dense rows. */
  readonly compact = input(false);
  readonly testId = input('product-state-badge');

  readonly label = computed(() => productStateLabel(this.value()));
  readonly tone = computed(() => productStateTone(this.value()));
  readonly detail = computed(() => productStateDetail(this.value()));
}
