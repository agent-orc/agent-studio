import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { ProductStateBadgeComponent } from '@studio/ui';
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionCatalogService,
  TeamMemberInstructions,
} from '../../../services/instruction-catalog.service';

/**
 * The instructions an Agent role owns and the ones its Team members read (AGT-4787):
 * a simple section on the team member page until the AGT-4778 team member panel
 * takes it over. Data comes from `/api/admin/instructions/team-members/{id}`.
 */
@Component({
  selector: 'app-team-member-instructions',
  standalone: true,
  imports: [DatePipe, ProductStateBadgeComponent],
  templateUrl: './team-member-instructions.html',
  styleUrl: './team-member-instructions.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberInstructionsComponent {
  private readonly api = inject(InstructionCatalogService);
  readonly teamMemberId = input.required<string>();
  readonly data = signal<TeamMemberInstructions | null>(null);
  readonly message = signal<string | null>(null);
  readonly typeLabels = INSTRUCTION_TYPE_LABELS;

  constructor() {
    effect(() => void this.load(this.teamMemberId()));
  }

  private async load(teamMemberId: string): Promise<void> {
    this.data.set(null);
    this.message.set(null);
    try {
      const data = await this.api.teamMember(teamMemberId);
      if (this.teamMemberId() === teamMemberId) this.data.set(data);
    } catch (error: unknown) {
      if (this.teamMemberId() !== teamMemberId) return;
      this.message.set(error instanceof HttpErrorResponse && error.status === 404
        ? 'This custom Agent role has no shipped instructions.'
        : 'The Agent role instructions could not be loaded.');
    }
  }
}
