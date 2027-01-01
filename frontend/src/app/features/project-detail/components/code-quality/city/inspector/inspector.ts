import {
  ChangeDetectionStrategy,
  Component,
  computed,
  input,
  output,
  linkedSignal,
} from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { SourceFile } from '../../quality-data';
import { coverageText, openBranches, nameOf, type Report, type Answer } from '../questions';
import type { Arc } from '../model';

@Component({
  selector: 'app-city-inspector',
  imports: [AppTooltipDirective],
  templateUrl: './inspector.html',
  styleUrl: './inspector.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class InspectorComponent {
  readonly report = input.required<Report>();
  readonly reports = input.required<Report[]>();
  readonly rows = input.required<Answer[]>();
  readonly selected = input<SourceFile>();
  readonly links = input.required<Arc[]>();
  readonly own = input.required<boolean>();
  readonly pickFile = output<string | null>();
  key(answer: Answer): string {
    const cut = answer.cut;
    return cut ? cut.from + '→' + cut.to : answer.files.map((f) => f.path).join('→');
  }
  readonly name = nameOf;

  readonly expanded = linkedSignal({ source: this.rows, computation: () => false });
  readonly limit = computed(() => (this.own() ? 14 : this.expanded() ? 60 : 8));
  readonly visible = computed(() => this.rows().slice(0, this.limit()));
  readonly stats = computed(() => {
    const f = this.selected();
    if (!f) return [];
    return [
      ['Lines', f.lines],
      ['Branches in the code', f.branches],
      ['Longest method', f.longestMethodLines + ' lines'],
      ['Changes in 60 days', f.changes],
      ['Repairs in 60 days', f.repairs],
      ['Lines covered', coverageText(f)],
      ['Open branches', openBranches(f) ?? 'Not measured'],
      ['Used by', f.usedByCount],
      ['Uses', f.uses.length],
      ['Named in tests', f.directTestCount],
    ];
  });
  readonly matches = computed(() =>
    this.reports().filter((q) => q.hits.has(this.selected()?.path ?? '')),
  );
  readonly heading = computed(() =>
    this.own()
      ? 'Highest files'
      : this.report().id === 'good'
        ? 'Copy from these'
        : this.report().id === 'ring'
          ? 'Cut in this order'
          : 'Start with these',
  );
}
