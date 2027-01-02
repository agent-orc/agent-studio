import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { CardNewThingKind, CardStructureView } from '../../../../../../models/card-structure.model';
import { CodeBrowserState } from '../../code-browser.state';
import { splitPath } from '../../../card-tests/card-tests-text';
import { count } from '../part-facts';

const FIRST_ROWS = 8;

const GROUPS: readonly { kind: CardNewThingKind; label: string }[] = [
  { kind: 'address', label: 'Addresses of the server' },
  { kind: 'selector', label: 'Parts of the interface' },
  { kind: 'setting', label: 'Settings' },
  { kind: 'type', label: 'Types' },
];

/** "New in this change": what the added lines make public. An entry opens its file at the line. */
@Component({
  selector: 'app-code-new-things',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent],
  templateUrl: './code-new-things.component.html',
  styleUrl: './code-new-things.component.scss',
})
export class CodeNewThingsComponent {
  protected readonly state = inject(CodeBrowserState);
  readonly view = input.required<CardStructureView>();

  protected readonly firstRows = FIRST_ROWS;
  protected readonly all = signal(false);
  protected readonly unread = computed(() => this.view().unreadFiles
    ? `${count(this.view().unreadFiles, 'file')} ${this.view().unreadFiles === 1 ? 'is' : 'are'} too large to look for new entries` : null);
  protected readonly groups = computed(() => {
    let left = this.all() ? Infinity : FIRST_ROWS;
    return GROUPS.flatMap(({ kind, label }) => {
      const things = this.view().created.filter(thing => thing.kind === kind);
      const shown = things.slice(0, left);
      left -= shown.length;
      return shown.length ? [{ kind, label, count: things.length, things: shown.map(thing => ({ ...thing, file: splitPath(thing.path) })) }] : [];
    });
  });
}
