import { JsonPipe, KeyValuePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { firstValueFrom, forkJoin, map, of, switchMap } from 'rxjs';
import { DecisionSummaryComponent } from '../../../decision-records/decision-summary/decision-summary.component';
import type { DecisionRecord } from '../../../decision-records/decision-record';
import { DecisionRecordsService } from '../../../../services/decision-records.service';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type {
  DocumentDecisionChange, DocumentDecisionEntry, WorkbenchOverviewItem,
} from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';

const LABELS = { open: 'Open', assumed: 'Assumed', decided: 'Decided', superseded: 'Superseded' } as const;
const TONES = { open: 'info', assumed: 'warning', decided: 'success', superseded: 'neutral' } as const;
type EditAction = 'edit' | 'decide' | 'reopen' | 'supersede';

interface DecisionEdit {
  decision: DocumentDecisionEntry;
  action: EditAction;
  options: { id: string; label: string }[];
}

@Component({
  selector: 'app-document-decisions',
  standalone: true,
  imports: [StatusIndicatorComponent, JsonPipe, KeyValuePipe, DecisionSummaryComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-decisions.component.html',
  styleUrl: './document-decisions.component.scss',
})
export class DocumentDecisionsComponent {
  readonly documents = input.required<readonly WorkbenchOverviewItem[]>();
  readonly decisionId = input<string | null>(null);
  readonly waiting = input(false);
  readonly readOnly = input(false);
  readonly changed = output<void>();
  readonly documentOpened = output<WorkbenchOverviewItem>();

  private readonly docs = inject(ProjectDocsService);
  private readonly publicDemo = inject(PublicDemoModeService);
  readonly writable = computed(() => !this.readOnly() && !this.publicDemo.readOnly());
  readonly groups = computed(() => this.documents().flatMap(document => {
    const decisions = (document.workbench.decisionEntries ?? [])
      .filter(entry => (!this.waiting() || entry.status === 'assumed')
        && (!this.decisionId() || entry.id === this.decisionId()));
    return decisions.length ? [{ document, decisions }] : [];
  }));
  private readonly decisionRecords = inject(DecisionRecordsService);
  private readonly records = toSignal(toObservable(this.groups).pipe(
    switchMap(groups => groups.length ? forkJoin(groups.map(({ document }) =>
      this.decisionRecords.forDossier(document.projectName, document.workbench.entryPath).pipe(
        map(records => ({ document, records }))),
    )).pipe(map(groupsWithRecords => {
      const byEntry = new Map<string, DecisionRecord>();
      for (const { document, records } of groupsWithRecords) {
        for (const record of records) {
          for (const place of record.places?.dossierEntries ?? []) {
            if (place.kind === 'decision' && place.path === document.workbench.entryPath)
              byEntry.set(this.key(document, place.entryId), record);
          }
        }
      }
      return byEntry;
    })) : of(new Map<string, DecisionRecord>())),
  ), { initialValue: new Map<string, DecisionRecord>() });

  recordFor(document: WorkbenchOverviewItem, entry: DocumentDecisionEntry): DecisionRecord | undefined {
    return this.records().get(this.key(document, entry.id));
  }

  readonly selection = signal<ReadonlySet<string>>(new Set());
  readonly selectable = computed(() => this.groups().flatMap(({ document, decisions }) =>
    document.workbench.decisionRevision ? decisions
      .filter(entry => entry.status === 'assumed' && Boolean(entry.assumedOption))
      .map(entry => this.key(document, entry.id)) : []));
  readonly selectedCount = computed(() => this.groups().reduce((count, group) =>
    count + this.selectedIds(group.document, group.decisions).length, 0));
  readonly busy = signal(false);
  readonly error = signal('');
  readonly editing = signal<DecisionEdit | null>(null);
  readonly labels = LABELS;
  readonly tones = TONES;

  groupKey(item: WorkbenchOverviewItem): string {
    return JSON.stringify([item.projectName, item.workbench.id]);
  }

  private key(item: WorkbenchOverviewItem, id: string): string {
    return JSON.stringify([this.groupKey(item), id]);
  }

  isSelected(item: WorkbenchOverviewItem, id: string): boolean {
    return this.selection().has(this.key(item, id));
  }

  toggle(item: WorkbenchOverviewItem, id: string, checked: boolean): void {
    this.selection.update(previous => {
      const next = new Set(previous);
      const key = this.key(item, id);
      if (checked) next.add(key);
      else next.delete(key);
      return next;
    });
  }

  private selectedIds(item: WorkbenchOverviewItem, entries: readonly DocumentDecisionEntry[]): string[] {
    return entries.filter(entry => entry.status === 'assumed' && Boolean(entry.assumedOption)
      && this.isSelected(item, entry.id)).map(entry => entry.id);
  }

  selectAll(): void {
    this.selection.set(this.selectedCount() === this.selectable().length ? new Set() : new Set(this.selectable()));
  }

  confirmSelected(): void {
    void this.save(this.groups().flatMap(({ document, decisions }) => {
      const decisionIds = this.selectedIds(document, decisions);
      return decisionIds.length ? [{ document, change: { action: 'confirm-assumed' as const, decisionIds } }] : [];
    }));
  }

  confirm(document: WorkbenchOverviewItem, decision: DocumentDecisionEntry): void {
    void this.save([{ document, change: { action: 'confirm-assumed', decisionIds: [decision.id] } }]);
  }

  beginEdit(decision: DocumentDecisionEntry, action: EditAction): void {
    const options = Object.entries(decision.options).map(([id, label]) => ({ id, label }));
    this.editing.set({ action, decision, options });
  }

  saveEdit(document: WorkbenchOverviewItem, form: HTMLFormElement): void {
    const edit = this.editing();
    if (!edit || !form.reportValidity()) return;
    const values = new FormData(form);
    const value = (name: string) => values.get(name)?.toString() ?? '';
    const change: DocumentDecisionChange = { action: edit.action, decisionId: edit.decision.id, reason: value('reason') };
    if (edit.action === 'edit') {
      for (const field of ['title', 'question', 'rationale'] as const) {
        const updated = value(field);
        if (updated !== (edit.decision[field] ?? '')) change[field] = updated;
      }
      const ids = values.getAll('option-id').map(id => id.toString().trim());
      const labels = values.getAll('option-label').map(label => label.toString().trim());
      if (new Set(ids).size !== ids.length) {
        this.error.set('Each option must have a unique id.');
        return;
      }
      const options = Object.fromEntries(ids.map((id, index) => [id, labels[index]]));
      if (JSON.stringify(options) !== JSON.stringify(edit.decision.options))
        change.options = options;
    } else if (edit.action === 'decide') {
      change.option = value('choice') || undefined;
    } else if (edit.action === 'supersede') {
      change.replacementId = value('replacement');
    }
    void this.save([{ document, change }]);
  }

  addOption(): void {
    this.editing.update(edit => edit && { ...edit, options: [...edit.options, { id: '', label: '' }] });
  }

  removeOption(index: number): void {
    this.editing.update(edit => edit && { ...edit, options: edit.options.filter((_, position) => position !== index) });
  }

  updateOption(index: number, field: 'id' | 'label', value: string): void {
    this.editing.update(edit => edit && {
      ...edit, options: edit.options.map((option, position) => position === index ? { ...option, [field]: value } : option),
    });
  }

  private async save(requests: readonly { document: WorkbenchOverviewItem; change: DocumentDecisionChange }[]): Promise<void> {
    if (!this.writable() || this.busy() || !requests.length) return;
    this.busy.set(true);
    this.error.set('');
    const failures: string[] = [];
    let saved = false;
    try {
      // Each request is atomic for its document. Keep remaining selections after a partial refusal.
      for (const { document, change } of requests) {
        try {
          await firstValueFrom(this.docs.changeDocumentDecision(document, change));
          for (const id of change.decisionIds ?? []) this.toggle(document, id, false);
          saved = true;
        } catch (failure: unknown) {
          const message = (failure as { error?: { error?: string } } | null)?.error?.error;
          failures.push(`${document.workbench.title}: ${message ?? 'Decision change could not be saved.'}`);
        }
      }
      if (saved) this.editing.set(null);
      if (failures.length) this.error.set(failures.join(' '));
      this.changed.emit();
    } finally {
      this.busy.set(false);
    }
  }
}
