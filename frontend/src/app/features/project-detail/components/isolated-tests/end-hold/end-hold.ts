import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { laneName } from '../../../../../models/lane-presentation';
import type { TestQuarantine, TestQuarantineCard } from '../../../../../models/test-quarantine.model';
import { serverErrorMessage } from '../../../../../utils/server-error-message';

/** AGT-5708: the Owner ends one held test. The route asks for no second factor, so the form asks for none. */
@Component({
  selector: 'app-end-hold',
  imports: [PendingButtonDirective],
  templateUrl: './end-hold.html', styleUrl: './end-hold.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.open]': 'open()' },
})
export class EndHoldComponent {
  readonly projectName = input.required<string>();
  readonly entry = input.required<TestQuarantine>();
  /** The project has more held tests, so a card may wait for several of them. */
  readonly otherHolds = input(false);
  readonly holdEnded = output<void>();
  readonly openCard = output<string>();

  readonly maximum = 280;
  readonly laneName = laneName;
  readonly open = signal(false);
  readonly reason = signal('');
  readonly pending = signal(false);
  readonly error = signal('');
  readonly ready = computed(() => this.reason().trim().length > 0 && this.reason().length <= this.maximum);
  readonly repair = computed<TestQuarantineCard>(() => this.entry().repairCard ?? { key: this.entry().card });
  readonly waiting = computed(() => this.entry().waitingCards ?? []);

  private readonly http = inject(HttpClient);
  private readonly injector = inject(Injector);
  private readonly trigger = viewChild<ElementRef<HTMLButtonElement>>('trigger');
  private readonly reasonField = viewChild<ElementRef<HTMLTextAreaElement>>('reasonField');
  private destroyed = false;

  constructor() { inject(DestroyRef).onDestroy(() => { this.destroyed = true; }); }

  start(): void {
    this.open.set(true);
    afterNextRender(() => this.reasonField()?.nativeElement.focus(), { injector: this.injector });
  }

  cancel(): void {
    this.open.set(false);
    this.reason.set('');
    this.error.set('');
    afterNextRender(() => this.trigger()?.nativeElement.focus(), { injector: this.injector });
  }

  end(): void {
    if (!this.ready() || this.pending()) return;
    this.pending.set(true);
    this.error.set('');
    const url = `/api/projects/${encodeURIComponent(this.projectName())}/test-quarantines/${encodeURIComponent(this.entry().id)}/lift`;
    // The row can expire while the request runs; the list then shows the result with its next read.
    this.http.post(url, { reason: this.reason().trim() }).subscribe({
      next: () => { if (!this.destroyed) this.holdEnded.emit(); },
      error: (failure: unknown) => {
        this.error.set(serverErrorMessage(failure, 'The hold could not be ended. Try again.'));
        this.pending.set(false);
      },
    });
  }
}
