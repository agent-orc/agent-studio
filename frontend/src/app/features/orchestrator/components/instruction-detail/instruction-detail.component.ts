import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionDetail,
} from '../../../../services/instruction-catalog.service';
import { InstructionReleaseHistoryComponent } from '../instruction-release-history/instruction-release-history.component';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { VersionHistoryComponent } from '../../../decision-records/version-history/version-history.component';

/**
 * Read-only detail of a skill, agent doc or team member charter (AGT-4787):
 * owner, history by release and content. Runtime prompts open the prompt
 * detail instead, which embeds the same release history.
 */
@Component({
  selector: 'app-instruction-detail',
  standalone: true,
  imports: [InstructionReleaseHistoryComponent, VersionHistoryComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './instruction-detail.component.html',
  styleUrl: './instruction-detail.component.scss',
})
export class InstructionDetailComponent {
  readonly detail = input.required<InstructionDetail>();
  readonly typeLabels = INSTRUCTION_TYPE_LABELS;
  private readonly tabs = inject(StudioTabStateService);

  openSkillLibrary(): void {
    this.tabs.open({ kind: 'team', teamMemberId: 'skills' });
  }
}
