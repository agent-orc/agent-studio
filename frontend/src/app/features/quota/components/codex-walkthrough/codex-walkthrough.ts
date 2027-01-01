import { laneName } from '../../../../models/lane-presentation';
import { TaskState } from '../../../../models/task.model';
import { ChangeDetectionStrategy, Component, computed, effect, signal } from '@angular/core';

@Component({
  selector: 'app-codex-walkthrough',
  templateUrl: './codex-walkthrough.html',
  styleUrl: './codex-walkthrough.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CodexWalkthroughComponent {
  readonly steps = [
    { column: 0, text: `Six cards wait in ${laneName(TaskState.Ready)}. One host can run them.` },
    { column: 2, text: 'This host has five slots. The number depends on memory and cores.' },
    { column: 1, text: 'It is signed in to Codex once. The sign-in has three places.' },
    { column: null, text: 'Each card needs a place in the sign-in and a slot on the host. Three cards run.' },
    { column: 0, text: 'Card 4 waits for the sign-in. Two slots on the host stay empty.' },
    { column: 2, text: 'With six runs per sign-in five cards run. Now the host is the limit.' },
    { column: null, text: 'All runs use the same weekly quota. More runs use it up faster.' },
  ];
  readonly columns = [laneName(TaskState.Ready), 'Sign-in', 'Host'];
  readonly waiting = computed(() => 6 - this.runs());
  readonly cards = [1, 2, 3, 4, 5, 6];
  readonly step = signal(1);
  readonly playing = signal(false);
  readonly runs = computed(() => this.step() >= 6 ? 5 : this.step() >= 4 ? 3 : 0);
  readonly limit = computed(() => this.step() >= 6 ? 6 : 3);
  private readonly motion = window.matchMedia?.('(prefers-reduced-motion: reduce)');
  readonly reduced = signal(this.motion?.matches ?? false);

  constructor() {
    effect(cleanup => {
      const update = () => {
        this.reduced.set(!!this.motion?.matches);
        this.playing.set(false);
      };
      this.motion?.addEventListener('change', update);
      cleanup(() => this.motion?.removeEventListener('change', update));
    });
    effect(cleanup => {
      if (!this.playing()) return;
      const timer = setInterval(() => {
        this.step.update(value => value + 1);
        if (this.step() === this.steps.length) this.playing.set(false);
      }, 4000);
      cleanup(() => clearInterval(timer));
    });
  }

  move(delta: -1 | 1) {
    this.playing.set(false);
    this.step.update(value => Math.min(this.steps.length, Math.max(1, value + delta)));
  }

  toggle() {
    if (this.step() === this.steps.length) this.step.set(1);
    this.playing.update(value => !value);
  }
}
