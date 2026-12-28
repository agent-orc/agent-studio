import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, effect, inject, input, signal, untracked, viewChild,
} from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { map } from 'rxjs';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { GEMINI_SETTINGS_ROUTE } from '../../../../../models/gemini-key.model';
import { voiceConversationUrl, type VoiceConversationState } from '../../../../../models/voice-conversation.model';
import { copyTextToClipboard } from '../../../../../services/clipboard.util';
import { copyFeedback, type CopyState } from '../../../../../services/copy-feedback.util';
import type { RoundProject } from '../../models/round-project';
import type { RoundPageText } from '../../models/round-page';
import { pageText } from '../../models/round-page-text';
import { seatLabel, type RoundMember, type RoundSeat } from '../../models/round-seat';
import { VoiceAudio } from '../../services/voice-audio';
import { VoiceConversation } from '../../services/voice-conversation';
import { VoiceLookups } from '../../services/voice-lookups';
import { RoundLookupComponent } from '../round-lookup/round-lookup';

const NOTE_KINDS: Readonly<Record<string, string>> = { 'follow-up': 'Follow-up', question: 'Question', remark: 'Remark' };

/**
 * The Owner talks with the member of the page (AGT-5520). With the setting off it shows nothing and connects to
 * nothing; the connection to Google starts with a click on the button and ends with the page.
 */
@Component({
  selector: 'app-round-talk',
  imports: [RoundLookupComponent, StatusIndicatorComponent],
  providers: [VoiceAudio, VoiceConversation, VoiceLookups],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-talk.html',
  styleUrl: './round-talk.scss',
})
export class RoundTalkComponent {
  private readonly http = inject(HttpClient);
  protected readonly talk = inject(VoiceConversation);
  readonly seat = input.required<RoundSeat>();
  readonly member = input.required<RoundMember>();
  readonly project = input.required<RoundProject>();
  /** The written report on the page; null while the page shows the latest team report instead. */
  readonly text = input.required<RoundPageText | null>();

  private readonly transcript = viewChild<ElementRef<HTMLElement>>('transcript');
  /** The button that starts or ends, whichever the page has. */
  private readonly action = viewChild<ElementRef<HTMLElement>>('action');
  private shownPhase = 'idle';
  private readonly projectName = computed(() => this.project().name);
  private readonly setting = rxResource({
    params: () => this.projectName(),
    stream: ({ params }) => this.http.get<VoiceConversationState | null>(voiceConversationUrl(params))
      // Anything but a clear yes is off, such as the answer of an older server.
      .pipe(map(answer => answer?.enabled === true && answer.canEdit === true ? answer : null)),
  });
  /** Set only when the setting is on and this person is the Owner. */
  protected readonly voice = computed(() => this.setting.hasValue() ? this.setting.value() : null);
  protected readonly copied = signal<CopyState>('idle');
  protected readonly copyText = computed(() => copyFeedback(this.copied()).text);
  protected readonly notes = computed(() => this.talk.notes().map(note => ({ ...note, kind: NOTE_KINDS[note.kind] ?? 'Remark' })));
  protected readonly state = computed<{ label: string; tone: StatusTone }>(() =>
    this.talk.phase() === 'connecting' ? { label: 'Connecting', tone: 'running' }
      : this.talk.muted() ? { label: 'Microphone muted', tone: 'neutral' } : { label: 'Listening', tone: 'success' });
  protected readonly elapsed = computed(() => {
    const seconds = Math.floor(this.talk.elapsedMs() / 1000);
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')} of 10:00`;
  });

  constructor() {
    const subject = computed(() => `${this.project().id} ${this.member().id}`);
    effect(() => {
      subject();
      untracked(() => {
        this.talk.reset();
        this.copied.set('idle');
      });
    });
    afterRenderEffect(() => {
      this.talk.lines();
      const list = this.transcript()?.nativeElement;
      if (list) list.scrollTop = list.scrollHeight;
    });
    afterRenderEffect(() => {
      const phase = this.talk.phase();
      // The control that had the focus is gone, so the keyboard goes on at the one in its place.
      if (phase !== this.shownPhase && document.activeElement === document.body) this.action()?.nativeElement.focus();
      this.shownPhase = phase;
    });
  }

  protected keyHref(): string {
    return withRouteSegment(window.location.hash, GEMINI_SETTINGS_ROUTE);
  }

  protected start(): void {
    void this.talk.start({
      project: this.projectName(), memberId: this.member().id, pageTitle: `Morning round, ${seatLabel(this.seat())}`,
      pageText: () => pageText(this.seat(), this.project(), this.text(), new Date()),
    });
  }

  protected send(event: Event, field: HTMLInputElement): void {
    event.preventDefault();
    this.talk.type(field.value);
    field.value = '';
  }

  protected async copyNotes(): Promise<void> {
    const done = await copyTextToClipboard(this.notes().map(note => `- ${note.kind}: ${note.text}`).join('\n'));
    this.copied.set(done ? 'copied' : 'failed');
    setTimeout(() => this.copied.set('idle'), 2000);
  }
}
