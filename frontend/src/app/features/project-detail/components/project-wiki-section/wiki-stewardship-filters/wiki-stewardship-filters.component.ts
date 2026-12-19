import { ChangeDetectionStrategy, Component, computed, input, model } from '@angular/core';
import type { ProductStateValue } from '@studio/ui';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import type { WikiTreeNode } from '../../../../../models/project-docs.model';
import {
  WIKI_STEWARDSHIP_FILTER_NONE,
  type WikiProductStateFilter,
  type WikiStewardshipFilter,
  wikiFilterActive,
  wikiStewardshipOptions,
} from '../wiki-stewardship';

/**
 * Kind, owner and product state filters of the Wiki tree (AGT-4786): three
 * native selects with page counts, and a clear button while one is set.
 */
@Component({
  selector: 'app-wiki-stewardship-filters',
  standalone: true,
  imports: [StudioIconComponent, TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './wiki-stewardship-filters.component.html',
  styleUrl: './wiki-stewardship-filters.component.scss',
})
export class WikiStewardshipFiltersComponent {
  readonly roots = input.required<readonly WikiTreeNode[]>();
  readonly states = input<ReadonlyMap<string, ProductStateValue>>(new Map());
  readonly filter = model<WikiStewardshipFilter>(WIKI_STEWARDSHIP_FILTER_NONE);

  readonly options = computed(() => wikiStewardshipOptions(this.roots(), this.states()));
  readonly active = computed(() => wikiFilterActive(this.filter()));

  set(field: 'kind' | 'owner', value: string): void {
    this.filter.update(filter => ({ ...filter, [field]: value }));
  }

  setState(value: string): void {
    this.filter.update(filter => ({ ...filter, state: value as WikiProductStateFilter }));
  }

  clear(): void {
    this.filter.set(WIKI_STEWARDSHIP_FILTER_NONE);
  }
}
