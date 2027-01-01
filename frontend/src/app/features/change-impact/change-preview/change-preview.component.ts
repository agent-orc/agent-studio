import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, output, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ChangeConsequencesComponent } from '../change-consequences/change-consequences.component';
import { CHANGE_PREVIEW_URL, type ChangePreview, type ChangePreviewRequest } from '../change-impact.model';

/**
 * AGT-4977 (owner decision E55): the consequences of a watched change before it is saved.
 * The panel loads the preview for its request and confirms with the preview id, which the
 * caller sends with the save. Only a fixed-limit violation disables the confirmation.
 */
@Component({
  selector: 'app-change-preview',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ChangeConsequencesComponent, LoadingSurfaceComponent, PendingButtonDirective],
  templateUrl: './change-preview.component.html',
  styleUrl: './change-preview.component.scss',
})
export class ChangePreviewComponent {
  private readonly http = inject(HttpClient);
  readonly request = input.required<ChangePreviewRequest>();
  readonly confirmLabel = input('Save');
  readonly cancelLabel = input('Cancel');
  readonly embedded = input(false);
  readonly busy = input(false);
  readonly confirmDisabled = input(false);
  readonly confirmed = output<string>();
  readonly cancelled = output<void>();
  protected readonly preview = signal<ChangePreview | null>(null);
  protected readonly failed = signal(false);
  private readonly attempt = signal(0);
  protected readonly headingId = `change-preview-${nextId++}`;

  constructor() {
    effect(onCleanup => {
      const request = this.request();
      this.attempt();
      untracked(() => { this.preview.set(null); this.failed.set(false); });
      const call = this.http.post<ChangePreview>(CHANGE_PREVIEW_URL, request).subscribe({
        next: preview => this.preview.set(normalize(preview)),
        error: () => this.failed.set(true),
      });
      onCleanup(() => call.unsubscribe());
    });
  }

  protected retry(): void { this.attempt.update(value => value + 1); }

  protected confirm(preview: ChangePreview): void {
    if (!preview.blocked && !this.busy() && !this.confirmDisabled()) this.confirmed.emit(preview.id);
  }
}

/** Lists are always arrays, so an older or partial answer still renders. */
function normalize(preview: ChangePreview): ChangePreview {
  const list = <T>(value: T[] | null | undefined): T[] => Array.isArray(value) ? value : [];
  const violations = list(preview.violations);
  return {
    ...preview, usedBy: list(preview.usedBy), unheldRelations: list(preview.unheldRelations),
    openCards: list(preview.openCards), runningDecisions: list(preview.runningDecisions), violations,
    weeklyCost: preview.weeklyCost ?? null, blocked: preview.blocked || violations.length > 0,
  };
}

let nextId = 0;
