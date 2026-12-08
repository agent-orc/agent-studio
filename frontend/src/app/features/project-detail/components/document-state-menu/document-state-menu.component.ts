import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { documentStateCheckDetail, dossierStatusLabel } from '../../../../models/dossier-presentation';
import { formatCompactDateTime } from '../../../../services/format.util';
import { ProjectDocsService } from '../../../../services/project-docs.service';

/** How many lifecycleHistory entries the state menu shows, newest first. */
const RECENT_STATE_CHANGES = 3;

/**
 * The document facts of the viewer header (AGT-4766): the kind label, the
 * state of record with its menu, the `check` hint where the derived state
 * differs, and the owner persona. Labels, allowed states and the derived
 * state come from the backend's document lifecycle map; choosing a state asks
 * for a reason and calls the state route, which appends to lifecycleHistory.
 */
@Component({
  selector: 'app-document-state-menu',
  standalone: true,
  imports: [AppTooltipDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-state-menu.component.html',
  styleUrl: './document-state-menu.component.scss',
})
export class DocumentStateMenuComponent {
  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  readonly readOnly = input(false);
  readonly stateChanged = output<void>();

  private readonly docs = inject(ProjectDocsService);

  readonly open = signal(false);
  readonly choice = signal<string | null>(null);
  readonly reason = signal('');
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);

  readonly label = computed(() => dossierStatusLabel(this.document().workbench));
  readonly checkDetail = computed(() => documentStateCheckDetail(this.document().workbench));
  /** The states the document's kind allows, served with the document. */
  readonly options = computed(() => this.document().states ?? []);
  /** The full owner line for the tooltip, since the header row may truncate it. */
  readonly peopleDetail = computed(() => {
    const workbench = this.document().workbench;
    const contributors = workbench.contributorTitles ?? [];
    return [
      workbench.ownerTitle ? `Owner: ${workbench.ownerTitle}` : null,
      contributors.length > 0 ? `Contributors: ${contributors.join(', ')}` : null,
    ].filter(Boolean).join('\n') || null;
  });
  readonly recentHistory = computed(() => {
    const labels = new Map(this.options().map(option => [option.state, option.label]));
    return (this.document().workbench.lifecycleHistory ?? []).slice(-RECENT_STATE_CHANGES).reverse().map(entry => ({
      label: labels.get(entry.state) ?? humanize(entry.state),
      when: formatCompactDateTime(entry.editedAtUtc),
      editedAtUtc: entry.editedAtUtc,
      editedBy: entry.editedBy,
      note: entry.note ?? null,
    }));
  });

  toggle(): void {
    if (this.open()) {
      this.open.set(false);
      return;
    }
    this.choice.set(this.document().workbench.state ?? null);
    this.reason.set('');
    this.error.set(null);
    this.open.set(true);
  }

  setReason(event: Event): void {
    this.reason.set((event.target as HTMLInputElement).value);
  }

  save(): void {
    const state = this.choice();
    const reason = this.reason().trim();
    if (this.readOnly() || this.saving() || !state || !reason) return;
    this.saving.set(true);
    this.error.set(null);
    this.docs.moveDocumentState(this.projectName(), this.document().workbench.id, {
      state,
      reason,
      actor: 'Operator',
    }).subscribe({
      next: () => {
        this.saving.set(false);
        this.open.set(false);
        this.stateChanged.emit();
      },
      error: error => {
        this.saving.set(false);
        this.error.set(error?.error?.error || 'The state could not be changed.');
      },
    });
  }
}

function humanize(value: string): string {
  const words = value.replaceAll('-', ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}
