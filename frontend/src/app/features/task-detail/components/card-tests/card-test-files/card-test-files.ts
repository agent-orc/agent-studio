import { ChangeDetectionStrategy, Component, computed, input, linkedSignal, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { CardTest, CardTestFile, CardTestsView } from '../../../../../models/card-tests.model';
import { KIND_LABELS, MISSING, missingDelivery, readableName, splitPath } from '../card-tests-text';

type Scope = 'new' | 'all';

const STATE_NOTES: Readonly<Partial<Record<CardTestFile['state'], string>>> = {
  deleted: 'This card deleted the file.',
  'too-large': 'The file is too large to read its tests.',
  'changes-too-large': 'The change is too large to tell which tests are new.',
};

/** The tests of every changed test file, new ones or all. */
@Component({
  selector: 'app-card-test-files',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent, SegmentedControlComponent],
  templateUrl: './card-test-files.html',
  styleUrl: './card-test-files.scss',
})
export class CardTestFilesComponent {
  readonly view = input.required<CardTestsView>();
  /** Address of the Code tab of this card; null when the card has no shareable key. */
  readonly codeHref = input<string | null>(null);

  protected readonly name = readableName;
  protected readonly none = computed(() => this.view().totals.newTests === 0);
  /** New tests first; a card without one starts on all. A later read keeps the choice while it is possible. */
  protected readonly scope = linkedSignal<boolean, Scope>({
    source: this.none,
    computation: (none, previous) => (previous && !none ? previous.value : none ? 'all' : 'new'),
  });
  protected readonly options = computed<readonly SegmentedOption<Scope>[]>(() => [
    { value: 'new', label: `New ${this.view().totals.newTests}`, testid: 'card-tests-new' },
    { value: 'all', label: `All ${this.view().totals.tests}`, testid: 'card-tests-all' },
  ]);
  private readonly open = signal<ReadonlySet<string>>(new Set());

  protected readonly empty = computed(() =>
    missingDelivery(this.view()) ?? (this.view().files.length ? null : 'This card changed no test file.'));
  protected readonly rows = computed(() => {
    const all = this.scope() === 'all';
    return this.view().files
      .filter(file => all || (file.newTests ?? 0) > 0)
      .map(file => {
        const tests: readonly CardTest[] = all ? file.tests : file.tests.filter(test => test.isNew);
        const count = file.state === 'too-large' ? MISSING : `${tests.length}`;
        const kind = KIND_LABELS[file.kind];
        return {
          ...splitPath(file.path), path: file.path, kind, tests, count,
          label: `${file.path}, ${kind}, ${count === '1' ? '1 test' : count === MISSING ? 'tests unknown' : count + ' tests'}`,
          note: STATE_NOTES[file.state] ?? (tests.length ? null : 'The file has no tests.'),
          open: this.open().has(file.path),
        };
      });
  });

  protected toggle(path: string): void {
    this.open.update(open => {
      const next = new Set(open);
      if (!next.delete(path)) next.add(path);
      return next;
    });
  }
}
