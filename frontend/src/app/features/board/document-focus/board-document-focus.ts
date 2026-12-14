import { Directive, computed, inject, input, signal } from '@angular/core';
import type { TaskDossier, TaskInfo } from '../../../models/task.model';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { resolveDossierReference } from '../../../services/dossier-reference.util';

@Directive({
  selector: '[appBoardDocumentFocus]',
  exportAs: 'boardDocumentFocus',
  host: { '(document:keydown.escape)': 'clear()' },
})
export class BoardDocumentFocusDirective {
  readonly tasks = input.required<readonly TaskInfo[]>({ alias: 'appBoardDocumentFocus' });
  private readonly catalogue = inject(DossierCatalogueService);
  private readonly selected = signal<{ project: string; path: string } | null>(null);
  readonly active = computed(() => {
    const selection = this.selected();
    if (!selection) return null;
    const key = this.documentKey(selection.project, selection.path);
    return this.tasks().some(task => this.documentKey(task.projectName, task.dossier?.path) === key)
      ? { ...selection, key } : null;
  });
  readonly reference = computed(() => {
    const active = this.active();
    return active ? resolveDossierReference(active.path, this.catalogue.index(), active.project) : null;
  });
  readonly counts = computed(() => {
    const active = this.active();
    let total = 0;
    const lanes = new Map<string, number>();
    if (active) for (const task of this.tasks()) {
      if (this.documentKey(task.projectName, task.dossier?.path) !== active.key) continue;
      lanes.set(task.state, (lanes.get(task.state) ?? 0) + 1);
      total++;
    }
    return { total, lanes };
  });

  constructor() {
    this.catalogue.ensureLoaded().subscribe();
  }

  documentKey(project: string, path?: string | null): string | null {
    if (!path?.trim()) return null;
    const reference = resolveDossierReference(path, this.catalogue.index(), project);
    const normalized = (reference?.entryPath ?? path).trim().replaceAll('\\', '/').replace(/^\.\//, '').replace(/\/+$/, '');
    return JSON.stringify([project.toLowerCase(), normalized.toLowerCase()]);
  }

  toggle(project: string, dossier: TaskDossier): void {
    const key = this.documentKey(project, dossier.path);
    if (key) this.selected.set(this.active()?.key === key ? null : { project, path: dossier.path });
  }

  clear(): void {
    this.selected.set(null);
  }
}
