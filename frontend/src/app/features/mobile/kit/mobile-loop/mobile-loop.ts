import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { loopText, verdictState, type ProjectLoop } from '../../models/project-brief';
import { LoopViewService } from '../../services/loop-view.service';

/** Five arcs clockwise from the top, with a gap between them: Build, Release, Run, Use, Learn. */
const ARCS = [
  'M24.57 3.68A18.5 18.5 0 0 1 38.63 13.89', 'M40.22 18.79A18.5 18.5 0 0 1 34.85 35.31', 'M30.69 38.33A18.5 18.5 0 0 1 13.31 38.33',
  'M9.15 35.31A18.5 18.5 0 0 1 3.78 18.79', 'M5.37 13.89A18.5 18.5 0 0 1 19.43 3.68',
];
const SIGNS = {
  ok: 'M16.5 22.5l4 4 7.5-8.5',
  warning: 'M22 15v8.5M22 28.6v.1',
  none: 'M18.5 18.7a3.6 3.6 0 1 1 5.6 3c-1.5 1-2.1 1.7-2.1 3M22 29v.1',
};

/**
 * The one sign of a project (AGT-5590): the state of its five stages as a ring,
 * and inside whether it reaches its measure of success. When the person chose
 * the line with names, only the sign inside stays here and
 * `app-mobile-loop-track` shows the stages.
 */
@Component({
  selector: 'app-mobile-loop',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-loop.html',
})
export class MobileLoopComponent {
  readonly loop = input.required<ProjectLoop>();
  readonly size = input<'row' | 'mid' | 'big'>('row');
  /** Shows the ring whatever the person chose. */
  readonly always = input(false);

  private readonly view = inject(LoopViewService).view;
  protected readonly ring = computed(() => this.always() || this.view() === 'ring');
  protected readonly arcs = computed(() => this.loop().stages.map((state, index) => ({ d: ARCS[index], state })));
  protected readonly inside = computed(() => verdictState(this.loop().verdict));
  protected readonly sign = computed(() => SIGNS[this.inside()]);
  protected readonly text = computed(() => loopText(this.loop()));
}
