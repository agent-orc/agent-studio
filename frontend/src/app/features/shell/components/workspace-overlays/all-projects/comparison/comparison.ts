import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { studioProjectSlug } from '../../../../../../core/navigation/studio-project-slug.util';
import { columnIds, type Standard } from '../catalogue';
import { catalogue, formatted, shortNames, shortValue } from '../standard-rows';
import { type Project, type Suggestion, suggestions } from '../projects';
import { SettingsReview } from '../settings-review';

@Component({
  selector: 'app-project-comparison',
  imports: [PendingButtonDirective, DisclosureMarkerComponent, SegmentedControlComponent, TooltipDirective],
  templateUrl: './comparison.html',
  styleUrl: './comparison.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ComparisonComponent {
  readonly review = inject(SettingsReview);
  readonly projects = input.required<Project[]>();
  readonly edit = output<{ name: string; id: string }>();
  readonly navigate = output<string>();
  readonly filter = signal('all');
  readonly expanded = signal('');
  readonly description = signal('');
  readonly suggested = signal(false);
  readonly hidden = signal(new Set<string>());
  readonly short = shortValue;
  readonly names = shortNames;
  readonly info = catalogue;
  readonly formatted = formatted;
  readonly href = (name: string) => '#/projects/' + studioProjectSlug(name) + '/settings';
  readonly options = computed(() => [
    { label: 'All ' + this.projects().length, value: 'all' },
    { label: 'Different ' + this.different().length, value: 'different' },
  ]);
  // Count differences in the table. Project details retain every saved override.
  readonly rows = computed(() => this.projects().map(project => {
    const differences = new Set<string>();
    for (const [id, value] of project.values) {
      if (!columnIds.includes(id)) continue;
      const standard = this.review.byId().get(id)?.standard;
      if (formatted(id, value, standard) !== formatted(id, standard, value)) differences.add(id);
    }
    return { ...project, differences };
  }));
  readonly different = computed(() => this.rows().filter(row => row.differences.size));
  readonly columns = computed(() => columnIds.flatMap(id => {
    const column = this.review.byId().get(id);
    return column ? [{ ...column, count: this.rows().filter(row => row.differences.has(id)).length }] : [];
  }));
  readonly visible = computed(() => this.filter() === 'all' ? this.rows() : this.different());
  readonly suggestions = computed(() => suggestions(this.projects(), this.review.byId()).filter(item => {
    if (this.hidden().has(item.facts)) return false;
    try {
      return localStorage.getItem('studio.suggestion.' + item.id) !== item.facts;
    } catch { return true; }
  }));

  dismiss(item: Suggestion): void {
    this.hidden.update(previous => new Set(previous).add(item.facts));
    try {
      localStorage.setItem('studio.suggestion.' + item.id, item.facts);
    } catch {
      // Storage may be disabled. Keep the dismissal for this view.
    }
  }

  preview(item: Suggestion, project?: string): void {
    const changes = { ...item.changes };
    if (item.id === 'batchGate') {
      const row = this.projects().find(entry => entry.name === project);
      for (const id of Object.keys(changes)) {
        if (changes[id] === null && !row?.values.has(id)) delete changes[id];
      }
    }
    void this.review.suggest(item.id, changes, item.id === 'acceptanceRailMayAccept' ? undefined : project);
  }

  toggle(id: string): void {
    this.expanded.update(previous => previous === id ? '' : id);
  }

  describe(column: Standard): void {
    this.description.update(previous => previous === column.id ? '' : column.id);
  }
}
