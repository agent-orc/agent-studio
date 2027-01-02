import { DestroyRef, computed, inject, linkedSignal, signal, type Signal } from '@angular/core';
import { pictureSceneOfTask, pictureScenePath } from '../../../../core/navigation/task-detail-pane';
import { routeSegmentOf, withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { isTaskRouteOf } from '../../../../core/navigation/studio-route';
import type { CardPicturesView, CardScene } from './card-picture';
import type { TaskInfo } from '../../../../models/task.model';
import { cardRead } from '../../services/card-read';
import { taskUrlKey } from '../../state/task-url';
import { pickPicture, versionsOf, wishAfter, type PictureSide, type PictureWish } from './card-pictures.model';

/**
 * The pictures of the open card and the one that is shown (AGT-5869). Overview and the Pictures tab share
 * it, so the gallery opens where Overview stood. Create it in an injection context.
 */
export class CardPictures {
  private readonly read;
  private readonly reference = computed(() => taskUrlKey(this.info()) ?? this.info().id);

  readonly loadState;
  readonly scenes = computed(() => this.read.value() ?? [], { equal: (a, b) => JSON.stringify(a) === JSON.stringify(b) });

  private readonly sceneId = linkedSignal<string, string | null>({ source: this.reference, computation: sceneOfAddress });
  readonly index = computed(() => Math.max(0, this.scenes().findIndex(scene => scene.id === this.sceneId())));
  readonly scene = computed<CardScene | null>(() => this.scenes()[this.index()] ?? null);

  private readonly start = computed(() => ({ card: this.reference(), phone: this.phone() }),
    { equal: (a, b) => a.card === b.card && a.phone === b.phone });
  /** The variant the person chose stays when the scene changes. A phone begins with the phone picture. */
  private readonly wish = linkedSignal<{ phone: boolean }, PictureWish>({
    source: this.start,
    computation: ({ phone }) => ({ stage: 'after', device: phone ? 'phone' : 'desktop', theme: 'light' }),
  });
  /** One picture among several of the same variant, such as the one of an earlier attempt. */
  private readonly path = signal<string | null>(null);

  readonly shown = computed(() => {
    const scene = this.scene();
    return scene && (scene.pictures.find(picture => picture.path === this.path()) ?? pickPicture(scene.pictures, this.wish()));
  });
  readonly versions = computed(() => {
    const [scene, shown] = [this.scene(), this.shown()];
    return scene && shown ? versionsOf(scene, shown) : [];
  });

  constructor(private readonly info: Signal<TaskInfo>, private readonly phone: Signal<boolean>, disabled: Signal<boolean>) {
    this.read = cardRead<CardPicturesView, CardScene[]>(info,
      (project, card) => disabled() ? null : `/api/tasks/${card}/pictures?project=${project}`, answer => answer.scenes ?? []);
    this.loadState = this.read.loadState;
    const follow = () => {
      const named = sceneOfAddress(this.reference());
      if (named) this.show(named);
    };
    for (const event of ['popstate', 'hashchange']) window.addEventListener(event, follow);
    inject(DestroyRef).onDestroy(() => {
      for (const event of ['popstate', 'hashchange']) window.removeEventListener(event, follow);
    });
  }

  refresh(): void {
    this.read.refresh();
  }

  show(scene: string): void {
    if (scene === this.scene()?.id) return;
    this.sceneId.set(scene);
    this.path.set(null);
  }

  step(by: 1 | -1): void {
    const next = this.scenes()[this.index() + by];
    if (next) this.show(next.id);
  }

  choose(side: PictureSide, value: string): void {
    const scene = this.scene();
    if (!scene) return;
    this.wish.update(wish => wishAfter(scene, wish, side, value));
    this.path.set(null);
  }

  chooseVersion(path: string): void {
    this.path.set(path);
  }

  /** Puts the shown scene into the address of the card. */
  writeAddress(scene: string): void {
    const reference = this.reference();
    if (!isTaskRouteOf(reference) || sceneOfAddress(reference) === scene) return;
    const hash = withRouteSegment(window.location.hash, pictureScenePath(reference, scene));
    window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search + hash);
  }
}

function sceneOfAddress(reference: string): string | null {
  return pictureSceneOfTask(routeSegmentOf(window.location.hash) ?? '', reference);
}
