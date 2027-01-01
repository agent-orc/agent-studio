import { ChangeDetectorRef, effect, inject, untracked, type Signal } from '@angular/core';
import type { ChatComponent } from 'coding-agent-chat/composer';
import { ChatComposerHandoffService, appendToDraft } from '../../../../services/chat-composer-handoff.service';

/**
 * AGT-5177: an open sheet's composer takes text handed off by another surface,
 * such as a work-app reference, and appends it to the draft. Call it in the
 * constructor after the draft-restore effect so a restored draft is kept.
 */
export function receiveComposerHandoff(composer: Signal<ChatComponent | undefined>, open: Signal<boolean>): void {
  const handoff = inject(ChatComposerHandoffService);
  const changes = inject(ChangeDetectorRef);
  effect(() => {
    const target = composer();
    if (!target || !open() || !handoff.pending()) return;
    untracked(() => {
      const text = handoff.take();
      if (!text) return;
      target.draftText = appendToDraft(target.draftText, text);
      changes.markForCheck();
    });
  });
}
