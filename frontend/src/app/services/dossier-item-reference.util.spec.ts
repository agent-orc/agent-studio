import { describe, expect, it } from 'vitest';
import {
  resolveDossierItems, type DossierDecisionReference, type DossierItemIndex, type DossierItemTarget,
} from './dossier-item-reference.util';

const decisions: DossierDecisionReference[] = [
  { code: 'ES-D12', prefix: 'ES', number: 12, label: 'ES-D12 · Operator-role API tokens', anchor: 'd12',
    status: 'decided', chosenOption: 'Option A', chosenBy: 'recommendation' },
  { code: 'ES-D13', prefix: 'ES', number: 13, label: 'ES-D13 · Direct edits', anchor: 'd13',
    status: 'superseded', chosenOption: 'Option A', chosenBy: 'recommendation' },
  { code: 'D7', prefix: null, number: 7, label: 'D7 · Unprefixed', anchor: 'd7',
    status: 'open', chosenOption: null, chosenBy: null },
];

const index: DossierItemIndex = {
  projectName: 'Agent Studio',
  prefixes: { ES: 'operator-elevated-session' },
  ambiguousPrefixes: ['SM'],
  dossiers: [
    {
      id: 'operator-elevated-session', key: 'AGT-W3466', title: 'Elevated operator session',
      status: 'decided', entryPath: 'docs/operator-elevated-session/index.html', prefixes: ['ES'],
      slices: [
        { id: 'ES-3', index: 2, title: 'Terminal sign-in', card: {
          key: 'AGT-4019', id: 'agt-4019', watchPath: '/ws', title: 'Terminal sign-in', state: '2-ready' } },
        { id: 'ES-4', index: 3, title: 'Proof of possession', card: null },
      ],
    },
    {
      id: 'security-model', key: 'AGT-W100', title: 'Security model', status: 'decided',
      entryPath: 'docs/security-model/index.html', prefixes: ['SM'], slices: [],
    },
    {
      id: 'security-model-2', key: 'AGT-W101', title: 'Security model 2', status: 'decided',
      entryPath: 'docs/security-model-2/index.html', prefixes: ['SM'], slices: [],
    },
  ],
};

const loaded = new Map([['operator-elevated-session', decisions]]);

function describeTarget(target: DossierItemTarget): string {
  if (target.kind === 'slice') return `slice ${target.slice.id} ${target.slice.card?.key ?? 'no-card'}`;
  if (target.kind === 'decision') return `decision ${target.decision.code} #${target.decision.anchor}`;
  return `dossier ${target.dossier.key}`;
}

function resolve(text: string, options: Partial<Parameters<typeof resolveDossierItems>[2]> = {}) {
  const resolution = resolveDossierItems(text, index, { decisions: loaded, ...options });
  return resolution.occurrences.map(item => `${text.slice(item.start, item.end)}=${describeTarget(item.target)}`);
}

describe('resolveDossierItems', () => {
  it('resolves the slice and decision ids of AGT-4019 to cards and decision anchors', () => {
    expect(resolve('Dependencies: ES-3, ES-4. Decisions ES-D12 option A and ES-D13 option A.')).toEqual([
      'ES-3=slice ES-3 AGT-4019',
      'ES-4=slice ES-4 no-card',
      'ES-D12=decision ES-D12 #d12',
      'ES-D13=decision ES-D13 #d13',
    ]);
  });

  it('links a Dossier key only where asked', () => {
    expect(resolve('See AGT-W3466.')).toEqual([]);
    expect(resolve('See AGT-W3466.', { includeDossierKeys: true })).toEqual(['AGT-W3466=dossier AGT-W3466']);
  });

  it('keeps unknown and ambiguous prefixes, undeclared slices and card keys as text', () => {
    expect(resolve('XX-3, SM-4, SM-D2, ES-99, ES-D99 and AGT-4019')).toEqual([]);
  });

  it('links a bare decision only inside text that names exactly one Dossier', () => {
    expect(resolve('Decision D7 option A.')).toEqual([]);
    expect(resolve('Decision D7 option A.', { context: 'Dossier AGT-W3466. Decision D7 option A.' }))
      .toEqual(['D7=decision D7 #d7']);
    expect(resolve('D7 in docs/operator-elevated-session/index.html')).toEqual(['D7=decision D7 #d7']);
    expect(resolve('D7', { context: 'AGT-W3466 and AGT-W100 D7' })).toEqual([]);
  });

  it('leaves ids inside paths and URLs alone', () => {
    expect(resolve('docs/ES-3/index.html and https://example.test/?id=ES-D12')).toEqual([]);
  });

  it('asks for the decisions of a Dossier it has not loaded and links nothing yet', () => {
    const resolution = resolveDossierItems('ES-D12', index, { decisions: new Map() });

    expect(resolution.occurrences).toEqual([]);
    expect([...resolution.needsDecisions]).toEqual(['operator-elevated-session']);
  });
});
