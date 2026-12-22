import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { composerModelHint } from '../../state/orchestrator-composer-model.util';

/**
 * AGT-5166: the line under the Orchestrator composer that names the model
 * and effort the next message runs on and where they come from, with the way
 * back to the member's chat model while the conversation is switched.
 */
@Component({
  selector: 'app-orchestrator-chat-model-source',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-chat-model-source.component.html',
  styleUrl: './orchestrator-chat-model-source.component.scss',
})
export class OrchestratorChatModelSourceComponent {
  readonly model = inject(OrchestratorComposerModelService);
  readonly hint = computed(() => composerModelHint(this.model.effectiveSelection(), this.model.source(),
    this.model.memberName()));
  readonly resetLabel = computed(() => {
    const name = this.model.memberName();
    return name ? `Use ${name}'s model` : 'Use the default model';
  });
}
