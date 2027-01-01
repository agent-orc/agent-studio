import {
  ChangeDetectionStrategy,
  Component,
  ViewEncapsulation,
  ElementRef,
  afterNextRender,
  effect,
  input,
  output,
  signal,
  viewChild,
  DestroyRef,
  inject,
} from '@angular/core';
import type { Picture } from '../model';
import { draw } from './scene';

@Component({
  selector: 'app-city-stage',
  encapsulation: ViewEncapsulation.None,
  templateUrl: './stage.html',
  styleUrl: './stage.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StageComponent {
  readonly picture = input.required<Picture>();
  readonly pickFile = output<string>();
  readonly missing = signal(false);
  readonly hint = signal<{ message: string; x: number; y: number } | null>(null);
  private readonly host = viewChild.required<ElementRef<HTMLElement>>('host');
  private readonly labels = viewChild.required<ElementRef<HTMLElement>>('labels');
  private scene?: ReturnType<typeof draw>;
  private files?: Picture['buildings'];
  private readonly destroy = inject(DestroyRef);
  constructor() {
    afterNextRender(() => {
      this.show(this.picture());
    });
    effect(() => {
      const next = this.picture();
      if (!this.scene) return;
      if (
        this.files?.length !== next.buildings.length ||
        this.files.some((b, i) => b.file !== next.buildings[i].file)
      ) {
        this.scene.dispose();
        this.hint.set(null);
        this.show(next);
      } else this.scene.update(next);
    });
    this.destroy.onDestroy(() => this.scene?.dispose());
  }
  private show(picture: Picture) {
    const host = this.host().nativeElement;
    this.files = picture.buildings;
    this.scene = draw(
      host,
      this.labels().nativeElement,
      picture,
      (path) => this.pickFile.emit(path),
      (message, x, y) => {
        this.hint.set(
          message
            ? {
                message,
                x: Math.max(0, Math.min(host.clientWidth - 230, x + 12)),
                y: Math.max(0, y - 76),
              }
            : null,
        );
      },
    );
    this.missing.set(!this.scene);
  }
  home() {
    this.scene?.home();
  }
}
