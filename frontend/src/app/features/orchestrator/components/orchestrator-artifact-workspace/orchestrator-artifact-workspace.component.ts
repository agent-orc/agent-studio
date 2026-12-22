import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import type { Subscription } from 'rxjs';
import {
  ArtifactContentDirective, ArtifactPanelComponent, ArtifactWorkspaceComponent,
} from 'coding-agent-chat/artifacts';
import type { ArtifactCommentTarget, ChatArtifact } from 'coding-agent-chat/core';
import { ChatArtifactsService } from '../../../../services/chat-artifacts.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import type { OrchestratorChatTurnStreamEvent } from '../../models/orchestrator.model';
import { OrchestratorChatTurnStreamStore } from '../../state/orchestrator-chat-turn-stream.store';
import { OrchestratorArtifactFrameComponent } from '../orchestrator-artifact-frame/orchestrator-artifact-frame.component';
import { loadChatArtifacts } from './orchestrator-artifact-workspace.util';

/**
 * AGT-5168: the chat's artifacts next to the conversation. The projected
 * conversation renders as before while the project has no artifacts; with
 * one, it moves into `<cac-artifact-workspace>` beside `<cac-artifact-panel>`
 * (tabs below 700 px), and the projected composer stays the same instance.
 * The list comes from the artifact routes (AGT-5165) and refreshes on every
 * `artifact.version` event, from the hub or replayed for a turn of this
 * browser. Each shown version renders in the sandboxed frame, whose Alt+click
 * references become click comments in `commentTarget`.
 */
@Component({
  selector: 'app-orchestrator-artifact-workspace',
  imports: [NgTemplateOutlet, ArtifactWorkspaceComponent, ArtifactPanelComponent, ArtifactContentDirective,
    OrchestratorArtifactFrameComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-artifact-workspace.component.html',
  styleUrl: './orchestrator-artifact-workspace.component.scss',
})
export class OrchestratorArtifactWorkspaceComponent {
  readonly project = input.required<string>();
  /** Where click comments go, the side sheet's `<cac-chat>`. */
  readonly commentTarget = input<ArtifactCommentTarget | null | undefined>(null);

  private readonly service = inject(ChatArtifactsService);
  private readonly turnStream = inject(OrchestratorChatTurnStreamStore);
  /** The project's artifacts; a failed refresh keeps the ones shown. */
  readonly artifacts = signal<readonly ChatArtifact[]>([]);
  private loading: Subscription | null = null;

  /** Versions announced to the turns of this browser, live or replayed. */
  private readonly announced = computed(() => [...this.turnStream.turns().values()].flat()
    .flatMap(turn => turn.steps).filter(step => step.kind === 'artifact').map(step => step.stepId).join('\n'));

  constructor() {
    effect(() => {
      const project = this.project();
      untracked(() => {
        this.artifacts.set([]);
        this.load(project);
      });
    });
    let seen = untracked(this.announced);
    effect(() => {
      const announced = this.announced();
      if (announced === seen) return;
      seen = announced;
      untracked(() => this.load(this.project()));
    });
    const detach = inject(JobsHubClient).onOrchestratorChatTurnEvent<OrchestratorChatTurnStreamEvent>(event => {
      if (event.type === 'artifact.version') this.load(this.project());
    });
    inject(DestroyRef).onDestroy(() => {
      detach();
      this.loading?.unsubscribe();
    });
  }

  private load(project: string): void {
    this.loading?.unsubscribe();
    this.loading = loadChatArtifacts(this.service, project).subscribe({
      next: artifacts => {
        if (project === this.project()) this.artifacts.set(artifacts);
      },
      // The conversation stays usable without the panel; the next event tries again.
      error: () => undefined,
    });
  }
}
