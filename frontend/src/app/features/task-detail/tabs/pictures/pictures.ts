import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import type { TaskDetailComponent } from '../../task-detail';
import type { CardPicture, CardScene } from '../../components/card-pictures/card-picture';
import { ChatComposerHandoffService } from '../../../../services/chat-composer-handoff.service';
import { formatDayTime } from '../../../../services/format.util';
import { PictureMarksComponent } from '../../../screenshots';
import { noPicturesReason, pickPicture, pictureLabel, type PictureSize } from '../../components/card-pictures/card-pictures.model';
import { PictureStageComponent } from '../../components/card-pictures/picture-stage/picture-stage';
import { PictureSwitchesComponent } from '../../components/card-pictures/picture-switches/picture-switches';
import { SceneHeadComponent } from '../../components/card-pictures/scene-head/scene-head';
import { CardChatFocusService } from '../../state/card-chat-focus.service';
import { taskDetailShortcutTargetAllowed } from '../../task-detail-keyboard.util';

/** A larger file is not loaded as a small picture; the gallery loads it when the person opens it. */
const MAX_SMALL_BYTES = 2 * 1024 * 1024;

const SEEN: Readonly<Record<CardPicture['seen'], { tone: StatusTone; label: string }>> = {
  yes: { tone: 'success', label: 'Yes' },
  no: { tone: 'warning', label: 'No, nobody has judged it yet' },
  'not-recorded': { tone: 'neutral', label: 'Not recorded' },
};
const SOURCES: Readonly<Record<string, string>> = {
  real: 'A running Studio', mocked: 'Example data', composite: 'Put together from several pictures', pinned: 'The fixed example workspace',
};

/** All pictures of the card in one gallery (AGT-5869): one scene at a time, in the variants its delivery has. */
@Component({
  selector: 'app-task-pictures-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PictureMarksComponent, PictureStageComponent, PictureSwitchesComponent, SceneHeadComponent,
    SegmentedControlComponent, StatusIndicatorComponent, StudioIconComponent],
  templateUrl: './pictures.html',
  styleUrl: './pictures.scss',
  host: { '(document:keydown)': 'onKey($event)' },
})
export class TaskPicturesTabComponent {
  readonly card = input.required<TaskDetailComponent>();

  private readonly chatFocus = inject(CardChatFocusService);
  private readonly composer = inject(ChatComposerHandoffService);
  private readonly modals = inject(ModalStackService);
  private readonly strip = viewChild<ElementRef<HTMLElement>>('strip');

  protected readonly pictures = computed(() => this.card().pictures);
  protected readonly emptyReason = computed(() => noPicturesReason(this.card().figures.value(), this.card().figures.loadState() === 'error'));

  protected readonly sizes: readonly SegmentedOption<PictureSize>[] = [
    { value: 'fit', label: 'Fit', testid: 'picture-size-fit' },
    { value: 'actual', label: 'Actual size', testid: 'picture-size-actual' },
  ];
  protected readonly size = signal<PictureSize>('fit');
  protected readonly maximized = signal(false);

  protected readonly label = computed(() => {
    const [scene, shown] = [this.pictures().scene(), this.pictures().shown()];
    return scene && shown ? pictureLabel(scene, shown) : '';
  });
  /** The acceptance conditions the shown picture proves (AGT-5870). */
  protected readonly proves = computed<readonly string[]>(() => {
    const path = this.pictures().shown()?.path;
    return (this.card().team.value()?.conditions.items ?? [])
      .filter(({ kind, reference, state }) => kind === 'picture' && state !== 'open' && !!path && reference?.replace(/^(\.?\/)+/, '') === path)
      .map(({ text }) => text);
  });
  protected readonly small = computed(() => this.pictures().scenes().map(scene => {
    const picture = pickPicture(scene.pictures, { stage: 'after', device: 'desktop', theme: 'light' })!;
    return { scene, url: picture.sizeBytes <= MAX_SMALL_BYTES ? picture.url : null, unseen: scene.pictures.some(item => item.seen === 'no') };
  }));

  constructor() {
    effect(() => {
      const scene = this.pictures().scene();
      if (scene) this.pictures().writeAddress(scene.id);
    });
    // Only the strip scrolls to the small picture, never the page.
    afterRenderEffect(() => {
      const strip = this.strip()?.nativeElement;
      const item = strip?.children[this.pictures().index()] as HTMLElement | undefined;
      if (strip && item) strip.scrollLeft = item.offsetLeft - strip.offsetLeft - (strip.clientWidth - item.offsetWidth) / 2;
    });
    // A chat that is about a picture stays with the one on the stage.
    effect(() => {
      const [scene, shown] = [this.pictures().scene(), this.pictures().shown()];
      if (scene && shown && untracked(this.chatFocus.focus)?.kind === 'picture') this.selectForChat(scene, shown);
    });
    let leave: (() => void) | null = null;
    effect(() => {
      leave?.();
      leave = this.maximized() ? this.modals.push('picture-gallery', () => this.maximized.set(false)) : null;
    });
    inject(DestroyRef).onDestroy(() => leave?.());
  }

  protected seen(picture: CardPicture): { tone: StatusTone; label: string } {
    return SEEN[picture.seen];
  }

  protected source(picture: CardPicture): string | null {
    return SOURCES[picture.source] ?? null;
  }

  protected taken(picture: CardPicture): string {
    return formatDayTime(picture.takenAt) + (picture.attempt === null ? '' : `, attempt ${picture.attempt}`);
  }

  /** Pictures of one variant differ in their attempt, and sometimes in their width. */
  protected versionName(picture: CardPicture): string {
    const widths = new Set(this.pictures().versions().map(version => version.viewWidth));
    return this.taken(picture) + (widths.size > 1 && picture.viewWidth ? `, ${picture.viewWidth} px` : '');
  }

  protected chooseVersion(event: Event): void {
    this.pictures().chooseVersion((event.target as HTMLSelectElement).value);
  }

  protected comment(): void {
    const [scene, shown] = [this.pictures().scene(), this.pictures().shown()];
    if (!scene || !shown) return;
    this.maximized.set(false);
    this.selectForChat(scene, shown);
    this.composer.opened.update(count => count + 1);
  }

  /** The arrow keys change the scene, except where they already have a use: in a switch, a field or a picture that scrolls. */
  protected onKey(event: KeyboardEvent): void {
    const by = event.key === 'ArrowLeft' ? -1 : event.key === 'ArrowRight' ? 1 : 0;
    if (!by || event.shiftKey || !taskDetailShortcutTargetAllowed(event)) return;
    const target = event.target as Element;
    if (target !== document.body && !target.closest?.('.detail__content')) return;
    if (target.closest?.('[data-size="actual"]')) return;
    event.preventDefault();
    this.pictures().step(by);
  }

  private selectForChat(scene: CardScene, shown: CardPicture): void {
    this.chatFocus.select({ kind: 'picture', pictureId: shown.path, caption: pictureLabel(scene, shown) });
  }
}
