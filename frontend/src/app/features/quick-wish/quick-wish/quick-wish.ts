import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { EMPTY, Subject, catchError, startWith, switchMap } from 'rxjs';
import { QuickChangeUpdates } from '../../../core/quick-change-updates';
import { clearVisibleInterval, setVisibleInterval } from '../../../utils/visible-interval';
import { RunningChangeComponent } from '../running-change/running-change';
import { endpoint, visibleChanges, type QuickTarget, type WishCard, type WishSnapshot } from './quick-wish.model';

@Component({
  selector: 'app-quick-wish',
  imports: [RunningChangeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './quick-wish.html',
  styleUrl: './quick-wish.scss',
})
export class QuickWishComponent {
  private readonly http = inject(HttpClient);
  private readonly hub = inject(QuickChangeUpdates);
  private readonly destroy = inject(DestroyRef);
  readonly available = output<void>();
  readonly project = input('');
  readonly phone = input(false);
  readonly composing = signal(true);
  readonly projects = input<readonly string[]>([]);
  readonly picked = signal('');
  readonly name = computed(() => this.project() || (this.projects().includes(this.picked()) ? this.picked() : this.projects()[0]));
  readonly snapshot = signal<WishSnapshot | null>(null);
  readonly text = signal('');
  readonly choice = signal<QuickTarget>('beta');
  readonly busy = signal(false);
  readonly error = signal('');
  readonly stale = signal(false);
  readonly refresh = new Subject<void>();
  private retry?: { body: string; id: string };

  readonly options = computed(() => {
    const data = this.snapshot();
    if (!data || data.quickChanges === 'off') return [];
    return data.targets.filter(option => !option.note)
      .map(option => ({ value: option.target, label: option.target === 'beta' ? 'Beta' : 'Master' }));
  });
  readonly target = computed(() => this.options().find(item => item.value === this.choice()) ?? this.options()[0]);
  readonly views = computed(() => this.snapshot() ? visibleChanges(this.snapshot()!) : []);
  private readonly now = signal(Date.now());
  readonly changes = computed(() => {
    const since = this.now() - 24 * 60 * 60 * 1000;
    return this.views().filter(({ record, card }) => {
      if (!record || !['taken-back', 'refused', 'check-red'].includes(record.state)) return true;
      const at = record.states.at(-1)?.atUtc ?? card?.quick.at;
      return !!at && Date.parse(at) >= since;
    });
  });

  constructor() {
    effect(onCleanup => {
      const project = this.name();
      this.now.set(Date.now());
      this.snapshot.set(null);
      this.stale.set(false);
      this.composing.set(true);
      this.error.set('');
      this.choice.set('beta');
      this.text.set('');
      if (!project) return;
      const url = `/api/projects/${encodeURIComponent(project)}/deploy/quick-wishes`;
      const read = this.refresh.pipe(startWith(null), switchMap(() => this.http.get<WishSnapshot>(url).pipe(
        catchError(error => {
          if (error.status === 403 || error.status === 404) this.snapshot.set(null);
          this.stale.set(error.status !== 403 && error.status !== 404);
          return EMPTY;
        }),
      ))).subscribe(data => {
        this.stale.set(false);
        if (Array.isArray(data?.targets)) {
          if (!this.snapshot()) this.composing.set(!data.cards?.length && !data.changes.length);
          this.snapshot.set(data);
          if (data.targets.length || data.changes?.length) this.available.emit();
        }
      });
      const timer = setVisibleInterval(() => {
        this.now.set(Date.now());
        const needsUpdate = this.views().some(item => !item.record
          || !['tested', 'taken-back', 'refused', 'check-red'].includes(item.record.state));
        if (this.stale() || (!this.hub.connected() && this.snapshot()?.targets.length) || needsUpdate) {
          this.refresh.next();
        }
      }, 5000);
      onCleanup(() => { read.unsubscribe(); clearVisibleInterval(timer); });
    });
    effect(() => {
      this.hub.revision();
      this.hub.connected();
      untracked(() => { if (this.snapshot() || this.stale()) this.refresh.next(); });
    });
  }

  send(): void {
    const project = this.name();
    const text = this.text().trim();
    const target = this.target()?.value;
    if (!text || !project || !target || this.busy()) return;
    const body = JSON.stringify([project, target, text]);
    if (this.retry?.body !== body) this.retry = { body, id: crypto.randomUUID() };
    this.busy.set(true);
    this.error.set('');
    this.http.post<WishCard>(endpoint(project), { text, target, requestId: this.retry.id }).pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: card => {
        this.busy.set(false);
        this.retry = undefined;
        if (this.name() !== project) return;
        this.composing.set(false);
        this.text.set('');
        this.snapshot.update(data => data && ({ ...data, cards: [{ ...card, title: text }, ...data.cards.filter(item => item.key !== card.key)] }));
        this.refresh.next();
      },
      error: error => {
        this.busy.set(false);
        this.error.set(error.error?.message ?? 'Could not confirm the card. Retry the same wish.');
      },
    });
  }
}
