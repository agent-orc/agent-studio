import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import type { DecisionRecord } from '../decision-record';
import { DecisionOverrideFormComponent } from './decision-override-form.component';

const decision: DecisionRecord = {
  id: 'DEC-AGT-5074', question: 'Accept the rule change?', status: 'open',
  options: ['accept', 'changes-required', 'waive'].map(id => ({ id, label: id })),
  choice: null, reasons: null, deciders: [],
  timeline: [{
    atUtc: '2026-12-29T12:27:40Z', kind: 'design-review-grounds',
    designGrounds: { decisionKind: 'design.rule.change', shadow: false,
      rules: [{ id: 'DR-23', statement: 'Use the corner scale.' }] },
  }],
};

function mount(allowed: boolean) {
  TestBed.configureTestingModule({
    imports: [DecisionOverrideFormComponent],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(DecisionOverrideFormComponent);
  fixture.componentRef.setInput('record', decision);
  fixture.componentRef.setInput('allowed', allowed);
  fixture.detectChanges();
  const host: HTMLElement = fixture.nativeElement;
  const http = TestBed.inject(HttpTestingController);
  function fill(selector: string, value: string) {
    const field = host.querySelector<HTMLSelectElement | HTMLTextAreaElement>(selector)!;
    field.value = value;
    field.dispatchEvent(new Event(field instanceof HTMLSelectElement ? 'change' : 'input'));
    fixture.detectChanges();
  }
  return { fixture, host, http, fill };
}

describe('DecisionOverrideFormComponent', () => {
  it('only offers the form when the viewer can answer this record', () => {
    const { fixture, host, http } = mount(false);
    expect(host.querySelector('form')).toBeNull();
    fixture.componentRef.setInput('allowed', true);
    fixture.detectChanges();
    const option = host.querySelector('option[value="changes-required"]');
    expect(option?.textContent).toBe('Changes required');
    fixture.componentRef.setInput('record', { ...decision, options: [...decision.options].reverse() });
    fixture.detectChanges();
    expect(host.querySelector('option[value="changes-required"]')).toBe(option);
    http.verify();
  });

  it('requires a cited rule, preserves a failed waiver and only confirms a saved answer', () => {
    const { fixture, host, http, fill } = mount(true);
    const updated = vi.fn();
    fixture.componentInstance.updated.subscribe(updated);
    const submit = host.querySelector<HTMLButtonElement>('button[type="submit"]')!;
    const url = '/api/decision-records/' + decision.id + '/override';
    fill('select', 'waive');
    fill('textarea', '  The reference allows this.  ');
    expect(submit.disabled).toBe(true);
    fill('label select', 'DR-23');
    submit.click();
    fixture.detectChanges();
    expect(submit.disabled).toBe(true);
    const request = http.expectOne(url);
    expect(request.request.body).toEqual({ expectedSteps: 1, choice: 'waive', reason: 'The reference allows this.', ruleId: 'DR-23' });
    request.flush({ message: 'The decision changed.' }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('The decision changed.');
    expect(updated).not.toHaveBeenCalled();
    expect(host.textContent).not.toContain('Decision saved.');
    fill('select', 'accept');
    submit.click();
    const retry = http.expectOne(url);
    expect(retry.request.body).toEqual({ expectedSteps: 1, choice: 'accept', reason: 'The reference allows this.' });
    const answer = { ...decision, status: 'overridden', choice: 'accept' };
    retry.flush(answer);
    fixture.detectChanges();
    expect(updated).toHaveBeenCalledExactlyOnceWith(answer);
    expect(host.textContent).toContain('Decision saved.');
    expect(host.querySelector('[role="alert"]')).toBeNull();
    http.verify();
  });
});
