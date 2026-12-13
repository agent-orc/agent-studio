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

  it('lists each version then and today, marks a changed entry and opens kept content', () => {
    TestBed.configureTestingModule({
      imports: [DecisionRecordViewComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DecisionRecordViewComponent);
    const http = TestBed.inject(HttpTestingController);
    const page: HTMLElement = fixture.nativeElement;
    const url = '/api/decision-records/DEC-AGT-21';
    const atUtc = '2026-12-10T10:42:00Z';
    const team = 'a'.repeat(40);
    const record: DecisionRecord = {
      id: 'DEC-AGT-21', question: 'Track reopenings?', status: 'open', options: [], choice: null, reasons: null,
      deciders: [], timeline: [{ atUtc }],
      versions: [{ kind: 'team', id: 'ws:alpha', version: team }, { kind: 'model', id: 'gpt-6-sol', version: 'codex:gpt-6-sol:high' }],
    };
    fixture.componentRef.setInput('id', record.id);
    fixture.detectChanges();
    http.expectOne(url).flush(record);
    http.expectOne(url + '/context').flush({ canOverride: false, workspace: null, articles: [] });
    http.expectOne(url + '/cost').flush(null, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    http.expectOne(url + '/versions').flush([
      { kind: 'team', id: 'ws:alpha', then: { version: team, number: 7, atUtc }, retained: true,
        today: { version: 'b'.repeat(40), number: 9, atUtc: '2026-12-12T08:00:00Z' }, changed: true, between: 2 },
      { kind: 'model', id: 'gpt-6-sol', then: { version: 'codex:gpt-6-sol:high', number: null, atUtc: null },
        today: null, changed: false, between: null, retained: false },
    ]);
    fixture.detectChanges();

    const section = page.querySelector('[data-testid="decision-versions"]')!;
    const rows = section.querySelectorAll('tbody tr');
    expect(rows[0].textContent).toContain('v7 · 10.12.');
    expect(rows[0].textContent).toContain('v9 · 12.12.');
    expect(rows[0].textContent).toContain('Changed');
    expect(rows[0].textContent).toContain('2 versions later');
    expect(rows[1].textContent).toContain('codex:gpt-6-sol:high');
    expect(rows[1].textContent).toContain('Not retained');
    expect(rows[1].querySelector('a')).toBeNull();

    const link = rows[0].querySelector('a')!;
    expect(link.getAttribute('title')).toBe(team);
    link.click();
    http.expectOne(`/api/versions/team/ws%3Aalpha/${team}`).flush({
      kind: 'team', id: 'ws:alpha', version: team, retained: true, content: '{"members":[]}', number: 7, atUtc,
    });
    fixture.detectChanges();
    expect(section.querySelector('pre')?.textContent).toBe('{"members":[]}');
    expect(link.getAttribute('aria-expanded')).toBe('true');
    http.verify();
  });
});
