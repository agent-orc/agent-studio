import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { connectionLost } from '../../../../../services/server-connection.service';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileHeaderActionsComponent } from '../../../kit/mobile-header-actions/mobile-header-actions';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { clockText, episodeLead, episodeTitle, lengthText, nextSpoken, soundState, speakerName } from '../../../models/listen';
import { ListenPlayerService } from '../../../services/listen-player.service';
import { ListenService } from '../../../services/listen.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';

/** How often an open episode asks for the sound that is still being recorded. */
const PREPARING_MS = 20_000;

/** One episode: who speaks, its chapters and what they say. */
@Component({
  selector: 'app-mobile-listen-episode',
  imports: [MobileFaceComponent, MobileHeaderActionsComponent, MobileLinkDirective, MobileStateComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './listen-episode.html',
  styleUrl: './listen-episode.scss',
})
export class ListenEpisodeComponent {
  readonly episodeId = input.required<string>();

  private readonly listen = inject(ListenService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly player = inject(ListenPlayerService);
  protected readonly route = inject(MobileRouteService);

  protected readonly failure = signal<'gone' | 'offline' | 'error' | null>(null);
  protected readonly detail = computed(() => this.failure() === 'gone' ? null : this.listen.detail(this.episodeId()));
  protected readonly view = computed(() => {
    const detail = this.detail();
    if (!detail) return null;
    const { episode, chapters } = detail;
    return {
      title: episodeTitle(episode), lead: episodeLead(episode), sound: soundState(episode),
      play: nextSpoken(chapters, 0) === null ? null : episode.seconds === null ? 'Listen' : `Listen, ${lengthText(episode.seconds)}`,
      faces: episode.speakers.map(speaker => ({ role: speaker.role, name: speakerName(speaker) })),
      chapters: chapters.map((chapter, index) => ({
        index, title: chapter.title, text: chapter.text, speaker: speakerName(chapter.speaker), occurrenceId: chapter.occurrenceId,
        spoken: chapter.soundUrl !== null, length: chapter.soundUrl !== null && chapter.seconds !== null ? clockText(chapter.seconds) : 'Text',
      })),
    };
  });
  /** The role that speaks now. */
  protected readonly speaking = computed(() => {
    const current = this.player.current();
    return this.player.phase() === 'playing' && current?.episode.id === this.episodeId() ? current.chapter.speaker.role : null;
  });

  constructor() {
    const connection = inject(MobileConnectionService);
    connection.describe(this.listen.pageState);
    connection.onReturn(() => this.load());
    effect(() => {
      this.episodeId();
      untracked(() => this.load());
    });
    effect(onCleanup => {
      if (this.detail()?.episode.sound !== 'preparing') return;
      const timer = setTimeout(() => void this.read(), PREPARING_MS);
      onCleanup(() => clearTimeout(timer));
    });
  }

  protected load(): void {
    this.failure.set(null);
    // The age of the page and the copy on this device belong to the list.
    void this.listen.load();
    void this.read();
  }

  /** Play or pause a chapter; one without sound shows its text. */
  protected open(index: number): void {
    if (this.player.plays(this.episodeId(), index) && this.player.phase() !== 'question') this.player.toggle();
    else if (this.detail()?.chapters[index].soundUrl) this.player.play(this.detail()!, index);
    else this.host.nativeElement.querySelector(`[data-chapter="${index}"]`)?.scrollIntoView({ block: 'start' });
  }

  protected listenAll(): void {
    const detail = this.detail();
    if (detail) this.player.play(detail);
  }

  protected playing(index: number): boolean {
    return this.player.phase() === 'playing' && this.player.plays(this.episodeId(), index);
  }

  private async read(): Promise<void> {
    const id = this.episodeId();
    try {
      await this.listen.loadDetail(id);
      if (!this.destroyRef.destroyed && id === this.episodeId()) this.failure.set(null);
    } catch (error: unknown) {
      if (this.destroyRef.destroyed || id !== this.episodeId()) return;
      this.failure.set(error instanceof HttpErrorResponse && (error.status === 404 || error.status === 403) ? 'gone' : connectionLost(error) ? 'offline' : 'error');
    }
  }
}
