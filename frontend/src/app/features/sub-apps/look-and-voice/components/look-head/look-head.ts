import { ChangeDetectionStrategy, Component, computed, inject, output } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { PICTURE_SETS } from '../../../../../domain/team/team-presentation';
import type { PeopleStyle } from '../../../../member-pictures/lazy';
import { LookService } from '../../services/look.service';

/** What holds for the whole team: the picture set, and for People how they are drawn. */
@Component({
  selector: 'app-look-head',
  imports: [SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-head.html',
  styleUrl: './look-head.scss',
})
export class LookHeadComponent {
  protected readonly look = inject(LookService);

  readonly versionsOpened = output<void>();
  readonly rolesOpened = output<void>();

  protected readonly sets: readonly SegmentedOption[] = PICTURE_SETS.map(({ id, label }) => ({ value: id, label, testid: `look-set-${id}` }));
  protected readonly set = computed(() => this.look.draft()?.set ?? '');
  /** The three choices of the set People; null for the other sets. */
  protected readonly people = computed(() => {
    const [choices, style] = [this.look.choices(), this.look.draft()?.people];
    if (this.set() !== 'people' || !choices || !style) return null;
    return {
      about: choices.drawings.find(drawing => drawing.name === style.drawing)?.description,
      fields: [
        { key: 'drawing', label: 'Drawing style', value: style.drawing, options: choices.drawings.map(drawing => drawing.name) },
        { key: 'palette', label: 'Palette', value: style.palette, options: choices.palettes },
        { key: 'background', label: 'Background', value: style.background, options: choices.backgrounds },
      ],
    };
  });

  protected choose(key: string, event: Event): void {
    this.look.choosePeople({ [key]: (event.target as HTMLSelectElement).value } as Partial<PeopleStyle>);
  }
}
