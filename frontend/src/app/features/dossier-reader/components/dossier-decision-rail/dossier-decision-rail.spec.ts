import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { decisionStates, type DecisionState } from '../../models/decision-state.model';
import { DossierDecisionRailComponent } from './dossier-decision-rail';

const DOCUMENT = {
  workbench: {
    id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat: 'html',
    decisionEntries: [
      { id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window?',
        options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30',
        recommendation: '30 days covers a month.', status: 'open' },
      { id: 'ER-D2', title: 'Deletion proof', question: 'Proof?', options: { A: 'Receipt', B: 'None' }, recommended: 'A', status: 'open' },
    ],
    recordedResponses: [{ decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['A'], comment: null }],
  },
  html: `<section data-decision-id="window" data-decision-kind="single"><h3>Which window?</h3>
    <label data-option-id="window-7"><input type="radio">7 days</label>
    <label data-option-id="window-30"><input type="radio" checked>30 days</label></section>`,
} as unknown as WorkbenchDocument;

async function mount(states: DecisionState[], locked = false) {
  await TestBed.configureTestingModule({
    imports: [DossierDecisionRailComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(DossierDecisionRailComponent);
  fixture.componentRef.setInput('states', states);
  fixture.componentRef.setInput('locked', locked);
  const events = { mark: [] as unknown[], confirm: [] as string[][], reveal: [] as string[] };
  fixture.componentInstance.mark.subscribe(value => events.mark.push(value));
  fixture.componentInstance.confirm.subscribe(value => events.confirm.push(value));
  fixture.componentInstance.reveal.subscribe(value => events.reveal.push(value));
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, events };
}

const text = (element: Element | null | undefined) => element?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('DossierDecisionRailComponent', () => {
  it('shows the confirmed count and keeps a recommendation open until it is confirmed', async () => {
    const { host } = await mount(decisionStates(DOCUMENT));
    const rows = host.querySelectorAll('[data-testid="dossier-rail-item"]');

    expect(text(host.querySelector('[data-testid="dossier-rail-progress"]'))).toContain('1 of 2 confirmed');
    expect(rows[0].getAttribute('data-status')).toBe('open');
    expect(text(rows[0].querySelector('[data-testid="dossier-rail-status"]'))).toContain('Open, recommended');
    expect(text(rows[0].querySelector('[data-testid="dossier-rail-provenance"]'))).toBe('Recommendation');
    expect(rows[0].querySelector<HTMLInputElement>('[data-option-id="window-30"] input')!.checked).toBe(true);
    expect(rows[1].getAttribute('data-status')).toBe('confirmed');
    expect((rows[1].querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('marks a pick, confirms one question and jumps to the report', async () => {
    const { host, events } = await mount(decisionStates(DOCUMENT));
    const row = host.querySelector('[data-question-id="window"]')!;

    const seven = row.querySelector<HTMLInputElement>('[data-option-id="window-7"] input')!;
    seven.checked = true;
    seven.dispatchEvent(new Event('change'));
    (row.querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).click();
    (row.querySelector('[data-testid="dossier-rail-jump"]') as HTMLButtonElement).click();

    expect(events.mark).toEqual([{ questionId: 'window', optionIds: ['window-7'] }]);
    expect(events.confirm).toEqual([['window']]);
    expect(events.reveal).toEqual(['window']);
  });

  it('shows a marked own choice with the confirmed choice it replaces', async () => {
    const states = decisionStates(DOCUMENT, [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null },
      { decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['B'], comment: null },
    ]);
    const { host } = await mount(states);
    const row = host.querySelector('[data-question-id="ER-D2"]')!;

    expect(row.getAttribute('data-status')).toBe('marked');
    expect(text(row.querySelector('[data-testid="dossier-rail-provenance"]'))).toBe('Own choice · confirmed was A. Receipt');
  });

  it('names the cards an option starts before the person confirms it', async () => {
    const [entry, second] = DOCUMENT.workbench.decisionEntries!;
    const { host } = await mount(decisionStates({ ...DOCUMENT, workbench: { ...DOCUMENT.workbench, decisionEntries: [
      { ...entry, optionCards: { 'window-30': [{ key: 'AGT-12', title: 'Keep 30 days', lane: '0-backlog' }, { key: 'AGT-99' }] } },
      { ...second, optionCards: { B: [{ key: 'AGT-13', title: 'Skip the receipt', lane: '3-progress' }] } },
    ] } } as WorkbenchDocument));
    const starts = [...host.querySelectorAll('[data-testid="dossier-rail-starts"]')];

    expect(starts.map(text)).toEqual([
      'Starts: AGT-12 Keep 30 days · Backlog AGT-99 No such card', 'Starts: AGT-13 Skip the receipt · In Progress']);
    const option = host.querySelector('[data-testid="dossier-rail-option"][data-option-id="window-30"] input')!;
    expect(option.getAttribute('aria-describedby')).toBe(starts[0].id);
    expect(host.querySelector('[data-option-id="window-7"] input')!.hasAttribute('aria-describedby')).toBe(false);
  });

  it('offers Confirm remaining for every unconfirmed question and takes nothing while locked', async () => {
    const open = decisionStates({ ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [] } } as WorkbenchDocument);
    const { host, events } = await mount(open);
    (host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement).click();
    expect(events.confirm).toEqual([['window', 'ER-D2']]);

    TestBed.resetTestingModule();
    const locked = await mount(open, true);
    expect((locked.host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement).disabled).toBe(true);
    expect(locked.host.querySelector<HTMLFieldSetElement>('fieldset')!.disabled).toBe(true);
  });
});
