import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { of } from 'rxjs';
import { DossierAnchorRequestService } from './dossier-anchor-request.service';
import { DossierItemReferenceHydratorService } from './dossier-item-reference-hydrator.service';
import { DossierItemReferenceService } from './dossier-item-reference.service';
import type { DossierDecisionReference, DossierItemIndex } from './dossier-item-reference.util';
import { DossierReferenceNavigationService } from './dossier-reference-navigation.service';
import { TaskReferenceNavigationService } from './task-reference-navigation.service';

const index: DossierItemIndex = {
  projectName: 'Agent Studio',
  prefixes: { ES: 'operator-elevated-session' },
  ambiguousPrefixes: [],
  dossiers: [{
    id: 'operator-elevated-session', key: 'AGT-W3466', title: 'Elevated operator session',
    status: 'decided', entryPath: 'docs/operator-elevated-session/index.html', prefixes: ['ES'],
    slices: [
      { id: 'ES-3', index: 2, title: 'Terminal sign-in', card: {
        key: 'AGT-4019', id: 'agt-4019', watchPath: '/ws', title: 'Terminal sign-in', state: '2-ready' } },
      { id: 'ES-4', index: 3, title: 'Proof of possession', card: null },
    ],
  }],
};
const decisions: DossierDecisionReference[] = [
  { code: 'ES-D12', prefix: 'ES', number: 12, label: 'ES-D12 · Operator-role API tokens', anchor: 'd12',
    status: 'decided', chosenOption: 'Option A', chosenBy: 'recommendation' },
];

let host: HTMLElement;
let loadedDecisions: Map<string, readonly DossierDecisionReference[]>;
const tasks = { openReference: vi.fn(() => false), openCreatedTask: vi.fn() };
const dossiers = {
  routeFor: () => '#/projects/AGENT-STUDIO/workbenches/operator-elevated-session',
  openDossier: vi.fn(),
};

function hydrate(html: string): HTMLElement {
  host.innerHTML = html;
  TestBed.inject(DossierItemReferenceHydratorService).refresh();
  return host;
}

function links(root: HTMLElement): string[] {
  return Array.from(root.querySelectorAll<HTMLAnchorElement>('[data-testid="dossier-item-link"]'))
    .map(link => `${link.textContent}>${link.dataset['target']}`);
}

beforeEach(() => {
  loadedDecisions = new Map();
  tasks.openReference.mockClear();
  tasks.openCreatedTask.mockClear();
  dossiers.openDossier.mockClear();
  TestBed.configureTestingModule({
    providers: [
      { provide: DossierItemReferenceService, useValue: {
        index: () => of(index),
        loadedDecisions: () => loadedDecisions,
        decisions: (_project: string, id: string) => {
          loadedDecisions.set(id, decisions);
          return of(decisions);
        },
      } },
      { provide: TaskReferenceNavigationService, useValue: tasks },
      { provide: DossierReferenceNavigationService, useValue: dossiers },
    ],
  });
  host = document.createElement('div');
  document.body.append(host);
});

afterEach(() => host.remove());

describe('DossierItemReferenceHydratorService', () => {
  it('links slices to their cards and decisions to their Dossier anchors in card markdown', () => {
    const root = hydrate('<div data-dossier-item-project="Agent Studio"><cac-markdown>'
      + '<p>Dependencies: ES-3, ES-4. Decisions ES-D12 option A.</p></cac-markdown></div>');

    expect(links(root)).toEqual([
      'ES-3>AGT-4019',
      'ES-4>operator-elevated-session#implementation',
      'ES-D12>operator-elevated-session#d12',
    ]);
    expect(root.querySelector('p')?.textContent).toBe('Dependencies: ES-3, ES-4. Decisions ES-D12 option A.');
    expect(root.querySelector('a[data-kind="slice"]')?.getAttribute('href')).toBe('#task:AGT-4019');
  });

  it('waits for another scan before retrying unavailable decisions', () => {
    const reads = vi.spyOn(TestBed.inject(DossierItemReferenceService), 'decisions')
      .mockReturnValueOnce(of([]));
    const root = hydrate('<p data-dossier-item-scope="Agent Studio">ES-D12</p>');
    expect(links(root)).toEqual([]);
    expect(reads).toHaveBeenCalledOnce();
    TestBed.inject(DossierItemReferenceHydratorService).refresh();
    expect(links(root)).toEqual(['ES-D12>operator-elevated-session#d12']);
  });

  it('never links inside code spans or code blocks, nor without a project', () => {
    const root = hydrate('<div data-dossier-item-project="Agent Studio"><cac-markdown>'
      + '<p><code>ES-3</code></p><pre><code>ES-D12</code></pre></cac-markdown></div>'
      + '<cac-markdown><p>ES-3 outside any project</p></cac-markdown>');

    expect(links(root)).toEqual([]);
  });

  it('links Dossier keys in a summary scope, where no chip renders', () => {
    const root = hydrate('<p data-dossier-item-scope="Agent Studio">AGT-W3466 slice ES-3</p>'
      + '<div data-dossier-item-project="Agent Studio"><cac-markdown><p>AGT-W3466</p></cac-markdown></div>');

    expect(links(root)).toEqual(['AGT-W3466>operator-elevated-session', 'ES-3>AGT-4019']);
  });

  it('opens the slice card, and asks the Dossier view for the decision anchor', () => {
    const root = hydrate('<p data-dossier-item-scope="Agent Studio">ES-3 and ES-D12</p>');
    const [slice, decision] = Array.from(root.querySelectorAll<HTMLAnchorElement>('a'));
    const outer = vi.fn();
    root.addEventListener('click', outer);

    slice.click();
    expect(tasks.openReference).toHaveBeenCalledWith('AGT-4019');
    expect(tasks.openCreatedTask).toHaveBeenCalledWith('/ws', 'agt-4019');

    decision.click();
    expect(dossiers.openDossier).toHaveBeenCalledWith(expect.objectContaining({
      id: 'operator-elevated-session', projectName: 'Agent Studio' }));
    expect(TestBed.inject(DossierAnchorRequestService).wanted('Agent Studio', 'operator-elevated-session'))
      .toBe('d12');
    expect(outer).not.toHaveBeenCalled();
  });

  it('is idempotent: a second pass does not nest or duplicate links', () => {
    const root = hydrate('<p data-dossier-item-scope="Agent Studio">ES-3</p>');
    TestBed.inject(DossierItemReferenceHydratorService).refresh();

    expect(links(root)).toEqual(['ES-3>AGT-4019']);
  });
});
