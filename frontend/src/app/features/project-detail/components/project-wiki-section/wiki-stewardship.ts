import type { ProductStateValue } from '@studio/ui';
import type {
  WikiDocumentKind,
  WikiPageStewardship,
  WikiStewardshipSource,
  WikiTreeNode,
} from '../../../../models/project-docs.model';

/**
 * Kind, owner and product state of Wiki pages (AGT-4786, Owner decision E16):
 * labels, the tree filter and the filter counts. Pure functions; the section
 * and the folder view share them.
 */

export const WIKI_DOCUMENT_KINDS: readonly WikiDocumentKind[] = ['plan', 'decision', 'research', 'guide', 'story', 'goal'];

export const WIKI_KIND_LABELS: Readonly<Record<WikiDocumentKind, string>> = {
  plan: 'Plan',
  decision: 'Decision',
  research: 'Research',
  guide: 'Guide',
  story: 'Story',
  goal: 'Goal',
};

/** Filter value for pages without a kind or owner. */
export const WIKI_FILTER_UNSET = '__unset__';
/** Product state filter value for pages whose text is ahead of the latest release. */
export const WIKI_FILTER_CHANGED_AFTER_RELEASE = 'changed-after-release';

export type WikiProductStateFilter =
  | 'all'
  | typeof WIKI_FILTER_CHANGED_AFTER_RELEASE
  | ProductStateValue['state'];

export interface WikiStewardshipFilter {
  /** 'all', a kind, or {@link WIKI_FILTER_UNSET}. */
  kind: string;
  /** 'all', a teamMember id, or {@link WIKI_FILTER_UNSET}. */
  owner: string;
  state: WikiProductStateFilter;
}

export const WIKI_STEWARDSHIP_FILTER_NONE: WikiStewardshipFilter = { kind: 'all', owner: 'all', state: 'all' };

export const WIKI_PRODUCT_STATE_FILTERS: readonly { value: WikiProductStateFilter; label: string }[] = [
  { value: 'live', label: 'Live' },
  { value: 'released', label: 'Released' },
  { value: 'on-develop', label: 'On develop' },
  { value: WIKI_FILTER_CHANGED_AFTER_RELEASE, label: 'Changed on develop, not released' },
  { value: 'unknown', label: 'Unknown' },
];

/** Product state lookup key: the repository path of a docs-relative page path. */
export function wikiRepoPath(relPath: string): string {
  return `docs/${relPath}`;
}

export function wikiKindLabel(kind: string | null | undefined): string | null {
  return kind && kind in WIKI_KIND_LABELS ? WIKI_KIND_LABELS[kind as WikiDocumentKind] : null;
}

/** The owner's team member title; a team member the Studio does not know shows its id in words. */
export function wikiOwnerLabel(stewardship: WikiPageStewardship | null | undefined): string | null {
  const owner = stewardship?.owner;
  if (!owner) return null;
  if (stewardship?.ownerTitle) return stewardship.ownerTitle;
  const words = owner.replace(/[-_]+/g, ' ').trim();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

export function wikiSourceHint(source: WikiStewardshipSource | null | undefined): string {
  switch (source) {
    case 'sidecar': return 'set on the page';
    case 'dossier': return 'from the document';
    case 'folder-rule': return 'from the folder rule';
    case 'default': return 'Wiki default';
    default: return '';
  }
}

export function wikiFilterActive(filter: WikiStewardshipFilter): boolean {
  return filter.kind !== 'all' || filter.owner !== 'all' || filter.state !== 'all';
}

function matchesState(value: ProductStateValue | undefined, state: WikiProductStateFilter): boolean {
  if (state === 'all') return true;
  if (state === WIKI_FILTER_CHANGED_AFTER_RELEASE) return value?.changedAfterRelease === true;
  // A page whose state is not loaded yet counts as unknown.
  return (value?.state ?? 'unknown') === state;
}

export function wikiPageMatches(
  node: WikiTreeNode,
  filter: WikiStewardshipFilter,
  states: ReadonlyMap<string, ProductStateValue>,
): boolean {
  const stewardship = node.stewardship;
  const kind = stewardship?.kind ?? WIKI_FILTER_UNSET;
  const owner = stewardship?.owner ?? WIKI_FILTER_UNSET;
  return (filter.kind === 'all' || filter.kind === kind)
    && (filter.owner === 'all' || filter.owner === owner)
    && (filter.state === 'all' || (!!node.relPath && matchesState(states.get(wikiRepoPath(node.relPath)), filter.state)));
}

/** Keeps the pages that match every filter and the folders that still hold one. */
export function filterWikiTreeByStewardship(
  roots: readonly WikiTreeNode[],
  filter: WikiStewardshipFilter,
  states: ReadonlyMap<string, ProductStateValue>,
): WikiTreeNode[] {
  if (!wikiFilterActive(filter)) return [...roots];
  const keep = (node: WikiTreeNode): WikiTreeNode | null => {
    if (node.type !== 'folder') return wikiPageMatches(node, filter, states) ? node : null;
    const children = node.children.map(keep).filter((child): child is WikiTreeNode => child !== null);
    return children.length ? { ...node, children } : null;
  };
  return roots.map(keep).filter((node): node is WikiTreeNode => node !== null);
}

export interface WikiFilterOption {
  value: string;
  label: string;
  count: number;
}

export interface WikiStewardshipOptions {
  kinds: WikiFilterOption[];
  owners: WikiFilterOption[];
  states: WikiFilterOption[];
}

/** Every page of the tree, depth first. */
export function wikiPages(roots: readonly WikiTreeNode[]): WikiTreeNode[] {
  const out: WikiTreeNode[] = [];
  const walk = (nodes: readonly WikiTreeNode[]): void => {
    for (const node of nodes) {
      if (node.type === 'folder') walk(node.children);
      else out.push(node);
    }
  };
  walk(roots);
  return out;
}

/** Filter options with page counts: each kind and "Unset", each owner and "No owner", each product state. */
export function wikiStewardshipOptions(
  roots: readonly WikiTreeNode[],
  states: ReadonlyMap<string, ProductStateValue>,
): WikiStewardshipOptions {
  const pages = wikiPages(roots);
  const count = (predicate: (node: WikiTreeNode) => boolean) => pages.filter(predicate).length;

  const kinds: WikiFilterOption[] = WIKI_DOCUMENT_KINDS.map(kind => ({
    value: kind,
    label: WIKI_KIND_LABELS[kind],
    count: count(node => node.stewardship?.kind === kind),
  }));
  kinds.push({ value: WIKI_FILTER_UNSET, label: 'Unset', count: count(node => !node.stewardship?.kind) });

  const ownerTitles = new Map<string, string>();
  for (const page of pages) {
    const owner = page.stewardship?.owner;
    if (owner && !ownerTitles.has(owner)) ownerTitles.set(owner, wikiOwnerLabel(page.stewardship) ?? owner);
  }
  const owners: WikiFilterOption[] = [...ownerTitles]
    .map(([value, label]) => ({ value, label, count: count(node => node.stewardship?.owner === value) }))
    .sort((a, b) => a.label.localeCompare(b.label));
  const unowned = count(node => !node.stewardship?.owner);
  if (unowned) owners.push({ value: WIKI_FILTER_UNSET, label: 'No owner', count: unowned });

  const stateOptions = WIKI_PRODUCT_STATE_FILTERS.map(option => ({
    value: option.value,
    label: option.label,
    count: count(node => !!node.relPath && matchesState(states.get(wikiRepoPath(node.relPath)), option.value)),
  }));
  return { kinds, owners, states: stateOptions };
}
