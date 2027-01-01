import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { studioProjectSlug } from '../../../../../../core/navigation/studio-project-slug.util';
import { SettingsReview } from '../settings-review';
import type { Standard } from '../catalogue';
import { catalogue, choices, formatted, groupStandards, more, readField, speechIds, writeField, type Field } from '../standard-rows';
import type { Project } from '../projects';

@Component({
  selector: 'app-standard-editor',
  imports: [SettingRowComponent, StatusIndicatorComponent, DisclosureMarkerComponent],
  templateUrl: './standard-editor.html',
  styleUrl: './standard-editor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StandardEditorComponent {
  readonly review = inject(SettingsReview);
  readonly knownHosts = input.required<readonly { id: string; label: string }[]>();
  readonly loadLocations = output<void>();
  readonly projects = input.required<Project[]>();
  readonly different = input.required<Project[]>();
  readonly expanded = signal('');
  readonly moreOpen = signal(false);
  readonly more = more;
  readonly link = (name: string) => '#/projects/' + studioProjectSlug(name) + '/settings';
  readonly value = formatted;
  readonly label = (id: string) => catalogue[id].label;
  readonly groups = computed(() => groupStandards(this.review.snapshot()?.settings ?? []));
  readonly locations = computed(() => {
    const options = new Map(Object.entries(choices['executionLocation']));
    for (const host of this.knownHosts()) options.set(host.id, choices['executionLocation'][host.id] ?? host.label);
    const row = this.review.byId().get('executionLocation');
    for (const current of [row?.standard, ...row?.own.map(item => item.value) ?? []]) {
      if (typeof current === 'string' && !options.has(current)) options.set(current, current);
    }
    return Object.fromEntries(options);
  });
  readonly rows = computed(() => this.groups().map(group => ({
    name: group.name,
    entries: group.items.filter(field => !this.review.project() || this.review.targets(field.id).some(row =>
      this.review.project()?.id === row.id)).map(field => this.describe(field)),
  })).filter(group => group.entries.length));

  private describe(field: Field) {
    const settings = this.review.targets(field.id);
    const row = settings[0];
    const current = (id: string) => {
      const match = this.review.byId().get(id);
      return match && this.review.current(match);
    };
    const saved = this.review.saved(row);
    const testing = current('testing');
    const disabled = field.id === 'batchGate' && testing !== undefined && testing !== 'strict'
      ? 'Only active with Strict testing.'
      : field.id === 'quickScope' && current('quickChanges') === 'off' ? 'Only active when small changes go live early.' : '';
    const options = field.id === 'executionLocation' ? this.locations() : choices[field.key];
    const value = readField(field, this.review.current(row));
    const own = this.overrides(field, settings);
    const names = new Set(own.map(item => item.project.toLowerCase()));
    const followers = this.projects().filter(project => !names.has(project.name.toLowerCase()));
    const changed = settings.some(item => readField(field, this.review.current(item)) !== readField(field, this.review.saved(item)));
    const mixed = speechIds.includes(field.id) && settings.some(item => this.review.current(item) !== value);
    const maximum = field.option === 'maximumSize' ? 8 : field.option === 'deadlineMinutes' ? 1440 : null;
    return { field, row, maximum, own, followers, value, disabled, changed, mixed,
      toggle: row.type === 'boolean' || field.option === 'enabled',
      options: options ? Object.entries(options) : field.options?.map(option => [option, formatted(field.id, option)]),
      standard: formatted(row.id, row.standard, saved) };
  }

  private overrides(field: Field, settings: Standard[]) {
    if (speechIds.includes(field.id)) {
      const names = new Set(settings.flatMap(item => item.own.map(entry => entry.project)));
      return Array.from(names, project => {
        const values = settings.map(item => item.own.find(entry => entry.project === project)?.value ?? item.standard);
        return { project, label: values[0] === values.at(-1) ? formatted(field.id, values[0])
          : 'Daily update ' + formatted(field.id, values[0]) + ' · Morning round ' + formatted(field.id, values[1]) };
      });
    }
    const row = settings[0];
    return row.own.map(item => ({ project: item.project, label: formatted(row.id, item.value, row.standard) }));
  }

  toggle(key: string): void {
    this.expanded.update(previous => previous === key ? '' : key);
  }

  open(field: Field): void {
    if (field.group === more) this.moreOpen.set(true);
    this.expanded.set(field.key);
  }

  change(field: Field, entry: string | boolean): void {
    for (const row of this.review.targets(field.id)) {
      this.review.edit(row, writeField(field, row.type, this.review.current(row), entry));
    }
  }
}
