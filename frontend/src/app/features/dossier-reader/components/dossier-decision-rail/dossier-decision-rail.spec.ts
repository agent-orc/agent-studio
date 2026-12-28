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

async function mount(states: DecisionState[], locked = false, readonly = false) {
  await TestBed.configureTestingModule({
    imports: [DossierDecisionRailComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(DossierDecisionRailComponent);
  fixture.componentRef.setInput('states', states);
  fixture.componentRef.setInput('locked', locked);
  fixture.componentRef.setInput('readonly', readonly);
  const events = { addNote: [] as unknown[], mark: [] as unknown[], confirm: [] as string[][], reveal: [] as string[] };
  fixture.componentInstance.addNote.subscribe(value => events.addNote.push(value));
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
    expect(rows[1].querySelector('[data-testid="dossier-rail-confirm"]')).toBeNull();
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

  it('confirms marked answers only; a question without a marked option stays open', async () => {
    const three = { ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [], decisionEntries: [
      ...DOCUMENT.workbench.decisionEntries!,
      { id: 'ER-D3', title: 'Reader', question: 'Who?', options: { A: 'Ada', B: 'Ben' }, recommended: null, status: 'open' }] } } as unknown as WorkbenchDocument;
    const states = decisionStates(three, [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null },
      { decisionId: 'ER-D3', kind: 'single', selectedOptionIds: ['B'], comment: null },
    ]);
    const { host, events } = await mount(states);
    const button = host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement;
    expect(text(button)).toBe('Confirm 2 answers');
    button.click();
    expect(events.confirm).toEqual([['window', 'ER-D3']]);

    TestBed.resetTestingModule();
    const locked = await mount(states, true);
    expect((locked.host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement).disabled).toBe(true);
    expect(locked.host.querySelector<HTMLFieldSetElement>('fieldset')!.disabled).toBe(true);
  });

  it('shows open questions first and a confirmed one as question, choice and comment', async () => {
    const { host, fixture } = await mount(decisionStates(recorded('Proof is cheap.')));
    const rows = [...host.querySelectorAll('[data-testid="dossier-rail-item"]')];

    expect(rows.map(row => row.getAttribute('data-question-id'))).toEqual(['ER-D2', 'window']);
    expect(text(rows[0].querySelector('.rail__jump'))).toBe('2. Deletion proof');
    expect(text(rows[1].querySelector('[data-testid="dossier-rail-choice"]'))).toBe('7 days');
    expect(text(rows[1].querySelector('.rail__byline'))).toBe('Ada Owner, 27 Dec 2026, 09:15 UTC');
    expect(text(rows[1].querySelector('.rail__text'))).toBe('Proof is cheap.');
    expect(rows[1].querySelector('input, textarea')).toBeNull();

    // The options stay in reach, so an answer can still change.
    rows[1].querySelector<HTMLButtonElement>('[data-testid="dossier-rail-options-toggle"]')!.click();
    fixture.detectChanges();
    expect(rows[1].querySelectorAll('input')).toHaveLength(2);
  });

  it('adds a paragraph to a confirmed answer and closes the field once it is recorded', async () => {
    const { host, fixture, events } = await mount(decisionStates(recorded('First.')));
    document.body.append(host);
    const row = () => host.querySelector('[data-question-id="window"]')!;
    row().querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add"]')!.click();
    await fixture.whenStable();
    const field = row().querySelector<HTMLTextAreaElement>('[data-testid="dossier-rail-add-text"]')!;
    expect(document.activeElement).toBe(field);
    const save = () => row().querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add-save"]')!;
    expect(save().disabled).toBe(true);
    field.value = ' Second. ';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    save().click();
    expect(events.addNote).toEqual([{ questionId: 'window', note: 'Second.' }]);

    // A refused write leaves the text in the field.
    fixture.componentRef.setInput('states', decisionStates(recorded('First.')));
    await fixture.whenStable();
    expect(row().querySelector<HTMLTextAreaElement>('[data-testid="dossier-rail-add-text"]')!.value).toBe(' Second. ');
    fixture.componentRef.setInput('states', decisionStates(recorded('First.\n\nBen, 28 Dec 2026, 10:00 UTC:\nSecond.')));
    await fixture.whenStable();
    expect(row().querySelector('[data-testid="dossier-rail-add-text"]')).toBeNull();
    expect(text(row().querySelector('.rail__text'))).toBe('First. Ben, 28 Dec 2026, 10:00 UTC: Second.');
  });

  it('shows question, options and answers without controls to a person who may not decide', async () => {
    const { host } = await mount(decisionStates(recorded('First.')), false, true);

    expect(host.querySelector('button, input, textarea, select')).toBeNull();
    const answered = host.querySelector('[data-question-id="window"]')!;
    expect([...answered.querySelectorAll('[data-testid="dossier-rail-option"]')].map(text)).toEqual(['7 days Answer', '30 days Recommended']);
    expect(text(answered.querySelector('.rail__text'))).toBe('First.');
    const open = host.querySelector('[data-question-id="ER-D2"]')!;
    expect(text(open)).toContain('Proof?');
    expect(open.querySelector('[data-testid="dossier-rail-answer"]')).toBeNull();
  });
});

/** The Dossier with the window answered with 7 days and this comment. */
function recorded(comment: string): WorkbenchDocument {
  return { ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [{ decisionId: 'window', kind: 'single',
    selectedOptionIds: ['window-7'], comment, commentBy: 'Ada Owner', commentAt: '2026-12-27T09:15:00Z' }] } } as WorkbenchDocument;
}
