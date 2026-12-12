import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { DecisionRecord } from '../decision-record';
import { DecisionRecordViewComponent } from './decision-record-view.component';

describe('DecisionRecordViewComponent', () => {
  it('keeps earlier choices visible and offers an override only with Owner authority', () => {
    TestBed.configureTestingModule({
      imports: [DecisionRecordViewComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DecisionRecordViewComponent);
    const http = TestBed.inject(HttpTestingController);
    const page: HTMLElement = fixture.nativeElement;
    const url = '/api/decision-records/DEC-AGT-17';
    const atUtc = '2026-12-10T10:42:00Z';
    const record: DecisionRecord = {
      id: 'DEC-AGT-17', question: 'Which checklist?', status: 'overridden',
      options: [{ id: 'old', label: 'Existing checklist' }, { id: 'new', label: 'New checklist' }],
      choice: 'new', reasons: 'Cover keyboard navigation.', deciders: [],
      timeline: [
        { atUtc, kind: 'chosen', choice: 'old', reasons: 'Use the shared checklist.' },
        { atUtc, kind: 'owner-override', choice: 'new', reasons: 'Cover keyboard navigation.' },
      ],
    };

    for (const canOverride of [false, true]) {
      const id = canOverride ? 'DEC-AGT-18' : record.id;
      const path = canOverride ? '/api/decision-records/DEC-AGT-18' : url;
      fixture.componentRef.setInput('id', id);
      fixture.detectChanges();
      http.expectOne(path).flush({ ...record, id });
      http.expectOne(path + '/context').flush({ canOverride, workspace: null, articles: [] });
      http.expectOne(path + '/cost').flush(null, { status: 503, statusText: 'Unavailable' });
      fixture.detectChanges();
      const flow = page.querySelector('[aria-labelledby="decision-flow"]');
      expect(flow?.textContent).toContain('Existing checklist');
      expect(flow?.textContent).toContain('Cover keyboard navigation.');
      expect(!!page.querySelector('form')).toBe(canOverride);
      expect(page.textContent).toContain('Decision cost could not be loaded.');
    }
    http.verify();
  });
});
