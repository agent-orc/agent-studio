import {
  ApplicationRef, ComponentRef, EnvironmentInjector, Injectable, createComponent, inject,
} from '@angular/core';
import { forkJoin } from 'rxjs';
import { DossierItemLinkComponent } from '../components/dossier-item-link/dossier-item-link';
import { DossierItemReferenceService } from './dossier-item-reference.service';
import {
  resolveDossierItems, type DossierItemIndex, type DossierItemOccurrence,
} from './dossier-item-reference.util';
import { RenderedReferenceHydrator } from './rendered-reference-hydrator';

/** Plain-text surfaces that opt in, such as a card summary: the value is the project name. */
export const DOSSIER_ITEM_SCOPE_ATTRIBUTE = 'data-dossier-item-scope';
/** Names the project of the Markdown rendered below it, such as the card detail. */
export const DOSSIER_ITEM_PROJECT_ATTRIBUTE = 'data-dossier-item-project';

const CHIP_ROOT_SELECTOR = 'cac-markdown, [data-dossier-reference-scope]';
const ROOT_SELECTOR = `${CHIP_ROOT_SELECTOR}, [${DOSSIER_ITEM_SCOPE_ATTRIBUTE}]`;
const PROJECT_SELECTOR = `[${DOSSIER_ITEM_SCOPE_ATTRIBUTE}], [data-dossier-reference-scope], [${DOSSIER_ITEM_PROJECT_ATTRIBUTE}]`;
const HOST_TAG = 'app-dossier-item-link';
const SKIP_TEXT_PARENTS = `code, pre, kbd, samp, a, button, textarea, ${HOST_TAG}, `
  + 'app-dossier-reference-chip, app-task-reference-microcard';

interface Root { element: HTMLElement; projectName: string }
interface Occurrence extends DossierItemOccurrence { node: Text }

/**
 * Turns Dossier slice and decision ids in rendered card text into links
 * (AGT-4756). It reads the same surfaces as the Dossier chip: every
 * `cac-markdown` (agent brief, prompt history, activity) and every
 * `data-dossier-reference-scope` subtree (result view, Wiki page), plus plain
 * text a surface marks with `data-dossier-item-scope="<project>"` (card
 * summary on the board and in the detail). Ids resolve per project, so a root
 * with no project in reach stays plain text, as do code spans and code blocks.
 * Dossier keys are linked only in summary scopes; elsewhere the chip owns them.
 */
@Injectable({ providedIn: 'root' })
export class DossierItemReferenceHydratorService extends RenderedReferenceHydrator {
  private readonly references = inject(DossierItemReferenceService);
  private readonly app = inject(ApplicationRef);
  private readonly injector = inject(EnvironmentInjector);
  private readonly components = new Map<HTMLElement, ComponentRef<DossierItemLinkComponent>>();

  /** Run one immediate pass. Used by tests and explicit surface refreshes. */
  refresh(): void {
    this.refreshNow();
  }

  protected override scan(): void {
    const byProject = new Map<string, HTMLElement[]>();
    const roots = this.collectRoots(ROOT_SELECTOR);
    for (const root of roots) {
      if (roots.some(other => other !== root && other.contains(root))) continue;
      const projectName = projectOf(root);
      if (!projectName || !mayNameItems(root.textContent ?? '')) continue;
      byProject.set(projectName, [...(byProject.get(projectName) ?? []), root]);
    }
    for (const [projectName, elements] of byProject) {
      this.references.index(projectName).subscribe(index => {
        if (!index || !Object.keys(index.prefixes).length && !index.dossiers.length) return;
        this.hydrate(elements.map(element => ({ element, projectName })), index);
      });
    }
  }

  private hydrate(roots: readonly Root[], index: DossierItemIndex, loadDecisions = true): void {
    const occurrences: Occurrence[] = [];
    const needs = new Set<string>();
    const decisions = this.references.loadedDecisions(index.projectName);
    for (const root of roots) {
      if (!root.element.isConnected) continue;
      const includeDossierKeys = !root.element.closest(CHIP_ROOT_SELECTOR);
      const context = root.element.textContent ?? '';
      for (const node of this.textNodes(root.element,
        node => !node.parentElement?.closest(SKIP_TEXT_PARENTS) && mayNameItems(node.textContent ?? ''))) {
        const resolution = resolveDossierItems(node.textContent ?? '', index,
          { decisions, includeDossierKeys, context });
        resolution.needsDecisions.forEach(id => needs.add(id));
        for (const occurrence of resolution.occurrences) occurrences.push({ node, ...occurrence });
      }
    }
    this.replaceText(occurrences);
    // Link successful reads once. Leave failed reads for the next document scan.
    if (!loadDecisions || !needs.size) return;
    forkJoin([...needs].map(id => this.references.decisions(index.projectName, id)))
      .subscribe(() => this.hydrate(roots, index, false));
  }

  private replaceText(occurrences: readonly Occurrence[]): void {
    const grouped = new Map<Text, Occurrence[]>();
    for (const occurrence of occurrences) {
      if (!occurrence.node.isConnected) continue;
      grouped.set(occurrence.node, [...(grouped.get(occurrence.node) ?? []), occurrence]);
    }
    for (const [node, list] of grouped) {
      const source = node.textContent || '';
      const fragment = node.ownerDocument.createDocumentFragment();
      let cursor = 0;
      for (const occurrence of list.sort((a, b) => a.start - b.start)) {
        if (occurrence.start < cursor) continue;
        fragment.append(source.slice(cursor, occurrence.start));
        fragment.append(this.createHost(occurrence, node.ownerDocument));
        cursor = occurrence.end;
      }
      fragment.append(source.slice(cursor));
      node.replaceWith(fragment);
    }
  }

  private createHost(occurrence: Occurrence, ownerDocument: Document): HTMLElement {
    if (ownerDocument !== document) {
      this.prepareFrameStyles(ownerDocument, 'dossierItemStyles', { copyStudioTheme: true });
    }
    const host = ownerDocument.createElement(HOST_TAG);
    const ref = createComponent(DossierItemLinkComponent,
      { hostElement: host, environmentInjector: this.injector });
    ref.setInput('target', occurrence.target);
    this.app.attachView(ref.hostView);
    ref.changeDetectorRef.detectChanges();
    this.components.set(host, ref);
    return host;
  }

  protected override cleanup(records: readonly MutationRecord[]): void {
    this.cleanupComponents(records, HOST_TAG, this.components, this.app);
  }
}

/** Cheap pre-check: only text with `XX-<n>`, `XX-D<n>` or `D<n>` can name an item. */
function mayNameItems(text: string): boolean {
  return /(?:[A-Z]-D?|\bD)\d/.test(text);
}

/** The project the nearest scope names; inside the Wiki frame, the frame's own scope. */
function projectOf(root: HTMLElement): string | null {
  const scope = root.closest<HTMLElement>(PROJECT_SELECTOR)
    ?? (root.ownerDocument.defaultView?.frameElement?.closest<HTMLElement>(PROJECT_SELECTOR) ?? null);
  if (!scope) return null;
  const value = scope.getAttribute(DOSSIER_ITEM_SCOPE_ATTRIBUTE)
    ?? scope.getAttribute('data-dossier-reference-scope')
    ?? scope.getAttribute(DOSSIER_ITEM_PROJECT_ATTRIBUTE);
  return value?.trim() || null;
}
