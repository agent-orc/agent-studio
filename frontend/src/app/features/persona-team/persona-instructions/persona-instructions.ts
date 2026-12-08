import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { ProductStateBadgeComponent } from '@studio/ui';
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionCatalogService,
  PersonaInstructions,
} from '../../../services/instruction-catalog.service';

/**
 * The instructions a persona owns and the ones its runs read (AGT-4787):
 * a simple section on the persona page until the AGT-4778 persona panel
 * takes it over. Data comes from `/api/admin/instructions/personas/{id}`.
 */
@Component({
  selector: 'app-persona-instructions',
  standalone: true,
  imports: [DatePipe, ProductStateBadgeComponent],
  templateUrl: './persona-instructions.html',
  styleUrl: './persona-instructions.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PersonaInstructionsComponent {
  private readonly api = inject(InstructionCatalogService);
  readonly personaId = input.required<string>();
  readonly data = signal<PersonaInstructions | null>(null);
  readonly message = signal<string | null>(null);
  readonly typeLabels = INSTRUCTION_TYPE_LABELS;

  constructor() {
    effect(() => void this.load(this.personaId()));
  }

  private async load(personaId: string): Promise<void> {
    this.data.set(null);
    this.message.set(null);
    try {
      const data = await this.api.persona(personaId);
      if (this.personaId() === personaId) this.data.set(data);
    } catch (error: unknown) {
      if (this.personaId() !== personaId) return;
      this.message.set(error instanceof HttpErrorResponse && error.status === 404
        ? 'This persona is not in the built-in catalogue, so it owns no shipped instructions.'
        : 'The instructions of this persona could not be loaded.');
    }
  }
}
