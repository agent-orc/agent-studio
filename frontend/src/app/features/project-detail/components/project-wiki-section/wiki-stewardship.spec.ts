import { describe, expect, it } from 'vitest';
import type { ProductStateValue } from '@studio/ui';
import type { WikiPageStewardship, WikiTreeNode } from '../../../../models/project-docs.model';
import {
  WIKI_FILTER_CHANGED_AFTER_RELEASE,
  WIKI_FILTER_UNSET,
  WIKI_STEWARDSHIP_FILTER_NONE,
  filterWikiTreeByStewardship,
  wikiOwnerLabel,
  wikiStewardshipOptions,
} from './wiki-stewardship';
import { collectDocumentPaths } from './wiki-tree';

const steward = (kind: WikiPageStewardship['kind'], owner: string | null, ownerTitle?: string): WikiPageStewardship => ({
  kind,
  kindSource: kind ? 'folder-rule' : null,
  owner,
  ownerTitle: ownerTitle ?? null,
  ownerSource: owner ? 'folder-rule' : null,
  contributors: [],
});

const page = (relPath: string, stewardship: WikiPageStewardship | null): WikiTreeNode => ({
  name: relPath.split('/').pop()!,
  title: relPath,
  relPath,
  type: 'md',
  children: [],
  stewardship,
});

const folder = (relPath: string, children: WikiTreeNode[]): WikiTreeNode => ({
  name: relPath.split('/').pop()!,
  title: relPath,
  relPath,
  type: 'folder',
  children,
});

const state = (value: ProductStateValue['state'], changedAfterRelease = false): ProductStateValue => ({
  state: value,
  changedAfterRelease,
  environments: [],
  plannedNotDeployed: [],
});

const roots: WikiTreeNode[] = [
  folder('operations', [
    folder('operations/setup', [
      page('operations/setup/install.md', steward('guide', 'operations-warden', 'Operations warden')),
      page('operations/setup/notes.md', steward(null, 'operations-warden', 'Operations warden')),
    ]),
  ]),
  folder('concepts', [
    page('concepts/proposals/board.md', steward('plan', 'product-manager')),
  ]),
  page('orphan.md', null),
];

const states = new Map<string, ProductStateValue>([
  ['docs/operations/setup/install.md', state('on-develop', true)],
  ['docs/operations/setup/notes.md', state('live')],
  ['docs/concepts/proposals/board.md', state('on-develop')],
]);

describe('wiki stewardship filters (AGT-4786)', () => {
  it('returns the tree unchanged without an active filter', () => {
    expect(filterWikiTreeByStewardship(roots, WIKI_STEWARDSHIP_FILTER_NONE, states)).toEqual(roots);
  });

  it('keeps pages of a kind with their folders and drops emptied folders', () => {
    const kept = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, kind: 'guide' }, states);
    expect(collectDocumentPaths(kept)).toEqual(['operations/setup/install.md']);
    expect(kept.map(node => node.relPath)).toEqual(['operations']);
  });

  it('filters unset kinds, owners and pages without an owner', () => {
    const unsetKind = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, kind: WIKI_FILTER_UNSET }, states);
    expect(collectDocumentPaths(unsetKind)).toEqual(['operations/setup/notes.md', 'orphan.md']);

    const owned = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, owner: 'product-manager' }, states);
    expect(collectDocumentPaths(owned)).toEqual(['concepts/proposals/board.md']);

    const unowned = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, owner: WIKI_FILTER_UNSET }, states);
    expect(collectDocumentPaths(unowned)).toEqual(['orphan.md']);
  });

  it('filters by product state, by "changed after release", and counts unread pages as unknown', () => {
    const onDevelop = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, state: 'on-develop' }, states);
    expect(collectDocumentPaths(onDevelop)).toEqual(['operations/setup/install.md', 'concepts/proposals/board.md']);

    const changed = filterWikiTreeByStewardship(
      roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, state: WIKI_FILTER_CHANGED_AFTER_RELEASE }, states);
    expect(collectDocumentPaths(changed)).toEqual(['operations/setup/install.md']);

    const unknown = filterWikiTreeByStewardship(roots, { ...WIKI_STEWARDSHIP_FILTER_NONE, state: 'unknown' }, states);
    expect(collectDocumentPaths(unknown)).toEqual(['orphan.md']);
  });

  it('combines kind, owner and state', () => {
    const kept = filterWikiTreeByStewardship(roots, { kind: 'guide', owner: 'operations-warden', state: 'live' }, states);
    expect(collectDocumentPaths(kept)).toEqual([]);
  });

  it('offers every kind, owner and state with page counts', () => {
    const options = wikiStewardshipOptions(roots, states);
    expect(options.kinds.map(option => [option.value, option.count])).toEqual([
      ['plan', 1], ['decision', 0], ['research', 0], ['guide', 1], ['story', 0], ['goal', 0], [WIKI_FILTER_UNSET, 2],
    ]);
    expect(options.owners.map(option => [option.label, option.count])).toEqual([
      ['Operations warden', 2], ['Product manager', 1], ['No owner', 1],
    ]);
    expect(options.states.find(option => option.value === WIKI_FILTER_CHANGED_AFTER_RELEASE)?.count).toBe(1);
    expect(options.states.find(option => option.value === 'live')?.count).toBe(1);
  });

  it('names an unknown team member by its id in words', () => {
    expect(wikiOwnerLabel(steward(null, 'release-scout'))).toBe('Release scout');
    expect(wikiOwnerLabel(steward(null, 'quality-lead', 'Quality lead'))).toBe('Quality lead');
    expect(wikiOwnerLabel(null)).toBeNull();
  });
});
