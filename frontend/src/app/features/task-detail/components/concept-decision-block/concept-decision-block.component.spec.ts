import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import { ConceptDecisionBlockComponent } from './concept-decision-block.component';
import type { ConceptBlock } from '../concept-review.model';

const OPEN: ConceptBlock = {
  id: 'window', kind: 'single', title: 'Retention window', question: 'Which window is the default?',
  options: [{ id: 'window-7', label: '7 days', recommended: false }, { id: 'window-30', label: '30 days', recommended: true }],
  recommendation: '30 days', reason: 'Monthly reports.', decision: null,
};

async function mount(block: ConceptBlock, locked = false) {
  await TestBed.configureTestingModule({
    imports: [ConceptDecisionBlockComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ConceptDecisionBlockComponent);
  fixture.componentRef.setInput('block', block);
  fixture.componentRef.setInput('position', 1);
  fixture.componentRef.setInput('total', 2);
  fixture.componentRef.setInput('locked', locked);
  const decided: string[][] = [];
  fixture.componentInstance.decide.subscribe(ids => decided.push(ids));
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, decided };
}

describe('ConceptDecisionBlockComponent', () => {
  it('starts on the recommendation and decides the picked option', async () => {
    const { fixture, host, decided } = await mount(OPEN);
    const options = host.querySelectorAll<HTMLInputElement>('[data-testid="concept-block-option"] input');

    expect(host.textContent).toContain('Block 1 of 2');
    expect(host.querySelector('[data-testid="concept-block-recommended"]')?.closest('label')?.dataset['optionId']).toBe('window-30');
    expect(options[1].checked).toBe(true);
    options[0].checked = true;
    options[0].dispatchEvent(new Event('change'));
    fixture.detectChanges();
    (host.querySelector('[data-testid="concept-block-decide"]') as HTMLButtonElement).click();

    expect(decided).toEqual([['window-7']]);
  });

  it('shows the owner and the workbench choice of a decided block and waits for a change', async () => {
    const { host } = await mount({ ...OPEN, decision: { optionIds: ['window-30'], decidedBy: 'Owner', comment: null } });

    expect(host.querySelector('[data-testid="concept-block-decision"]')?.textContent?.replace(/\s+/g, ' '))
      .toContain('Workbench decision: 30 days, decided by Owner.');
    expect((host.querySelector('[data-testid="concept-block-decide"]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('takes no decision while locked', async () => {
    const { host } = await mount(OPEN, true);
    expect((host.querySelector('[data-testid="concept-block-decide"]') as HTMLButtonElement).disabled).toBe(true);
  });
});
