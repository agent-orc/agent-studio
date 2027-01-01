import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import {
  ProductStateBadgeComponent,
  productStateDetail,
  productStateLabel,
  productStateTone,
  type ProductStateValue,
} from '@studio/ui';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { IdentityChipComponent } from '../../../../../components/identity-chip/identity-chip.component';
import type { WikiPageStewardship } from '../../../../../models/project-docs.model';
import { wikiKindLabel, wikiOwnerLabel, wikiSourceHint } from '../wiki-stewardship';
import { IconComponent } from '../../../../../components/icon/icon.component';

/**
 * Kind chip, owner team member and product state badge of one Wiki page
 * (AGT-4786). The page header and folder rows show all three in full; tree
 * rows use the compact form, where the owner is a team member glyph and the
 * product state a dot in the badge's tone, each with the full text as tooltip. An unset kind, a missing owner and an unknown product state
 * render nothing, so a row never shows a speculative block.
 */
@Component({
  selector: 'app-wiki-page-stewardship',
  standalone: true,
  imports: [IconComponent, IdentityChipComponent, ProductStateBadgeComponent, TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './wiki-page-stewardship.component.html',
  styleUrl: './wiki-page-stewardship.component.scss',
})
export class WikiPageStewardshipComponent {
  readonly stewardship = input<WikiPageStewardship | null | undefined>(null);
  readonly productState = input<ProductStateValue | null | undefined>(null);
  readonly compact = input(false);
  readonly testId = input('wiki-page-stewardship');

  readonly kindLabel = computed(() => wikiKindLabel(this.stewardship()?.kind));
  readonly kindTooltip = computed(() => {
    const hint = wikiSourceHint(this.stewardship()?.kindSource);
    return `Kind: ${this.kindLabel()}${hint ? ` (${hint})` : ''}`;
  });
  readonly ownerLabel = computed(() => wikiOwnerLabel(this.stewardship()));
  readonly ownerTooltip = computed(() => {
    const value = this.stewardship();
    const hint = wikiSourceHint(value?.ownerSource);
    const contributors = value?.contributors?.length ? `\nContributors: ${value.contributors.join(', ')}` : '';
    return `Owner${hint ? ` (${hint})` : ''}${contributors}`;
  });
  readonly state = computed(() => {
    const value = this.productState();
    return value && value.state !== 'unknown' ? value : null;
  });
  readonly stateLabel = computed(() => {
    const value = this.state();
    return value ? productStateLabel(value) : '';
  });
  readonly stateTone = computed(() => {
    const value = this.state();
    return value ? productStateTone(value) : 'neutral';
  });
  readonly stateDetail = computed(() => {
    const value = this.state();
    return value ? productStateDetail(value) : '';
  });
}
