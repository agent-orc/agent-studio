import { computed, effect, signal, untracked, type Signal } from '@angular/core';
import { normalizeChatCli } from '../../state/orchestrator-composer-model.util';

/** The CLIs that can write into a turn's scratch folder; see `ChatArtifactSandbox.Supports` in the backend. */
const ARTIFACT_CLIS: readonly string[] = ['claude', 'codex'];

/**
 * AGT-5437: the Artifact switch below the composer. It belongs to the open
 * conversation: it starts off, stays on until the person switches it off, and
 * another conversation starts with it off again. Create it in an injection context.
 */
export class ArtifactSwitch {
  private readonly requested = signal(false);
  readonly available: Signal<boolean>;
  /** True while a message goes out as an artifact request. */
  readonly on: Signal<boolean>;

  constructor(contextKey: Signal<string | null>, cliType: () => string) {
    this.available = computed(() => ARTIFACT_CLIS.includes(normalizeChatCli(cliType())));
    this.on = computed(() => this.available() && this.requested());
    effect(() => {
      contextKey();
      untracked(() => this.requested.set(false));
    });
  }

  set(on: boolean): void {
    this.requested.set(on);
  }
}

/** The composer's prompt: the scope of the conversation, or what an artifact request needs. */
export function composerPlaceholder(contextKind: string, artifact: boolean): string {
  if (artifact) return 'Describe the prototype, app or report';
  if (contextKind === 'card') return 'Ask, or say what should change';
  const scope = contextKind === 'task' ? 'task' : contextKind === 'workbench' ? 'Dossier' : 'project';
  return `Ask about this ${scope}... try /bug <description> to file a bug`;
}
