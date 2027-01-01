import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { serverErrorMessage } from '../../../../utils/server-error-message';
import { QuotaApiService, type ClaudeParallelLimit } from '../../services/quota-api.service';

/**
 * The shared limit of heavy Claude attempts over all hosts (AGT-5482): the value
 * in force, the attempts that hold a lease now, and the form to change it. The
 * host panel calls {@link refresh} together with its own data.
 */
@Component({
  selector: 'app-claude-parallel-limit',
  imports: [FormsModule, LoadingSurfaceComponent, PendingButtonDirective],
  templateUrl: './claude-parallel-limit.html',
  styleUrl: './claude-parallel-limit.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ClaudeParallelLimitComponent {
  private readonly quotaApi = inject(QuotaApiService);

  readonly status = signal<ClaudeParallelLimit | null>(null);
  readonly loadError = signal<string | null>(null);
  readonly saveError = signal<string | null>(null);
  readonly saving = signal(false);
  readonly value = signal<number | null>(null);
  readonly unlimited = signal(false);
  private edited = false;
  /** Drops the answer of a read that a later read or a save has overtaken. */
  private revision = 0;

  protected readonly inForce = computed(() => {
    const limit = this.status()?.limit;
    return limit === null ? 'No shared limit' : `${limit}`;
  });

  constructor() { this.refresh(); }

  refresh() {
    const revision = ++this.revision;
    this.quotaApi.getClaudeParallelLimit().subscribe({
      next: status => {
        if (revision !== this.revision) return;
        this.loadError.set(null);
        this.show(status);
      },
      error: err => {
        if (revision !== this.revision) return;
        this.loadError.set(serverErrorMessage(err, 'Failed to load the shared Claude limit.'));
      },
    });
  }

  editValue(value: number | null) {
    this.edited = true;
    this.value.set(value);
  }

  editUnlimited(unlimited: boolean) {
    this.edited = true;
    this.unlimited.set(unlimited);
  }

  save() {
    const status = this.status();
    if (!status || this.saving()) return;
    const limit = this.unlimited() ? null : this.value();
    if (limit === null && !this.unlimited()) {
      this.saveError.set(`Enter a whole number from ${status.minLimit} to ${status.maxLimit}, or select "No shared limit".`);
      return;
    }
    this.saving.set(true);
    this.saveError.set(null);
    this.revision++;
    this.quotaApi.setClaudeParallelLimit(limit).subscribe({
      next: updated => {
        this.revision++;
        this.edited = false;
        this.saving.set(false);
        this.show(updated);
      },
      error: err => {
        this.saving.set(false);
        this.saveError.set(serverErrorMessage(err, 'Failed to save the shared Claude limit.'));
      },
    });
  }

  /** A background read updates the facts and leaves an unsaved edit alone. */
  private show(status: ClaudeParallelLimit) {
    this.status.set(status);
    if (this.edited) return;
    this.value.set(status.limit ?? status.defaultLimit);
    this.unlimited.set(status.limit === null);
  }
}
