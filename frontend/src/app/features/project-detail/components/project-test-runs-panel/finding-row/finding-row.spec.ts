import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { FullCheckApi } from '../full-check-api';
import type { Finding } from '../full-checks';
import { FindingRowComponent } from './finding-row';

const red: Finding = {
  testId: 31, suite: 'tests', className: 'Demo', name: 'case', test: 'Demo.case', runId: 'broken',
  redCount: 1, lastRed: '2026-12-29T11:00:00Z', message: 'Missing row', recent: ['failed'],
  takenBy: null, cause: null, card: null, cardTitle: null, mutedUntil: null, open: true, judgment: 'Not decided',
};

describe('FindingRowComponent', () => {
  const resource = '/api/projects/demo/test-runs/findings/31';
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    TestBed.configureTestingModule({
      imports: [FindingRowComponent], providers: [provideHttpClient(), provideHttpClientTesting(), FullCheckApi],
    });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(FindingRowComponent);
    fixture.componentRef.setInput('project', 'demo');
    fixture.componentRef.setInput('item', red);
    fixture.componentRef.setInput('write', true);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    function click(label: string) {
      const button = Array.from(host.querySelectorAll('button')).find(node => node.textContent?.trim() === label)!;
      button.click();
      fixture.detectChanges();
      return button;
    }
    click('Record the cause');
    const field = host.querySelector('textarea')!;
    field.value = '  Index lag  ';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    return { fixture, host, field, click, http };
  }

  it('keeps the editor through take and refresh, then clears it only when saving succeeds', () => {
    const { fixture, host, field, click, http } = render();
    const changed = vi.fn();
    fixture.componentInstance.changed.subscribe(changed);
    const take = click('Take it');
    expect(take.getAttribute('aria-busy')).toBe('true');
    click('Save cause');
    const claim = http.expectOne(resource);
    expect(claim.request.body).toEqual({ action: 'take', cause: '' });
    claim.flush({ takenBy: 'Ada' });
    fixture.componentRef.setInput('item', { ...red, takenBy: 'Ada' });
    fixture.detectChanges();
    expect(host.querySelector('textarea')).toBe(field);
    expect(field.value).toBe('  Index lag  ');
    click('Save cause');
    const save = http.expectOne(resource);
    expect(save.request.body).toEqual({ action: 'cause', cause: 'Index lag' });
    expect(field.readOnly).toBe(true);
    save.flush({ cause: 'Index lag' });
    fixture.detectChanges();
    expect(changed).toHaveBeenCalledTimes(2);
    expect(host.querySelector('textarea')).toBeNull();
  });

  it('retains the cause on refusal and prevents a reader from retrying a write', () => {
    const { fixture, host, field, click, http } = render();
    click('Save cause');
    http.expectOne(resource).flush({ error: 'Access changed' }, { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Access changed');
    expect(field.value).toBe('  Index lag  ');
    expect(field.readOnly).toBe(false);
    fixture.componentRef.setInput('write', false);
    fixture.detectChanges();
    expect(host.querySelector('textarea')).toBeNull();
    fixture.componentInstance.act('cause');
    http.expectNone(resource);
  });
});
