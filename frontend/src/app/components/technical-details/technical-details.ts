import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import type { TaskInfo } from '../../models/task.model';

let nextId = 0;

/**
 * AGT-5405: the stored text behind a plain reason, as Markdown, closed by default.
 * It shows nothing when the page already shows the stored text. A board card carries
 * only the start of its park reason, so `card` reads the full text on first open.
 */
@Component({
  selector: 'app-technical-details',
  imports: [DisclosureMarkerComponent, MarkdownViewComponent],
  templateUrl: './technical-details.html',
  styleUrl: './technical-details.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TechnicalDetailsComponent {
  /** The stored text. */
  readonly stored = input.required<string | null | undefined>();
  /** The text the page shows instead of it; absent when an older server sent none and the page shows `stored`. */
  readonly shown = input<string | null>();
  /** Codes that belong to the stored text, such as a stop code. */
  readonly code = input<string | null>();
  /** The escalated card whose full park reason `stored` shortens. */
  readonly card = input<TaskInfo | null>();

  private readonly http = inject(HttpClient);
  protected readonly bodyId = `technical-details-${nextId++}`;
  protected readonly open = signal(false);
  // Keyed by the shortened text, so a new park reason is read again.
  private readonly full = linkedSignal<string | null | undefined, string | null>({ source: this.stored, computation: () => null });
  protected readonly text = computed(() => this.full() ?? this.stored()?.trim() ?? '');
  protected readonly visible = computed(() => !!this.code()
    || (!!this.text() && this.shown() != null && this.text() !== this.shown()?.trim()));

  protected toggle(event: Event): void {
    // The control also sits on board cards, where a click opens the card.
    event.stopPropagation();
    this.open.update(open => !open);
    const card = this.card();
    if (!this.open() || !card || this.full() !== null) return;
    const stored = this.stored();
    this.http.get<{ data?: { parkedBlocker?: { reason?: string | null } | null } | null }>(
      `/api/tasks/${encodeURIComponent(card.id)}/details/overview`, { params: { project: card.projectName } },
    ).subscribe({
      next: ({ data }) => {
        const reason = data?.parkedBlocker?.reason?.trim();
        if (reason && this.stored() === stored) this.full.set(reason);
      },
      // The start of the text stays on the page; opening again repeats the read.
      error: () => undefined,
    });
  }
}
