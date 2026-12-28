import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { StudioVersionSnapshot } from '../../models/run-sources';
import { NEXT_COMMIT, STUDIO_SCENARIOS, snapshot, type StudioScenario } from '../../testing/studio-version-fixtures';
import { RunStudioVersionComponent } from './run-studio-version';

const ROUTE = '/api/operations/studio-version';

describe('RunStudioVersionComponent (AGT-5538)', () => {
  let fixture: ComponentFixture<RunStudioVersionComponent>;
  let http: HttpTestingController;
  const find = <T extends HTMLElement = HTMLElement>(id: string) => (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="studio-version-${id}"]`);
  const text = (id: string) => find(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

  async function render(scenario: StudioScenario | null): Promise<void> {
    await TestBed.configureTestingModule({
      imports: [RunStudioVersionComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(RunStudioVersionComponent);
    document.body.append(fixture.nativeElement);
    fixture.detectChanges();
    const base = scenario ?? STUDIO_SCENARIOS.nothing;
    const version = http.expectOne(ROUTE);
    if (scenario) version.flush(scenario.version); else version.flush('', { status: 502, statusText: 'Bad Gateway' });
    http.expectOne('/api/operations/deploy-records?offset=0&limit=25').flush({ items: base.records, total: base.records.length, offset: 0 });
    http.expectOne('/api/deploy/matrix').flush({ projects: [{ projectId: 'Studio', statuses: [], tenantStatuses: [], installation: { version: null, commit: null, sinceUtc: null, components: [] } }] });
    http.expectOne('/api/projects/Studio/deploy/instance').flush(base.instance);
    fixture.detectChanges();
  }
  const answer = (value: StudioVersionSnapshot) => { http.expectOne(ROUTE).flush(value); fixture.detectChanges(); };

  it('shows the stored commit, the number of cards and their texts', async () => {
    await render(STUDIO_SCENARIOS.owner);
    expect(text('commit')).toBe('0.9.62 · 9d03be5f1');
    expect(text('card-count')).toBe('6 cards');
    expect(text('next')).toContain('An approval says in one sentence what will happen');
    expect(fixture.nativeElement.querySelectorAll('[data-testid="studio-version-card"]')).toHaveLength(4);
    find('all-cards')!.click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelectorAll('[data-testid="studio-version-card"]')).toHaveLength(6);
  });

  it('starts exactly the stored commit and moves the focus to the result', async () => {
    await render(STUDIO_SCENARIOS.owner);
    find('start')!.click();
    const request = http.expectOne(`${ROUTE}/start`);
    expect(request.request.body).toEqual({ commit: NEXT_COMMIT });
    const started = { ...STUDIO_SCENARIOS.owner.version, decision: { result: 'may-start' as const, reason: null, earliestUtc: null, facts: [] } };
    request.flush(started);
    answer(started);
    expect(find('start')).toBeNull();
    expect(text('message')).toBe('Your start is recorded.');
    expect(document.activeElement).toBe(find('message'));
  });

  it('sends the hold, and puts the switch back when Studio refuses it', async () => {
    await render(STUDIO_SCENARIOS.nothing);
    const toggle = find<HTMLInputElement>('hold-switch')!;
    toggle.click();
    fixture.detectChanges();
    const request = http.expectOne(`${ROUTE}/hold`);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ on: true });
    request.flush({ error: 'owner-required', message: 'Only the installation Owner can change this.' }, { status: 403, statusText: 'Forbidden' });
    answer(STUDIO_SCENARIOS.nothing.version);
    expect(toggle.checked).toBe(false);
    expect(text('error')).toContain('Only the installation Owner can change this.');
  });

  it('refuses the version and takes the refusal back', async () => {
    await render(STUDIO_SCENARIOS.owner);
    expect(text('next')).toContain('the next version contains the same changes unless a card takes them out.');
    find('refuse')!.click();
    const refused = snapshot({ next: STUDIO_SCENARIOS.owner.version.next, decision: { result: 'wait', reason: 'refused', earliestUtc: null, facts: [] } });
    const stored = { ...refused, settings: { ...refused.settings, refused: [{ commit: NEXT_COMMIT, by: 'human:owner', byName: 'Robin Owner', atUtc: '2026-12-28T12:41:00Z', reason: null }] } };
    const request = http.expectOne(`${ROUTE}/refused/${NEXT_COMMIT}`);
    expect(request.request.method).toBe('PUT');
    request.flush(stored);
    answer(stored);
    expect(text('state')).toBe('Refused');
    expect(find('start')).toBeNull();
    expect(text('refusal')).toContain('Robin Owner');
    find('refuse')!.click();
    expect(http.expectOne(`${ROUTE}/refused/${NEXT_COMMIT}`).request.method).toBe('DELETE');
  });

  it('ends the stop after two ways back although the stored hold is off', async () => {
    await render({ ...STUDIO_SCENARIOS.owner, version: snapshot({ next: STUDIO_SCENARIOS.owner.version.next, decision: { result: 'wait', reason: 'two-ways-back', earliestUtc: null, facts: [] } }) });
    find('release')!.click();
    expect(http.expectOne(`${ROUTE}/hold`).request.body).toEqual({ on: false });
  });

  it('hides every control without the right and says who can hold', async () => {
    await render({ ...STUDIO_SCENARIOS.owner, version: { ...STUDIO_SCENARIOS.owner.version, canWrite: false } });
    for (const control of ['hold-switch', 'start', 'refuse', 'release']) expect(find(control)).toBeNull();
    expect(text('rights')).toContain('The installation Owner can hold');
  });

  it('says that Studio could not be read, and shows no state it does not know', async () => {
    await render(null);
    expect(text('unreadable')).toContain('Studio could not be read');
    expect(find('next')).toBeNull();
    expect(find('hold-switch')).toBeNull();
    find('retry')!.click();
    answer(STUDIO_SCENARIOS.nothing.version);
    expect(find('unreadable')).toBeNull();
    expect(text('notice')).toContain('No version is prepared');
  });
});
