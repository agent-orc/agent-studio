import { formatDate } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, LOCALE_ID, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui';
import { firstValueFrom, type Subscription } from 'rxjs';
import { type TeamMemberLatestRun, type TeamMemberRunAccepted, type TeamMemberRunRefusal, runLine } from './team-member-run-line.model';

const REFRESH_MS = 5_000;

/** AGT-5409: one line below "Run now" with the state of the member's latest run, or why it was refused. */
@Component({ selector: 'app-team-member-run-line', standalone: true, imports: [StatusIndicatorComponent],
  templateUrl: './team-member-run-line.html', styleUrl: './team-member-run-line.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class TeamMemberRunLineComponent {
  readonly workspaceId = input.required<string>();
  /** Null for a member that has no Run now; the line then stays empty. */
  readonly memberId = input.required<string | null>();
  /** The member as last loaded; a change of it reads the run again. */
  readonly refresh = input<unknown>();
  /** Replaces the latest run for a member that is switched off. */
  readonly idle = input<string | null>(null);
  /** A request that failed without a reason from the server. */
  readonly failed = output<unknown>();

  private readonly http = inject(HttpClient);
  private readonly locale = inject(LOCALE_ID);
  private readonly latest = signal<TeamMemberLatestRun | null>(null);
  private readonly refused = signal<TeamMemberRunRefusal | null>(null);
  readonly requesting = signal(false);
  /** A role without sessions of its own never runs on request here. */
  readonly blocked = computed(() => this.latest()?.refusal?.reason === 'role-without-sessions');
  readonly line = computed(() => {
    const idle = this.idle();
    return idle ? { tone: 'neutral' as const, label: idle }
      : runLine(this.latest(), this.refused(), at => formatDate(at, 'HH:mm', this.locale));
  });

  private readonly root = computed(() => {
    const member = this.memberId();
    return member && this.workspaceId()
      ? `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/${encodeURIComponent(member)}` : '';
  });
  private reading: Subscription | null = null;
  private next: ReturnType<typeof setTimeout> | undefined;
  private shown = '';
  private destroyed = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => { this.destroyed = true; });
    effect(onCleanup => {
      const root = this.root();
      this.refresh();
      if (root !== this.shown) this.latest.set(null);
      this.shown = root;
      this.refused.set(null);
      if (root) this.read(root);
      onCleanup(() => this.stop());
    });
  }

  async request(): Promise<void> {
    const root = this.root();
    if (!root || this.requesting()) return;
    this.requesting.set(true); this.refused.set(null);
    try {
      const accepted = await firstValueFrom(this.http.post<TeamMemberRunAccepted>(`${root}/run-now`, {}));
      if (this.destroyed || root !== this.root()) return;
      this.latest.set({ refusal: null, run: { state: accepted.state, plannedAtUtc: accepted.requestedAtUtc } });
      this.stop(); this.schedule(root);
    } catch (failure) {
      if (this.destroyed || root !== this.root()) return;
      const refusal = failure instanceof HttpErrorResponse && failure.status === 409
        ? failure.error as Partial<TeamMemberRunRefusal> | null : null;
      if (refusal?.reason && refusal.reasonText) this.refused.set({ reason: refusal.reason, reasonText: refusal.reasonText });
      else this.failed.emit(failure);
    } finally { this.requesting.set(false); }
  }

  private read(root: string): void {
    this.reading = this.http.get<TeamMemberLatestRun>(`${root}/latest-run`).subscribe({
      next: latest => {
        // A refusal must not hide the progress of the session that is still open.
        if (latest.run?.state !== this.latest()?.run?.state) this.refused.set(null);
        this.latest.set(latest); this.schedule(root);
      },
      // Keep the last known state and ask again while its run is open.
      error: () => this.schedule(root),
    });
  }

  private schedule(root: string): void {
    const state = this.latest()?.run?.state;
    if (state === 'planned' || state === 'waiting' || state === 'running')
      this.next = setTimeout(() => this.read(root), REFRESH_MS);
  }

  private stop(): void {
    this.reading?.unsubscribe();
    clearTimeout(this.next);
  }
}
