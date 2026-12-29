import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, computed, inject, signal, viewChild,
} from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { copyTextToClipboard } from '../../../../services/clipboard.util';
import { copyFeedback, type CopyState } from '../../../../services/copy-feedback.util';
import type { VoiceLookup } from '../../../voice-conversation';
import { MobileFaceComponent } from '../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileTalkService } from '../../services/mobile-talk.service';
import { MobileUpdateService } from '../../services/mobile-update.service';
import { plainText } from '../read/models/reading-text';

interface TalkState { readonly tone: StatusTone; readonly label: string }

const LOOKUP_STATES: Readonly<Record<VoiceLookup['state'], TalkState>> = {
  checking: { tone: 'running', label: 'Looking it up' },
  done: { tone: 'success', label: 'Found' },
  stopped: { tone: 'neutral', label: 'Stopped' },
  failed: { tone: 'danger', label: 'The answer could not be found' },
};
const MARKS: Readonly<Record<string, TalkState>> = {
  proven: { tone: 'success', label: 'Proven' },
  derived: { tone: 'info', label: 'Derived' },
  unknown: { tone: 'warning', label: 'Not found out' },
};

/** The conversation with a member as a full page, `#/m/talk` (AGT-5595). Leaving the page ends it, which {@link MobileTalkService} does. */
@Component({
  selector: 'app-mobile-talk-page',
  imports: [MobileFaceComponent, MobileLinkDirective, MobilePageComponent, MobileStateComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './talk.html',
  styleUrl: './talk.scss',
})
export class MobileTalkPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly service = inject(MobileTalkService);
  protected readonly voice = this.service.voice;
  protected readonly topic = this.service.topic;
  private readonly transcript = viewChild<ElementRef<HTMLElement>>('transcript');

  protected readonly state = computed<TalkState>(() => {
    const { voice } = this;
    if (voice.phase() === 'idle') return { tone: 'neutral', label: 'Ended' };
    if (voice.paused()) return { tone: 'warning', label: 'Paused' };
    if (voice.phase() === 'connecting') return { tone: 'running', label: 'Connecting' };
    if (voice.speaking()) return { tone: 'info', label: 'Speaking' };
    if (voice.lookups.running()) return { tone: 'running', label: 'Looking something up' };
    if (voice.thinking()) return { tone: 'running', label: 'Thinking' };
    return voice.muted() ? { tone: 'neutral', label: 'Your microphone is off' } : { tone: 'success', label: 'Listening' };
  });
  protected readonly elapsed = computed(() => {
    const seconds = Math.floor(this.voice.elapsedMs() / 1000);
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')} of 10:00`;
  });
  protected readonly lookups = computed(() => this.voice.lookups.all().map(({ key, question, state, result }) => ({
    key, question: plainText(question), state: result ? MARKS[result.mark] ?? MARKS['unknown'] : LOOKUP_STATES[state],
    text: result && plainText(result.text),
  })));
  private readonly copied = signal<CopyState>('idle');
  protected readonly copyText = computed(() => copyFeedback(this.copied()).text);

  constructor() {
    // A reload for a new version would end the conversation.
    inject(DestroyRef).onDestroy(inject(MobileUpdateService).holdForAnswer());
    afterRenderEffect(() => {
      this.voice.lines();
      const list = this.transcript()?.nativeElement;
      if (list) list.scrollTop = list.scrollHeight;
    });
  }

  protected back(): void {
    this.route.up();
  }

  protected async copyNotes(): Promise<void> {
    const done = await copyTextToClipboard(this.voice.notes().map(note => `- ${note.text}`).join('\n'));
    this.copied.set(done ? 'copied' : 'failed');
    setTimeout(() => this.copied.set('idle'), 2000);
  }
}
