import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { documentStateCheckDetail, dossierStatusLabel } from '../../../../models/dossier-presentation';
import { formatCompactDateTime } from '../../../../services/format.util';
import { DocumentStateFormComponent } from '../document-state-form/document-state-form.component';

/** How many lifecycleHistory entries the state menu shows, newest first. */
const RECENT_STATE_CHANGES = 3;

/**
 * The document facts of the viewer header (AGT-4766): the kind label, the
 * state of record with its menu, the `check` hint where the derived state
 * differs, and the owner team member. Labels, allowed states and the derived
 * state come from the backend's document lifecycle map; choosing a state asks
 * for a reason and calls the state route, which appends to lifecycleHistory.
 */
@Component({
  selector: 'app-document-state-menu',
  standalone: true,
  imports: [AppTooltipDirective, StatusIndicatorComponent, DocumentStateFormComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-state-menu.component.html',
  styleUrl: './document-state-menu.component.scss',
})
export class DocumentStateMenuComponent {
  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  readonly readOnly = input(false);
  readonly stateChanged = output<void>();

  readonly open = signal(false);
  readonly saving = signal(false);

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
    if (!this.saving()) this.open.update(value => !value);
  }
  close(): void {
    if (!this.saving()) this.open.set(false);
  }
  onSaved(): void {
    this.open.set(false);
    this.stateChanged.emit();
  }
}

function humanize(value: string): string {
  const words = value.replaceAll('-', ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}
