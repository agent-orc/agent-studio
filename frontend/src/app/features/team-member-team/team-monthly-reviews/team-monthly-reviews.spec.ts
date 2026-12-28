import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { sessionSecurityInterceptor } from '../../../services/session-security.interceptor';
import { CHANGE_PREVIEW_URL, type ChangePreview } from '../../change-impact/change-impact.model';
import { TeamMonthlyReviewsComponent, type ReviewLine } from './team-monthly-reviews';

const lines: ReviewLine[] = [
  {
    memberId: 'prs_quinn', projectId: 'AGT', month: '2026-12', atUtc: '2026-12-01T06:00:00Z',
    summary: '32 runs on 26 days, 14 notes (6 lessons), 15 decisions in four weeks, average session USD 4.00 (team USD 2.00).',
    proposals: [
      { decisionId: 'DEC-AGT-7', kind: 'trim-sources', question: 'Trim the sources Quinn reads', status: 'open', choice: null,
        summary: 'Sessions cost USD 4.00 on average, more than half above the team average of USD 2.00.', addressedTo: 'owner',
        excludedSources: ['dossier'] },
      { decisionId: 'DEC-AGT-8', kind: 'retire', question: 'Retire Quinn', status: 'open', choice: null,
        summary: 'No notes and no decisions in four weeks.', addressedTo: 'prs_kestrel' },
      { decisionId: 'DEC-AGT-6', kind: 'cadence', question: 'Run Quinn 2 times per week', status: 'decided', choice: 'decline',
        summary: 'This week used 200,000 of 100,000 budget tokens.', addressedTo: 'owner' },
    ],
  },
  { memberId: 'prs_kestrel', projectId: null, month: '2026-12', atUtc: '2026-12-01T06:00:00Z', summary: '4 runs.', proposals: [] },
];

const preview = (successors: { id: string; label: string }[] = []): ChangePreview => ({
  id: 'a'.repeat(32), kind: 'team-member', objectId: 'prs_quinn', action: 'retire', atUtc: '2026-12-13T10:00:00Z',
  usedBy: [], openCards: [], runningDecisions: [], weeklyCost: null, violations: [], blocked: false,
  unheldRelations: [{ kind: 'decides-disputes-of', holder: 'prs_quinn', subject: 'prs_wren', team: 'ws-default:AGT',
    text: 'Quinn decides disputes of Wren; Wren would have no dispute decider.' }],
  successors: successors.map(row => ({ kind: 'team-member', ...row })),
});

describe('TeamMonthlyReviewsComponent', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamMonthlyReviewsComponent);
    fixture.componentRef.setInput('workspaceId', 'ws-default');
    fixture.componentRef.setInput('members', [
      { id: 'prs_quinn', label: 'Quinn (Quality)', serving: true }, { id: 'prs_kestrel', label: 'Kestrel (Lead)', serving: true },
      { id: 'prs_otter', label: 'Otter (Quality)', serving: true }, { id: 'prs_wren', label: 'Wren (Cost)', serving: true },
    ]);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/workspaces/ws-default/team-members/reviews').flush(lines);
    return { fixture, http, host: fixture.nativeElement as HTMLElement };
  }

  it('shows one line per member with its last review and only the open proposals', async () => {
    const { fixture, http, host } = setup();
    await fixture.whenStable();

    expect(host.querySelectorAll('.reviews__line').length).toBe(2);
    const quinn = host.querySelector('[data-testid="review-prs_quinn"]')!;
    expect(quinn.textContent).toContain('Quinn (Quality)');
    expect(quinn.textContent).toContain('2 open proposals');
    expect(quinn.textContent).toContain('Trim the sources Quinn reads');
    expect(quinn.textContent).not.toContain('Run Quinn 2 times per week');
    expect(host.querySelector('[data-testid="proposal-DEC-AGT-8"]')?.textContent).toContain('Kestrel (Lead), the team top, or the Owner');
    expect(host.querySelector('[data-testid="review-prs_kestrel"]')?.textContent).toContain('No open proposals.');
    http.verify();
  });

  it('accepts a settings proposal after its consequences, on the team of the proposal', async () => {
    const { fixture, http, host } = setup();
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="proposal-review-DEC-AGT-7"]')!.click();
    await fixture.whenStable();
    const call = http.expectOne(CHANGE_PREVIEW_URL);
    expect(call.request.body).toEqual({ kind: 'team-member', id: 'prs_quinn', workspaceId: 'ws-default', change: { action: 'settings' } });
    call.flush({ ...preview(), action: 'settings', unheldRelations: [] });
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="change-preview-confirm"]')!.click();

    http.expectOne('/api/projects/AGT/team/proposals/DEC-AGT-7/accept')
      .flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="proposal-DEC-AGT-7"] [data-testid="step-up-action"]')?.textContent)
      .toContain('You confirm: accept the proposal “Trim the sources Quinn reads” for Quinn (Quality).');
    host.querySelector<HTMLButtonElement>('[data-testid="change-preview-confirm"]')!.click();
    const accept = http.expectOne('/api/projects/AGT/team/proposals/DEC-AGT-7/accept');
    expect(accept.request.headers.get('X-Change-Preview')).toBe('a'.repeat(32));
    accept.flush({});
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="proposal-DEC-AGT-7"]')).toBeNull();
    http.verify();
  });

  it('accepts a retirement with the successor and a holder or none for each listed relation', async () => {
    const { fixture, http, host } = setup();
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="proposal-review-DEC-AGT-8"]')!.click();
    await fixture.whenStable();
    http.expectOne(CHANGE_PREVIEW_URL).flush(preview([{ id: 'prs_otter', label: 'Otter (Quality)' }]));
    await fixture.whenStable();
    fixture.detectChanges();

    const choices = http.expectOne(CHANGE_PREVIEW_URL);
    expect(choices.request.body.change).toEqual({ action: 'retire', successor: 'prs_otter',
      relations: [{ team: 'ws-default:AGT', kind: 'decides-disputes-of', subject: 'prs_wren', newHolder: 'prs_otter' }] });
    const relation = host.querySelector<HTMLSelectElement>('[data-testid="handover-relation-decides-disputes-of-prs_wren"]')!;
    relation.value = '';
    relation.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    fixture.detectChanges();
    // A new choice previews again; the superseded preview is cancelled.
    expect(choices.cancelled).toBe(true);
    const left = http.expectOne(CHANGE_PREVIEW_URL);
    expect(left.request.body.change.relations[0].newHolder).toBeNull();
    left.flush({ ...preview(), id: 'b'.repeat(32) });
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="change-preview-confirm"]')!.click();

    const accept = http.expectOne('/api/projects/AGT/team/proposals/DEC-AGT-8/accept');
    expect(accept.request.body).toEqual({ successor: 'prs_otter',
      relations: [{ team: 'ws-default:AGT', kind: 'decides-disputes-of', subject: 'prs_wren', newHolder: null }] });
    expect(accept.request.headers.get('X-Change-Preview')).toBe('b'.repeat(32));
    accept.flush({});
    await fixture.whenStable();
    http.verify();
  });
});
