import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import type { DocumentStateOption, DocumentStateResult } from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';

@Component({
  selector: 'app-document-state-form',
  imports: [PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-state-form.component.html',
  styleUrl: './document-state-form.component.scss',
})
export class DocumentStateFormComponent {
  readonly projectName = input.required<string>();
  readonly id = input.required<string>();
  readonly currentState = input.required<string | null>();
  readonly options = input.required<readonly DocumentStateOption[]>();
  readonly inline = input(false);
  readonly readOnly = input(false);
  readonly busyChange = output<boolean>();
  readonly cancelled = output<void>();
  readonly saved = output<DocumentStateResult>();

  private readonly docs = inject(ProjectDocsService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly selected = signal<string | null>(null);
  readonly reason = signal('');
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);
  readonly choice = computed(() => this.selected()
    ?? (this.inline() ? this.currentState() : this.options().length === 1 ? this.options()[0].state : null));
  readonly canSave = computed(() => !this.readOnly() && !!this.reason().trim()
    && this.choice() !== this.currentState() && this.options().some(option => option.state === this.choice()));

  select(state: string): void {
    this.selected.set(state);
  }

  save(): void {
    const state = this.choice();
    if (this.saving() || !this.canSave() || !state) return;
    this.setSaving(true);
    this.error.set(null);
    this.docs.moveDocumentState(this.projectName(), this.id(), {
      state,
      reason: this.reason().trim(),
      actor: 'Operator',
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        this.setSaving(false);
        if (result.success) this.saved.emit(result);
        else this.reportError(result.error);
      },
      error: response => {
        this.setSaving(false);
        this.reportError(response?.error?.error);
      },
    });
  }

  private reportError(detail: unknown): void {
    this.error.set(typeof detail === 'string' && detail ? detail : 'The state could not be changed.');
  }

  private setSaving(saving: boolean): void {
    this.saving.set(saving);
    this.busyChange.emit(saving);
  }
}
