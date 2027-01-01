import { ChangeDetectionStrategy, Component, computed, inject, input, model } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { composerModelHint } from '../../state/orchestrator-composer-model.util';

/**
 * AGT-5166: the line under the Orchestrator composer that names the model
 * and effort the next message runs on and where they come from, with the way
 * back to the member's chat model while the conversation is switched. At its
 * left edge stands the Artifact switch (AGT-5437); the side sheet owns its state.
 */
@Component({
  selector: 'app-orchestrator-chat-model-source',
  standalone: true,
  imports: [StudioIconComponent, AppTooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-chat-model-source.component.html',
  styleUrl: './orchestrator-chat-model-source.component.scss',
})
export class OrchestratorChatModelSourceComponent {
  /** The conversation's CLI can write artifacts, so the switch is shown. */
  readonly artifactAvailable = input(false);
  /** True while messages are sent as artifact requests. */
  readonly artifact = model(false);
  readonly model = inject(OrchestratorComposerModelService);
  readonly hint = computed(() => composerModelHint(this.model.effectiveSelection(), this.model.source(),
    this.model.memberName()));
  readonly resetLabel = computed(() => {
    const name = this.model.memberName();
    return name ? `Use ${name}'s model` : 'Use the default model';
  });
}
