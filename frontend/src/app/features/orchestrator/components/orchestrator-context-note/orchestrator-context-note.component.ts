import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** Says which card or Dossier the questions of this conversation refer to. */
@Component({
  selector: 'app-orchestrator-context-note',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-context-note.component.html',
  styleUrl: './orchestrator-context-note.component.scss',
})
export class OrchestratorContextNoteComponent {
  readonly taskKey = input<string | null>(null);
  readonly workbenchKey = input<string | null>(null);
}
