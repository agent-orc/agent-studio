import { studioHint } from '../../../../testing/studio-hint';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { sessionSecurityInterceptor } from '../../../services/session-security.interceptor';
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

  it.each([
    ['prod-promotion-grounds', 'deploy.promote-prod'],
    ['beta-release-grounds', 'deploy.release-beta'],
  ])('allows the Owner to decide a release escalated by the coordinator: %s', (kind, decisionKind) => {
    TestBed.configureTestingModule({
      imports: [DecisionRecordViewComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DecisionRecordViewComponent);
    const http = TestBed.inject(HttpTestingController);
    const atUtc = '2026-12-21T10:00:00Z';
    const record: DecisionRecord = {
      id: 'DEC-AGT-5036', question: 'Promote v1.2.3 to PROD?', status: 'open',
      choice: null, reasons: null, deciders: [],
      options: [{ id: 'promote', label: 'Promote' }, { id: 'hold', label: 'Hold' }],
      timeline: [
        { atUtc, kind },
        { atUtc, kind: 'team-outcome', teamDecision: {
          flow: 'plan', role: 'outcome', decisionKind,
          right: 'owner-only', teamVersion: null, shadow: false,
        } },
      ],
    };
    fixture.componentRef.setInput('id', record.id);
    fixture.detectChanges();
    const url = '/api/decision-records/' + record.id;
    http.expectOne(url).flush(record);
    http.expectOne(url + '/context').flush({ canOverride: true, workspace: null, articles: [] });
    http.expectOne(url + '/cost').flush(null, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('form')).not.toBeNull();
    http.verify();
  });

  it('shows a revert proposal and lets the Owner revert or keep the change', async () => {
    TestBed.configureTestingModule({
      imports: [DecisionRecordViewComponent],
      providers: [provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DecisionRecordViewComponent);
    const http = TestBed.inject(HttpTestingController);
    const page: HTMLElement = fixture.nativeElement;
    const url = '/api/decision-records/DEC-ALPHA-9';
    const atUtc = '2026-12-10T10:42:00Z';
    const record: DecisionRecord = {
      id: 'DEC-ALPHA-9', question: 'Revert: Change team member settings prs_a', status: 'open',
      options: [{ id: 'revert', label: 'Revert the change' }, { id: 'keep', label: 'Keep the change' }],
      choice: null, reasons: null, deciders: [],
      timeline: [{
        atUtc, kind: 'revert-proposal', status: 'open', reasons: 'Outcome worse (Owner overrides worse).',
        revertProposal: {
          changeDecisionId: 'DEC-INST-4', objectKind: 'team-member', objectId: 'prs_a', restoreVersion: 'v1',
          action: 'undo-team-change', addresseeKind: 'owner', addressee: 'human:owner', team: 'ws:alpha', outcome: 'worse',
          figures: [{ figure: 'm3-overrides', label: 'Owner overrides', unit: 'per 100 decisions', before: 5, after: 30, movement: 'worse' }],
        },
      }],
    };
    fixture.componentRef.setInput('id', record.id);
    fixture.detectChanges();
    http.expectOne(url).flush(record);
    http.expectOne(url + '/context').flush({ canOverride: true, workspace: 'ws', articles: [] });
    http.expectOne(url + '/cost').flush(null, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();

    const section = page.querySelector('[data-testid="revert-proposal"]')!;
    expect(section.textContent).toContain('Owner · human:owner');
    expect(section.textContent).toContain('Undo the team change');
    expect(section.textContent).toContain('Owner overrides');
    expect(page.querySelector('form')).toBeNull();
    const revert = Array.from(section.querySelectorAll('button')).find(button => button.textContent?.includes('Revert the change'))!;
    revert.click();
    http.expectOne(url + '/revert').flush({ error: 'step-up-required', message: 'Verify a second factor.' }, { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();
    expect(section.querySelector('[data-testid="step-up-action"]')!.textContent).toBe('You confirm: revert the change DEC-INST-4.');
    expect(section.querySelector('[role="alert"]')!.textContent).toBe('Verify a second factor.');
    const code = section.querySelector<HTMLInputElement>('input[autocomplete="one-time-code"]')!;
    code.value = '123456';
    code.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    Array.from(section.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Verify code')!.click();
    const confirmation = http.expectOne(call => call.url.endsWith('/step-up'));
    expect(confirmation.request.body.purpose).toMatchObject({ action: 'team-member.change', path: url + '/revert', body: '{"choice":"revert","reason":null}' });
    confirmation.flush(null);
    await fixture.whenStable();
    fixture.detectChanges();
    expect(section.querySelector('[role="alert"]')).toBeNull();
    expect(section.querySelector('app-owner-step-up')).toBeNull();
    revert.click();
    const request = http.expectOne(url + '/revert');
    expect(request.request.body).toEqual({ choice: 'revert', reason: null });
    request.flush({ ...record, status: 'decided', choice: 'revert',
      timeline: [...record.timeline, { atUtc, kind: 'revert-decision', status: 'decided', choice: 'revert', reasons: 'Reverted the change.' }] });
    fixture.detectChanges();
    expect(section.querySelectorAll('button').length).toBe(0);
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
    expect(studioHint(link)).toBe(team);
    link.click();
    http.expectOne(`/api/versions/team/ws%3Aalpha/${team}`).flush({
      kind: 'team', id: 'ws:alpha', version: team, retained: true, content: '{"members":[]}', number: 7, atUtc,
    });
    fixture.detectChanges();
    expect(section.querySelector('pre')?.textContent).toBe('{"members":[]}');
    expect(link.getAttribute('aria-expanded')).toBe('true');
    http.verify();
  });

  it('summarises a team decision: right, first verdict, second opinion, comparison and adjudication', () => {
    TestBed.configureTestingModule({
      imports: [DecisionRecordViewComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DecisionRecordViewComponent);
    const http = TestBed.inject(HttpTestingController);
    const page: HTMLElement = fixture.nativeElement;
    const url = '/api/decision-records/DEC-AGT-58';
    const atUtc = '2026-12-13T09:12:00Z';
    const team = (role: string, extra: object = {}) => ({
      flow: 'rev', role, decisionKind: 'card.object', right: 'alone', teamVersion: 'c'.repeat(40), shadow: true, ...extra,
    });
    const record: DecisionRecord = {
      id: 'DEC-AGT-58', question: 'Hold or release?', status: 'open',
      options: [{ id: 'release', label: 'Release' }, { id: 'keep', label: 'Keep holding' }],
      choice: null, reasons: null, deciders: [],
      timeline: [
        { atUtc, kind: 'findings' },
        { atUtc, kind: 'team-start', teamDecision: team('start') },
        { atUtc, kind: 'team-first', choice: 'release', sensitivity: 'sensitive', reasons: 'Complete brief.',
          deciders: [{ kind: 'team-member', identity: 'prs_steward', verdict: 'release', atUtc, shadow: true }],
          teamDecision: team('first') },
        { atUtc, kind: 'team-unavailable', reasons: 'The model call failed.',
          teamDecision: team('unavailable:second-opinion', { unavailableRole: 'second-opinion', memberId: 'prs_quality' }) },
        { atUtc, kind: 'team-comparison', reasons: 'They differ.', teamDecision: team('comparison', { comparison: 'split' }) },
        { atUtc, kind: 'team-outcome', choice: 'release', teamDecision: team('outcome') },
      ],
    };
    fixture.componentRef.setInput('id', record.id);
    fixture.detectChanges();
    http.expectOne(url).flush(record);
    http.expectOne(url + '/context').flush({ canOverride: false, workspace: null, articles: [] });
    http.expectOne(url + '/cost').flush(null, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();

    const section = page.querySelector('[data-testid="team-decision"]')!;
    expect(section.textContent).toContain('card.object');
    expect(section.textContent).toContain('Alone');
    expect(section.textContent).toContain('Shadow, no effect');
    const rows = [...section.querySelectorAll('.team-flow > li')].map(row => row.textContent ?? '');
    expect(rows).toHaveLength(4);
    expect(rows[0]).toContain('First verdict');
    expect(rows[0]).toContain('prs_steward');
    expect(rows[0]).toContain('Release');
    expect(rows[0]).toContain('Sensitive');
    expect(rows[1]).toContain('Second opinion');
    expect(rows[1]).toContain('Unavailable');
    expect(rows[1]).toContain('prs_quality');
    expect(rows[2]).toContain('Split');
    expect(rows[3]).toContain('Team outcome');
    http.verify();
  });
});
