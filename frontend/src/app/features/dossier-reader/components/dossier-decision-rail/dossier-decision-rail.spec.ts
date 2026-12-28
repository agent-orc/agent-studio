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

const ANSWERED = { ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [
  { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'Short is enough.',
    commentEntries: [{ text: 'Short is enough.', by: 'Ada Owner', at: '2027-01-19T08:00:00Z' }] },
] } } as WorkbenchDocument;

async function mount(states: DecisionState[], locked = false, canDecide = true) {
  await TestBed.configureTestingModule({
    imports: [DossierDecisionRailComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(DossierDecisionRailComponent);
  fixture.componentRef.setInput('states', states);
  fixture.componentRef.setInput('locked', locked);
  fixture.componentRef.setInput('canDecide', canDecide);
  const events = { mark: [] as unknown[], confirm: [] as string[][], reveal: [] as string[], add: [] as unknown[] };
  fixture.componentInstance.mark.subscribe(value => events.mark.push(value));
  fixture.componentInstance.confirm.subscribe(value => events.confirm.push(value));
  fixture.componentInstance.addComment.subscribe(value => events.add.push(value));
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

  it('names the cards an option starts before the person confirms it', async () => {
    const [entry, second] = DOCUMENT.workbench.decisionEntries!;
    const { host } = await mount(decisionStates({ ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [], decisionEntries: [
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

  it('confirms marked answers together and leaves a question without a marked option open', async () => {
    const open = { ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [], decisionEntries: [
      ...DOCUMENT.workbench.decisionEntries!,
      { id: 'ER-D3', title: 'Owner of the export', question: 'Who?', options: { A: 'Ops', B: 'Support' }, recommended: 'A', status: 'open' },
    ] } } as WorkbenchDocument;
    const states = decisionStates(open, [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null },
      { decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['A'], comment: null },
    ], ['window', 'ER-D2']);
    const { host, events } = await mount(states);
    const all = host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement;
    expect(text(all)).toBe('Confirm 2 answers');
    all.click();
    expect(events.confirm).toEqual([['window', 'ER-D2']]);
    expect(host.querySelector('[data-question-id="ER-D3"]')!.getAttribute('data-status')).toBe('open');

    TestBed.resetTestingModule();
    const locked = await mount(states, true);
    expect((locked.host.querySelector('[data-testid="dossier-rail-confirm-all"]') as HTMLButtonElement).disabled).toBe(true);
    expect(locked.host.querySelector<HTMLFieldSetElement>('fieldset')!.disabled).toBe(true);
  });

  it('offers nothing to confirm together while only recommendations are shown', async () => {
    const { host } = await mount(decisionStates({ ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [] } } as WorkbenchDocument));
    expect(host.querySelector('[data-testid="dossier-rail-confirm-all"]')).toBeNull();
  });

  it('lists open questions first and collapses a confirmed one to question, choice and comment', async () => {
    const { fixture, host, events } = await mount(decisionStates(ANSWERED));
    const rows = Array.from(host.querySelectorAll<HTMLElement>('[data-testid="dossier-rail-item"]'));
    expect(rows.map(row => [row.dataset['questionId'], row.dataset['status']])).toEqual([['ER-D2', 'open'], ['window', 'confirmed']]);
    const row = rows[1];
    expect(text(row.querySelector('[data-testid="dossier-rail-jump"]'))).toBe('1. Retention window');
    expect(text(row.querySelector('[data-testid="dossier-rail-choice"]'))).toBe('7 days');
    expect(row.querySelector('fieldset')).toBeNull();
    const comment = row.querySelector('[data-testid="dossier-rail-comment"]')!;
    expect(text(comment)).toContain('Short is enough.');
    expect(text(comment)).toContain('Ada Owner');
    expect(text(comment.querySelector('time'))).toContain('19 Jan 2027');

    const toggle = row.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-toggle"]')!;
    toggle.click();
    fixture.detectChanges();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(row.querySelector<HTMLInputElement>('[data-option-id="window-7"] input')!.checked).toBe(true);
    expect(events.mark).toEqual([]);
  });

  it('adds a paragraph to the comment of a confirmed answer and keeps the text until it is stored', async () => {
    const { fixture, host, events } = await mount(decisionStates(ANSWERED));
    const row = host.querySelector('[data-question-id="window"]')!;
    row.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add"]')!.click();
    fixture.detectChanges();
    expect(row.querySelectorAll('textarea')).toHaveLength(1);
    const field = row.querySelector<HTMLTextAreaElement>('[data-testid="dossier-rail-add-text"]')!;
    expect(field.value).toBe('');
    field.value = ' Until June. ';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    row.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add-save"]')!.click();
    expect(events.add).toEqual([{ questionId: 'window', text: 'Until June.' }]);
    expect(row.querySelector('[data-testid="dossier-rail-add-text"]')).not.toBeNull();

    const [window] = ANSWERED.workbench.recordedResponses!;
    fixture.componentRef.setInput('states', decisionStates({ ...ANSWERED, workbench: { ...ANSWERED.workbench, recordedResponses: [{ ...window,
      comment: 'Short is enough.\n\nUntil June.', commentEntries: [...window.commentEntries!, { text: 'Until June.', by: 'Ada Owner', at: '2027-01-20T08:00:00Z' }] }] } }));
    await fixture.whenStable();
    expect(row.querySelector('[data-testid="dossier-rail-add-text"]')).toBeNull();
    expect(row.querySelectorAll('[data-testid="dossier-rail-comment"]')).toHaveLength(2);
  });

  it('leaves every key to the page when it stands on one', async () => {
    const { fixture, host } = await mount(decisionStates(DOCUMENT));
    fixture.componentRef.setInput('layout', 'page');
    fixture.detectChanges();
    const input = host.querySelector('input')!;
    for (const key of ['Tab', 'ArrowDown', 'PageDown']) {
      expect(input.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true })), key).toBe(true);
    }
  });

  it('counts a click on the recommended option as a choice', async () => {
    const { host, events } = await mount(decisionStates(DOCUMENT));
    host.querySelector<HTMLInputElement>('[data-question-id="window"] [data-option-id="window-30"] input')!.click();
    expect(events.mark).toEqual([{ questionId: 'window', optionIds: ['window-30'] }]);
  });

  it('shows question, options and answers without controls to a person who may not decide', async () => {
    const { host } = await mount(decisionStates(ANSWERED), false, false);
    expect(host.querySelectorAll('button, input, textarea, select')).toHaveLength(0);
    const row = host.querySelector('[data-question-id="window"]')!;
    expect(text(row)).toContain('Which window?');
    expect(row.querySelectorAll('[data-testid="dossier-rail-answer"]')).toHaveLength(2);
    expect(row.querySelector('[data-testid="dossier-rail-chosen"]')!.closest('li')!.getAttribute('data-option-id')).toBe('window-7');
    expect(text(row.querySelector('[data-testid="dossier-rail-comment"]'))).toContain('Short is enough.');
    // A recommendation is no answer.
    expect(host.querySelector('[data-question-id="ER-D2"] [data-testid="dossier-rail-chosen"]')).toBeNull();
  });

  it('shows the progress of a confirmed answer only, with and without the right to decide', async () => {
    for (const canDecide of [true, false]) {
      const { fixture, host } = await mount(decisionStates(ANSWERED), false, canDecide);
      fixture.componentRef.setInput('planner', 'Harper');
      fixture.detectChanges();
      const steps = host.querySelectorAll('app-dossier-decision-progress');
      expect(steps).toHaveLength(1);
      expect(steps[0].closest('li')!.getAttribute('data-question-id')).toBe('window');
      expect(text(steps[0])).toContain('No card yet. Harper plans it.');
      TestBed.resetTestingModule();
    }
  });
});
