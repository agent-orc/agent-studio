import { computed, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { defer, map, type Observable } from 'rxjs';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { InstructionCatalogService, instructionsInProject } from '../../../services/instruction-catalog.service';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import type { StudioNavItemId } from '../studio-nav.model';

/** Read the inventories behind the destinations. A failed read leaves the badge absent. */
export function sidebarCounts(scope: {
  available: Signal<boolean>;
  operator: Signal<boolean>;
  project: Signal<string | null>;
  goalsProject: Signal<string | null>;
  item: Signal<StudioNavItemId>;
}) {
  const dossiers = inject(DossierCatalogueService);
  const goals = inject(ProjectGoalsService);
  const instructions = inject(InstructionCatalogService);
  effect(() => {
    if (!scope.available()) return;
    untracked(() => dossiers.ensureLoaded().subscribe());
  });
  const documents = computed(() => scope.available() ? dossiers.overview()?.items?.length : undefined);
  const goalList = inventory('goals', () => {
    const project = scope.available() ? scope.goalsProject() : null;
    return project ? goals.list(project).pipe(map(list => list.items?.length)) : undefined;
  });
  const instructionList = inventory('instructions', () => scope.operator()
    ? defer(() => instructions.catalog()).pipe(map(catalogue => catalogue.items))
    : undefined);

  return {
    documents,
    goals: goalList,
    instructions: () => {
      const items = instructionList();
      return items && instructionsInProject(items, scope.project()).length;
    },
  };

  function inventory<T>(item: StudioNavItemId, read: () => Observable<T> | undefined): Signal<T | undefined> {
    const value = signal<T | undefined>(undefined);
    const refresh = signal(0);
    let previous: StudioNavItemId | undefined;

    // Refresh after leaving a catalogue where its inventory could have changed.
    effect(() => {
      const current = scope.item();
      if (previous === item && current !== item) refresh.update(revision => revision + 1);
      previous = current;
    });
    effect(onCleanup => {
      refresh();
      const request = read();
      untracked(() => {
        value.set(undefined);
        const subscription = request?.subscribe({
          next: result => value.set(result),
          error: () => value.set(undefined),
        });
        onCleanup(() => subscription?.unsubscribe());
      });
    });
    return value.asReadonly();
  }
}
