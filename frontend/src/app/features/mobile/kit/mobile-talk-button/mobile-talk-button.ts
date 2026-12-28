import { ChangeDetectionStrategy, Component, computed, effect, inject, input, untracked } from '@angular/core';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import type { TalkTopic } from '../../models/talk-topic';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileTalkService } from '../../services/mobile-talk.service';

/**
 * The way to a member from any page (AGT-5595). One tap starts the conversation about `topic`; without a
 * Google key or with the setting off the same button opens the chat and says "Write to".
 */
@Component({
  selector: 'app-mobile-talk-button',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-talk-button.html',
  styleUrl: './mobile-talk-button.scss',
})
export class MobileTalkButtonComponent {
  private readonly service = inject(MobileTalkService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly offline = inject(MobileConnectionService).offline;
  readonly topic = input.required<TalkTopic | null>();
  /** Replaces "Talk to <name>"; writing always names the member. */
  readonly label = input<string | null>(null);
  /** A small button for a row: the sign with one word below it. */
  readonly small = input(false);
  readonly primary = input(false);
  readonly disabled = input(false);

  protected readonly view = computed(() => {
    const topic = this.topic();
    if (!topic || this.readOnly()) return null;
    const way = this.service.way(topic.person.project);
    const { name } = topic.person;
    // The place stays the same while the server is asked, so nothing moves under the finger.
    return { topic, way, word: way === 'write' ? 'Write' : 'Talk', blocked: way === null || this.offline() || this.disabled(),
      text: way === 'write' ? `Write to ${name}` : this.label() ?? `Talk to ${name}` };
  });

  constructor() {
    effect(() => {
      const project = this.topic()?.person.project;
      if (project && !this.readOnly() && !this.offline()) untracked(() => void this.service.check(project));
    });
  }

  protected open(topic: TalkTopic): void {
    if (this.view()?.way === 'talk') this.service.start(topic);
    else this.service.write(topic.person);
  }
}
