import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ProductStateBadgeComponent } from '@studio/ui';
import {
  InstructionDetail,
  groupByRelease,
} from '../../../../services/instruction-catalog.service';
import { instructionStateLines } from '../instruction-catalogue/instruction-product-state';

/**
 * Owner and history by release of one instruction (AGT-4787): every commit
 * that changed it, grouped by the first release tag that contains it, under
 * its product state (AGT-4817): "revision live on PROD since …; changed on
 * develop since …".
 * Shared by the prompt detail and the detail of skills, agent docs and charters.
 */
@Component({
  selector: 'app-instruction-release-history',
  standalone: true,
  imports: [DatePipe, ProductStateBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './instruction-release-history.component.html',
  styleUrl: './instruction-release-history.component.scss',
})
export class InstructionReleaseHistoryComponent {
  readonly detail = input.required<InstructionDetail>();

  readonly groups = computed(() => groupByRelease(this.detail().history));
  readonly stateLines = computed(() => {
    const state = this.detail().item.productState;
    return state ? instructionStateLines(state) : [];
  });

  readonly ownerLabel = computed(() => {
    const item = this.detail().item;
    if (!item.owner) return 'Unowned';
    const title = item.ownerTitle ?? item.owner;
    switch (item.ownerSource) {
      case 'package': return `${title} (declared by the package)`;
      case 'inherited': return `${title} (owner of the overridden prompt)`;
      case 'override': return `${title} (recorded with the override)`;
      case 'type-default': return `${title} (default owner of this type)`;
      default: return title;
    }
  });

  releaseLabel(release: string | null): string {
    if (release) return `Released in ${release}`;
    return this.detail().historyStatus.releasesKnown ? 'Changed since the last release' : 'Release not known';
  }

  shortSha(sha: string): string {
    return sha.slice(0, 8);
  }
}
