import { ChangeDetectionStrategy, Component, ElementRef, afterNextRender, inject, input, output, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { withRouteSegment } from '../../../../../../core/navigation/url-hash.util';
import { taskPanePath } from '../../../../../../core/navigation/task-detail-pane';
import { TRIAL_SENTENCE, type WishSubject } from '../../models/round-skill';
import { RoundSetupService } from '../../services/round-setup.service';
import { sentenceOf } from '../../services/save-queue';

/** One text field. Sending it puts one card into the backlog of the project. */
@Component({
  selector: 'app-round-wish',
  imports: [DialogComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-wish.html',
  styleUrl: './round-wish.scss',
})
export class RoundWishComponent {
  private readonly setup = inject(RoundSetupService);
  private readonly field = viewChild<ElementRef<HTMLTextAreaElement>>('field');

  readonly subject = input.required<WishSubject>();
  readonly closeRequest = output<void>();

  protected readonly trial = TRIAL_SENTENCE;
  protected readonly text = signal('');
  protected readonly sending = signal(false);
  protected readonly failure = signal<string | null>(null);
  protected readonly card = signal<{ readonly key: string; readonly href: string } | null>(null);

  constructor() {
    afterNextRender(() => this.field()?.nativeElement.focus());
  }

  protected async send(event: Event): Promise<void> {
    event.preventDefault();
    if (this.sending() || this.card()) return;
    if (!this.text().trim()) {
      this.field()?.nativeElement.focus();
      return;
    }
    this.sending.set(true);
    this.failure.set(null);
    try {
      const key = await this.setup.suggest(this.subject(), this.text());
      this.card.set({ key, href: withRouteSegment(window.location.hash, taskPanePath(key, null)) });
    } catch (error) {
      this.failure.set(sentenceOf(error, 'The card could not be created. Your text is still here; try again.'));
    } finally {
      this.sending.set(false);
    }
  }

  /** A request on its way ends first, so its key is seen and no second card is sent. */
  protected close(): void {
    if (!this.sending()) this.closeRequest.emit();
  }

  /** A click beside the dialog does not throw a text away. */
  protected leave(): void {
    if (this.card() || !this.text().trim()) this.close();
  }
}
