import { ChangeDetectionStrategy, Component, output } from '@angular/core';

/** AGT-5103: the composer footer action that asks the recipient and its second-opinion giver together. */
@Component({
  selector: 'app-orchestrator-chat-opinion-ask',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-chat-opinion-ask.component.html',
  styleUrl: './orchestrator-chat-opinion-ask.component.scss',
})
export class OrchestratorChatOpinionAskComponent {
  readonly ask = output<void>();
}
