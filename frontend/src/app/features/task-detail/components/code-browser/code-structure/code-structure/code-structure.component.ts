import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { CodeNewThingsComponent } from '../code-new-things/code-new-things.component';
import { CodePartsComponent } from '../code-parts/code-parts.component';
import { CodeStructureService } from '../code-structure.service';
import { CodeUntestedFilesComponent } from '../code-untested-files/code-untested-files.component';

/** The Structure view of the Code tab: the parts a change touches, what has no test and what is new. */
@Component({
  selector: 'app-code-structure',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [LoadingSurfaceComponent, CodePartsComponent, CodeUntestedFilesComponent, CodeNewThingsComponent],
  templateUrl: './code-structure.component.html',
  styleUrl: './code-structure.component.scss',
})
export class CodeStructureComponent {
  protected readonly structure = inject(CodeStructureService);

  /** Why there is no structure to show, in one sentence. */
  protected readonly empty = computed(() => {
    const view = this.structure.view();
    if (!view || (view.delivery === 'ready' && view.parts.length)) return null;
    if (view.delivery === 'none') return 'This card has no commit yet, so there is no structure to show.';
    if (view.delivery === 'unavailable') return 'The commits of this card are no longer in the repository.';
    return 'This change touches no part of the product code.';
  });
}
