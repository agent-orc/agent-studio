import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { CardStructureView } from '../../../../../../models/card-structure.model';
import { CodeBrowserState } from '../../code-browser.state';
import { splitPath } from '../../../card-tests/card-tests-text';
import { MISSING, NOT_MEASURED, measuredNote, number } from '../part-facts';

const FIRST_ROWS = 6;

/** "Look here first": the changed code files, most lines without a test first. */
@Component({
  selector: 'app-code-untested-files',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent],
  templateUrl: './code-untested-files.component.html',
  styleUrl: './code-untested-files.component.scss',
})
export class CodeUntestedFilesComponent {
  protected readonly state = inject(CodeBrowserState);
  readonly view = input.required<CardStructureView>();

  protected readonly firstRows = FIRST_ROWS;
  protected readonly all = signal(false);
  /** The server sends the most lines without a test first. */
  protected readonly files = computed(() => this.view().files.filter(file => file.isCode && !file.deleted));
  protected readonly empty = computed(() => {
    if (!this.view().measurement && !this.view().coverage) return NOT_MEASURED;
    return this.files().length ? null : 'This change has no code file that could be measured.';
  });
  protected readonly note = computed(() => ['most lines without a test first', measuredNote(this.view())].filter(Boolean).join(' · '));
  protected readonly rows = computed(() => {
    const open = (file: { coveredLines: number | null; lines: number | null }): number | null =>
      file.lines === null || file.coveredLines === null ? null : file.lines - file.coveredLines;
    const most = Math.max(1, ...this.files().map(file => open(file) ?? 0));
    const text = (value: number | null): string => value === null ? MISSING : number(value);
    return this.files().slice(0, this.all() ? undefined : FIRST_ROWS).map(file => {
      const without = open(file);
      return {
        ...splitPath(file.path), path: file.path, without: text(without), share: without === null ? null : 100 * without / most,
        branches: text(file.branches), changes: text(file.changes), usedBy: text(file.usedBy),
      };
    });
  });
}
