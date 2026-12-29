import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, computed, inject } from '@angular/core';
import { MobileFaceComponent } from '../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { clockText, speakerName } from '../../models/listen';
import { ListenPlayerService } from '../../services/listen-player.service';
import { ListenQuestionComponent } from '../listen-question/listen-question';

/** The bar above the menu while an episode plays (AGT-5594). It stays while the person changes pages. */
@Component({
  selector: 'app-mobile-player',
  imports: [ListenQuestionComponent, MobileFaceComponent, MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-player.html',
  styleUrl: './mobile-player.scss',
})
export class MobilePlayerComponent {
  protected readonly player = inject(ListenPlayerService);
  protected readonly current = this.player.current;
  protected readonly playing = computed(() => this.player.phase() === 'playing');
  protected readonly speaker = computed(() => {
    const chapter = this.current()?.chapter;
    return chapter ? speakerName(chapter.speaker) : '';
  });
  protected readonly time = computed(() => `${clockText(this.player.position())} of ${clockText(this.current()?.chapter.seconds ?? 0)}`);
  protected readonly percent = computed(() => {
    const seconds = this.current()?.chapter.seconds ?? 0;
    return seconds > 0 ? Math.min(100, this.player.position() / seconds * 100) : 0;
  });

  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    const destroyRef = inject(DestroyRef);
    afterNextRender(() => {
      // The "Undo" bar of a page stands above the player, however high it is.
      const observer = new ResizeObserver(() => host.parentElement?.style.setProperty('--m-player-height', `${host.offsetHeight}px`));
      observer.observe(host);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }
}
