import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import type { CardPart, CardStructureView } from '../../../../../../models/card-structure.model';
import { CodeBrowserState } from '../../code-browser.state';
import { changeText, testedShare, testedText, usesText } from '../part-facts';
import { AREA_LABELS } from '../part-map.model';

/** The facts of the drawing as a list: for a narrow panel, and for the parts that have no box. */
@Component({
  selector: 'app-code-part-list',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './code-part-list.component.html',
  styleUrl: './code-part-list.component.scss',
})
export class CodePartListComponent {
  protected readonly state = inject(CodeBrowserState);
  readonly view = input.required<CardStructureView>();
  readonly parts = input.required<readonly CardPart[]>();

  protected readonly rows = computed(() => {
    const names = new Map(this.view().parts.map(part => [part.id, part.name]));
    return this.parts().map(part => ({
      id: part.id, name: part.name, area: AREA_LABELS[part.area], change: changeText(part),
      tested: this.view().coverage ? testedText(part) : null, share: testedShare(part),
      uses: this.view().links.filter(link => link.from === part.id).map(link => `uses ${names.get(link.to)} ${usesText(link.uses)}`),
    }));
  });
}
