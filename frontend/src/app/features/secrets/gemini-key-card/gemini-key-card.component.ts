import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { InlineConfirmComponent } from '../../../components/inline-confirm/inline-confirm.component';
import { GeminiKeyService, type GeminiKeyResult } from '../gemini-key.service';

const RESULTS: Readonly<Record<GeminiKeyResult, { tone: StatusTone; label: string }>> = {
  ok: { tone: 'success', label: 'The key works.' },
  refused: { tone: 'danger', label: 'Google refused the key. Replace it with a valid one.' },
  quota: { tone: 'warning', label: 'The quota of the key is used up. Try again later.' },
  unreachable: { tone: 'warning', label: 'Google did not answer. Try again later.' },
};

/**
 * Settings > Google Gemini: the Owner stores, tests, replaces and removes the
 * one key every speech function uses. The key is write-only: the field clears
 * after saving and no answer holds it.
 */
@Component({
  selector: 'app-gemini-key-card',
  standalone: true,
  imports: [DatePipe, InlineConfirmComponent, PendingButtonDirective, SettingGroupComponent, SettingRowComponent, StatusIndicatorComponent],
  templateUrl: './gemini-key-card.component.html',
  styleUrl: './gemini-key-card.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GeminiKeyCardComponent {
  protected readonly key = inject(GeminiKeyService);
  protected readonly value = signal('');
  protected readonly replacing = signal(false);
  protected readonly confirmingRemove = signal(false);
  protected readonly busy = signal<'save' | 'test' | 'remove' | null>(null);
  protected readonly result = signal<{ tone: StatusTone; label: string } | null>(null);

  private readonly injector = inject(Injector);
  private readonly field = viewChild<ElementRef<HTMLElement>>('field');
  private readonly replaceButton = viewChild<ElementRef<HTMLElement>>('replaceButton');

  protected readonly formOpen = computed(() => this.key.isOwner()
    && (this.key.state() === 'missing' || (this.key.state() === 'stored' && this.replacing())));
  protected readonly status = computed<{ tone: StatusTone; label: string }>(() => {
    switch (this.key.state()) {
      case 'stored': return { tone: 'success', label: 'Stored' };
      case 'missing': return { tone: 'neutral', label: 'Not stored' };
      case 'unreadable': return { tone: 'danger', label: 'Cannot be read' };
      default: return this.key.unavailable() ? { tone: 'danger', label: 'Not available' } : { tone: 'running', label: 'Loading' };
    }
  });
  /** Who stored the version in use, and when. */
  protected readonly stored = computed(() => {
    const record = this.key.record();
    if (!record) return null;
    const version = record.versions.find(item => item.version === record.currentVersion);
    return {
      at: version?.createdAt ?? record.updatedAt,
      by: (version?.createdBy ?? record.updatedBy).replace(/^(human|service-account):/, ''),
      lastUsedAt: record.lastUsedAt,
    };
  });

  constructor() {
    this.key.load();
  }

  protected save(): void {
    const value = this.value().trim();
    if (!value || this.busy()) return;
    this.begin('save');
    this.key.save(value).subscribe({
      next: () => {
        this.closeForm();
        this.busy.set(null);
      },
      error: () => this.busy.set(null),
    });
  }

  protected closeForm(): void {
    this.value.set('');
    this.replacing.set(false);
    this.focus(this.replaceButton);
  }

  protected startReplace(): void {
    this.result.set(null);
    this.replacing.set(true);
    this.focus(this.field);
  }

  protected test(): void {
    if (this.busy()) return;
    this.begin('test');
    this.key.test().subscribe({
      next: ({ result }) => this.finishTest(RESULTS[result] ?? RESULTS.unreachable),
      error: (error: unknown) => {
        const message = error instanceof HttpErrorResponse ? (error.error as { message?: unknown } | null)?.message : null;
        this.finishTest({ tone: 'danger', label: typeof message === 'string' ? message : 'Studio could not test the key.' });
      },
    });
  }

  protected remove(): void {
    if (this.busy()) return;
    this.begin('remove');
    this.key.remove().subscribe({
      next: () => {
        this.busy.set(null);
        this.focus(this.field);
      },
      error: () => this.busy.set(null),
    });
  }

  /** The pressed button leaves the page, so the keyboard goes on at the control that follows. */
  private focus(target: () => ElementRef<HTMLElement> | undefined): void {
    afterNextRender(() => target()?.nativeElement.focus(), { injector: this.injector });
  }

  private begin(action: 'save' | 'test' | 'remove'): void {
    this.result.set(null);
    this.busy.set(action);
  }

  private finishTest(result: { tone: StatusTone; label: string }): void {
    this.result.set(result);
    this.busy.set(null);
    // The test is a use of the key, and it finds out when the key is gone.
    this.key.load();
  }
}
