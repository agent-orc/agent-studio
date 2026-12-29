import { DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import type { RoundSpeech } from '../models/round-speech';
import { RoundPlayerService } from './round-player.service';
import { RoundSpeechService, type SpeechRead } from './round-speech.service';

/**
 * What both players share: the spoken round of the shown project, and the sound
 * they own. The sound stops when the project changes or the player leaves the page.
 * Without a project nothing is read. Call it in an injection context.
 */
export function playerHost(owner: object, project: () => string | null) {
  const player = inject(RoundPlayerService);
  const speeches = inject(RoundSpeechService);
  const source = signal<ReturnType<RoundSpeechService['open']> | null>(null);
  effect(onCleanup => {
    const name = project();
    if (name === null) {
      source.set(null);
      onCleanup(() => player.release(owner));
      return;
    }
    const opened = untracked(() => speeches.open(name));
    source.set(opened);
    onCleanup(() => {
      opened.release();
      player.release(owner);
    });
  });
  inject(DestroyRef).onDestroy(() => player.release(owner));

  const read = computed<SpeechRead>(() => source()?.read() ?? 'loading');
  return {
    player, read,
    /** The round while it can be played, else null. */
    ready: computed<RoundSpeech | null>(() => {
      const speech = read();
      return typeof speech === 'object' && speech.state === 'ready' ? speech : null;
    }),
    playing: computed(() => player.playing(owner)),
    speaker: computed(() => player.owns(owner) ? player.speaker() : null),
    problem: computed(() => player.problem(owner)),
    retry: () => {
      const name = project();
      if (name !== null) speeches.retry(name);
    },
  };
}
