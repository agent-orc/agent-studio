import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { CHANGE_PREVIEW_URL, changePreviewHeaders, type ChangePreview, type ChangePreviewRequest } from '../change-impact.model';
import { ChangePreviewComponent } from './change-preview.component';

const request: ChangePreviewRequest = {
  kind: 'team-member', id: 'prs_quinn', workspaceId: 'ws-default', change: { action: 'retire' },
};

const preview: ChangePreview = {
  id: 'a'.repeat(32), kind: 'team-member', objectId: 'prs_quinn', action: 'retire', atUtc: '2026-12-13T10:00:00Z',
  usedBy: [{ kind: 'relation', id: 'decides-disputes-of:prs_quinn:prs_kestrel', label: 'Quinn decides disputes of Kestrel', detail: 'AGT' }],
  unheldRelations: [{ kind: 'decides-disputes-of', holder: 'prs_quinn', subject: 'prs_kestrel', team: 'ws-default:AGT',
    text: 'Quinn decides disputes of Kestrel; Kestrel would have no dispute decider.' }],
  openCards: [{ project: 'AGT', key: 'AGT-12', title: 'Tighten the release check', state: '1-ready', reason: 'waiting' }],
  runningDecisions: [{ id: 'DEC-AGT-4', question: 'Requeue AGT-12?', atUtc: '2026-12-13T09:00:00Z' }],
  weeklyCost: { beforeUsd: 4.2, afterUsd: 0, basis: 'measured' },
  violations: [], blocked: false,
};

describe('ChangePreviewComponent', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ChangePreviewComponent);
    fixture.componentRef.setInput('request', request);
    fixture.componentRef.setInput('confirmLabel', 'Retire');
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }

  it('shows the consequences and confirms with the preview id', async () => {
    const { fixture, http, host } = setup();
    const call = http.expectOne(CHANGE_PREVIEW_URL);
    expect(call.request.method).toBe('POST');
    expect(call.request.body).toEqual(request);
    call.flush(preview);
    await fixture.whenStable();
    const confirmed: string[] = [];
    fixture.componentInstance.confirmed.subscribe(id => confirmed.push(id));

    expect(host.querySelector('[data-testid="change-unheld"]')?.textContent).toContain('Kestrel would have no dispute decider.');
    expect(host.querySelector('[data-testid="change-cost-before"]')?.textContent).toContain('$4.20');
    expect(host.querySelector('[data-testid="change-cost-after"]')?.textContent).toContain('$0.00');
    expect(host.querySelector('[data-testid="change-cards"]')?.textContent).toContain('Waits on this member');
    expect(host.querySelector('[data-testid="change-decisions"]')?.textContent).toContain('finish on the version they started with');
    const confirm = host.querySelector<HTMLButtonElement>('[data-testid="change-preview-confirm"]')!;
    expect(confirm.disabled).toBe(false);
    confirm.click();
    expect(confirmed).toEqual([preview.id]);
    expect(changePreviewHeaders(preview.id)).toEqual({ 'X-Change-Preview': preview.id });
    http.verify();
  });

  it('blocks saving only when a fixed limit is violated', async () => {
    const { fixture, http, host } = setup();
    http.expectOne(CHANGE_PREVIEW_URL).flush({
      ...preview, blocked: true,
      violations: [{ code: 'workspace-escalation-member', message: 'Project AGT: Kestrel escalates to Quinn, who is missing from the workspace team.', memberIds: [] }],
    });
    await fixture.whenStable();

    expect(host.querySelector('[data-testid="change-violations"]')?.textContent).toContain('missing from the workspace team');
    expect(host.querySelector<HTMLButtonElement>('[data-testid="change-preview-confirm"]')!.disabled).toBe(true);
    http.verify();
  });

  it('offers no save when the consequences cannot be loaded', async () => {
    const { fixture, http, host } = setup();
    http.expectOne(CHANGE_PREVIEW_URL).flush({ error: 'unavailable' }, { status: 503, statusText: 'Unavailable' });
    await fixture.whenStable();

    expect(host.textContent).toContain('The consequences could not be loaded.');
    expect(host.querySelector('[data-testid="change-preview-confirm"]')).toBeNull();
    http.verify();
  });
});
