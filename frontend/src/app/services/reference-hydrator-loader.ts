import { DestroyRef, EnvironmentInjector, inject } from '@angular/core';

const scopeAttributes = ['data-dossier-reference-scope', 'data-dossier-item-scope'];
const documentSelector = [
  'cac-markdown',
  'iframe[data-testid="project-wiki-html-frame"]',
  ...scopeAttributes.map(attribute => `[${attribute}]`),
].join(', ');

/** Start reference hydration when a document surface first enters the Studio. */
export function loadReferenceHydratorsOnFirstDocument(): void {
  const injector = inject(EnvironmentInjector);
  const destroyRef = inject(DestroyRef);
  let loading = false;
  const load = async () => {
    if (loading) return;
    loading = true;
    try {
      const [task, dossier, item, mention] = await Promise.all([
        import('./task-reference-microcard-hydrator.service'),
        import('./dossier-reference-hydrator.service'),
        import('./dossier-item-reference-hydrator.service'),
        import('./graph-mention-hydrator.service'),
      ]);
      if (destroyRef.destroyed) return;
      injector.get(task.TaskReferenceMicrocardHydratorService).start();
      injector.get(dossier.DossierReferenceHydratorService).start();
      injector.get(item.DossierItemReferenceHydratorService).start();
      injector.get(mention.GraphMentionHydratorService).start();
      observer.disconnect();
    } catch (error) {
      loading = false;
      console.warn('Could not load Studio document references.', error);
    }
  };
  const observer = new MutationObserver(records => {
    if (loading) return;
    for (const record of records) {
      if (
        (record.type === 'attributes' && (record.target as Element).matches(documentSelector)) ||
        Array.from(record.addedNodes).some(node =>
          node instanceof Element && (node.matches(documentSelector) || node.querySelector(documentSelector)),
        )
      ) {
        void load();
        return;
      }
    }
  });
  destroyRef.onDestroy(() => observer.disconnect());
  observer.observe(document.body, { childList: true, subtree: true, attributeFilter: scopeAttributes });
  if (document.querySelector(documentSelector)) void load();
}
