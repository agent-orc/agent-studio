import { ChangeDetectionStrategy, Component, type ElementRef, computed, effect, inject, input, output, viewChild } from '@angular/core';
import type { DecisionsView } from '../../../core/navigation/studio-tab';
import type { DecisionTaskLink } from '../decision-desk/decision-detail';
import { DecisionDeskComponent } from '../decision-desk/decision-desk';
import { DecisionActivityComponent } from '../decision-activity/decision-activity';
import { R3CountsService } from '../services/r3-counts.service';
import { DecisionListReads } from './decision-list-reads';

type OwnerRequest = Parameters<DecisionDeskComponent['openOwner']['emit']>[0];

@Component({
  selector: 'app-decisions-area',
  imports: [DecisionDeskComponent, DecisionActivityComponent],
  providers: [DecisionListReads],
  templateUrl: './decisions-area.html',
  styleUrl: './decisions-area.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionsAreaComponent {
  readonly view = input.required<DecisionsView>();
  readonly pageHeading = input<ElementRef<HTMLElement>>();
  readonly allowed = input(false);
  readonly openShortcuts = output<void>();
  readonly openOwner = output<OwnerRequest>();
  readonly openLinkedTask = output<{ task: DecisionTaskLink; event: MouseEvent }>();
  readonly openStandingGrants = output<void>();
  readonly showLog = output<void>();
  readonly desk = viewChild(DecisionDeskComponent);

  protected readonly r3 = inject(R3CountsService);
  private readonly reads = inject(DecisionListReads);
  readonly tabCounts = computed<Partial<Record<'log' | 'changes', number>>>(() => ({
    log: this.reads.logEntries()?.length,
    changes: this.reads.changes.hasValue() ? this.reads.changes.value().length : undefined,
  }));

  constructor() {
    effect(() => this.reads.allowed.set(this.allowed()));
  }

  protected readonly deskView = computed(() => {
    switch (this.view()) {
      case 'log': return 'answered' as const;
      case 'changes': return 'changes' as const;
      default: return 'open' as const;
    }
  });
}
