import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { FilterSelectComponent } from '../../../../components/filter-select/filter-select.component';
import { IconComponent } from '../../../../components/icon/icon.component';
import { WorkspaceViewComponent } from '../../../../components/workspace-view/workspace-view.component';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { ImprovementsService } from '../../services/improvements.service';
import { ImprovementWayComponent } from '../improvement-way/improvement-way.component';
import { changeText, dayLabel, figure, outcomeBadge, reasonLabel, redText, waitText } from './improvements-format';

const FIRST_ROWS = 8;
const CLOSED_CHECKS = 10;

/**
 * Improvements of one project (AGT-5423): where the time goes, which cards
 * change it, what helped, each card in six steps (AGT-5598), and why the tests of a card missed a fault (AGT-5584).
 * Read-only; each request is sent once per project and fails and retries on its own.
 */
@Component({
  selector: 'app-improvements-page',
  imports: [DisclosureMarkerComponent, FilterSelectComponent, IconComponent, ImprovementWayComponent, StatusIndicatorComponent, WorkspaceViewComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './improvements-page.component.html',
  styleUrl: './improvements-page.component.scss',
})
export class ImprovementsPageComponent {
  private readonly api = inject(ImprovementsService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly scope = inject(WorkspaceScopeService);

  readonly projectName = input.required<string>();

  protected readonly losses = rxResource({ params: this.projectName, stream: ({ params }) => this.api.losses(params) });
  protected readonly cards = rxResource({ params: this.projectName, stream: ({ params }) => this.api.cards(params) });
  protected readonly missed = rxResource({ params: this.projectName, stream: ({ params }) => this.api.missedFaults(params) });

  /** The projects of the header workspace, and the shown project should it be elsewhere. */
  protected readonly projects = computed(() => {
    const names = this.scope.projects().map(project => project.displayName);
    const shown = this.projectName();
    return (names.includes(shown) ? names : [...names, shown]).map(name => ({ value: name, label: name }));
  });

  protected readonly showAll = linkedSignal({ source: this.projectName, computation: () => false });
  protected readonly openKeys = linkedSignal<string, ReadonlySet<string>>({ source: this.projectName, computation: () => new Set() });

  protected readonly list = computed(() => this.losses.hasValue() && this.losses.value().day ? this.losses.value() : null);
  protected readonly summary = computed(() => {
    const list = this.list();
    if (!list?.day) return '';
    const cards = list.finishedCards;
    return `Seven days up to ${dayLabel(list.day)}.`
      + (cards == null ? '' : ` ${cards} finished ${cards === 1 ? 'card' : 'cards'}.`);
  });
  private readonly sorted = computed(() => {
    const losses = [...this.list()?.losses ?? []].sort((a, b) => b.hours - a.hours);
    const largest = losses[0]?.hours || 1;
    return losses.map(loss => ({
      key: loss.key,
      label: loss.label,
      examples: loss.examples,
      share: loss.hours / largest * 100,
      hours: `${figure(loss.hours)} h`,
      perCard: loss.minutesPerCard === null ? 'No value per card' : `${figure(loss.minutesPerCard)} min per card`,
      change: changeText(loss.changePercent),
    }));
  });
  protected readonly rows = computed(() => this.showAll() ? this.sorted() : this.sorted().slice(0, FIRST_ROWS));
  protected readonly hasMore = computed(() => this.sorted().length > FIRST_ROWS);

  private readonly allCards = computed(() => this.cards.hasValue() ? this.cards.value().cards : []);
  protected readonly inWork = computed(() => this.allCards().filter(card => card.state !== 'closed')
    .map(card => ({ card, wait: waitText(card) })));
  /** The route lists closed checks newest first. */
  protected readonly closed = computed(() => this.allCards().filter(card => card.state === 'closed').slice(0, CLOSED_CHECKS)
    .map(card => ({ card, badge: outcomeBadge(card.outcome) })));

  protected readonly missedList = computed(() => this.missed.hasValue() ? this.missed.value() : null);
  protected readonly reasons = computed(() => (this.missedList()?.reasons ?? []).map(({ reason, count, faults }) => ({
    key: `missed.${reason}`,
    reason,
    count,
    label: reasonLabel(reason),
    // A test has one incident per first red run.
    faults: faults.map(fault => ({ ...fault, id: `${fault.runId}:${fault.test}`, red: redText(fault) })),
  })));

  protected toggle(key: string): void {
    this.openKeys.update(open => {
      const next = new Set(open);
      if (!next.delete(key)) next.add(key);
      return next;
    });
  }

  protected href(key: string): string {
    return `#/tasks/${encodeURIComponent(key)}`;
  }

  /** The run in the list "After-merge runs" of the project's Operations view. */
  protected runHref(runId: string): string {
    return `#/projects/${studioProjectSlug(this.projectName())}/deploy?view=operations&run=${encodeURIComponent(runId)}`;
  }

  protected openProject(projectName: string): void {
    this.tabs.open({ kind: 'hub', projectName, section: 'improvements' });
  }
}
