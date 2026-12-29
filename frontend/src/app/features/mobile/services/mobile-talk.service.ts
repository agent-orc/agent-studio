import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { catchError, firstValueFrom, map, of } from 'rxjs';
import { studioProjectSlug } from '../../../core/navigation/studio-project-slug.util';
import { voiceConversationUrl, type VoiceConversationState } from '../../../models/voice-conversation.model';
import { ChatComposerHandoffService } from '../../../services/chat-composer-handoff.service';
import { VoiceConversation } from '../../voice-conversation';
import type { TalkPerson, TalkTopic } from '../models/talk-topic';
import { ListenPlayerService } from './listen-player.service';
import { MobileRouteService } from './mobile-route.service';

/** A short look at another app or a message only pauses the conversation; a locked phone is away for longer. */
const AWAY_MS = 5000;
/** A phone takes the microphone away for a moment when the page comes back; a call keeps it. */
const INTERRUPTED_MS = 2000;
/** A setting older than this is read again when a button with it shows. */
const STALE_MS = 60_000;
const AWAY = 'The conversation ended because the screen was locked or another app was open.';
const CALLED = 'The conversation ended because a call or another app took the microphone.';

/** How a member can be reached: by voice, or only in writing. */
type TalkWay = 'talk' | 'write';

/**
 * The conversation of the phone view (AGT-5595). A tap on any page starts it, so it lives beside the pages; it ends
 * when the page `#/m/talk` closes, when the phone is locked and when a call takes the microphone. A hidden page sends
 * no speech, and after a short time away only a tap goes on.
 */
@Injectable()
export class MobileTalkService {
  private readonly http = inject(HttpClient);
  private readonly route = inject(MobileRouteService);
  private readonly chat = inject(ChatComposerHandoffService);
  private readonly podcast = inject(ListenPlayerService);
  readonly voice = inject(VoiceConversation);
  readonly topic = signal<TalkTopic | null>(null);

  private readonly ways = signal<ReadonlyMap<string, TalkWay>>(new Map());
  private readonly readAt = new Map<string, number>();
  private readonly visible = signal(true);
  /** When the page was hidden while a conversation ran. */
  private hiddenAt: number | null = null;
  private awayTimer: ReturnType<typeof setTimeout> | undefined;
  private readonly wasAway = signal(false);
  /** Why the conversation ended, when the person did not end it. */
  readonly ending = computed(() => this.wasAway() ? AWAY : this.voice.ending());
  readonly problem = computed(() => this.wasAway() ? '' : this.voice.problem());

  constructor() {
    effect(() => {
      if (this.route.page() !== 'talk') untracked(() => this.close());
    });
    effect(onCleanup => {
      // Some phones also take it from a hidden page, for which the time away counts.
      if (!this.visible() || !this.voice.interrupted()) return;
      const timer = setTimeout(() => this.voice.end(CALLED), INTERRUPTED_MS);
      onCleanup(() => clearTimeout(timer));
    });
    const onVisibility = () => this.follow(document.visibilityState === 'visible');
    document.addEventListener('visibilitychange', onVisibility);
    inject(DestroyRef).onDestroy(() => {
      document.removeEventListener('visibilitychange', onVisibility);
      clearTimeout(this.awayTimer);
    });
  }

  /** The way to a member of this project; null until the server answered. */
  way(project: string): TalkWay | null {
    return this.ways().get(project) ?? null;
  }

  /** Reads whether the voice conversation of a project can be used. Anything but a clear yes is writing. */
  async check(project: string): Promise<void> {
    if (Date.now() - (this.readAt.get(project) ?? -Infinity) < STALE_MS) return;
    this.readAt.set(project, Date.now());
    const way = await firstValueFrom(this.http.get<VoiceConversationState | null>(voiceConversationUrl(project)).pipe(
      map((state): TalkWay => state?.enabled === true && state.keyStored === true && state.canEdit === true ? 'talk' : 'write'),
      catchError(() => {
        // The next page asks again.
        this.readAt.delete(project);
        return of<TalkWay>('write');
      })));
    this.ways.update(ways => new Map(ways).set(project, way));
  }

  /** Call it directly from a tap: the lock of the screen and the sound need one. */
  start(topic: TalkTopic): void {
    this.voice.reset();
    this.topic.set(topic);
    this.talk();
    this.route.open('talk');
  }

  /** Starts another conversation about the same thing; what was said before stays on the page. */
  talk(): void {
    const topic = this.topic();
    if (!topic) return;
    this.hiddenAt = null;
    clearTimeout(this.awayTimer);
    this.wasAway.set(false);
    void this.voice.start({
      project: topic.person.project, memberId: topic.person.id, place: topic.place, pageTitle: topic.title, pageText: () => topic.text,
      questions: topic.questions,
    });
    // The microphone would hear the podcast. The start comes first, because it asks for the wake lock in the tap.
    this.podcast.close();
  }

  /**
   * Opens the Studio chat of the member's project with the member addressed. The
   * browser Back button returns here, and a new tab still starts in the phone view.
   */
  write(person: Pick<TalkPerson, 'handle' | 'project'>): void {
    this.chat.address(person.handle);
    this.route.openStudio(`#/projects/${studioProjectSlug(person.project)}`);
  }

  private close(): void {
    this.voice.reset();
    this.topic.set(null);
    this.wasAway.set(false);
  }

  private follow(visible: boolean): void {
    this.visible.set(visible);
    clearTimeout(this.awayTimer);
    if (!visible) {
      // At once, because nobody knows yet whether the phone is locked.
      this.voice.pause();
      this.hiddenAt = this.voice.phase() === 'idle' ? null : Date.now();
      if (this.hiddenAt !== null) this.awayTimer = setTimeout(() => this.leave(), AWAY_MS);
      return;
    }
    // A locked phone stops the timer, so the time counts. The connection may have ended meanwhile.
    if (this.hiddenAt !== null && Date.now() - this.hiddenAt >= AWAY_MS) this.leave();
    this.hiddenAt = null;
  }

  private leave(): void {
    this.voice.end(AWAY);
    this.wasAway.set(true);
  }
}
