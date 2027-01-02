import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AccessService } from '../../services/access.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { levelCatalogue, levelView } from '../../testing/level-fixtures';
import { AccessConfirmationLevelsComponent } from './access-confirmation-levels.component';

describe('AccessConfirmationLevelsComponent', () => {
  const url = '/api/auth/iam/operator-confirmation-levels';
  let fixture: ComponentFixture<AccessConfirmationLevelsComponent>;
  let http: HttpTestingController;
  let element: HTMLElement;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [AccessConfirmationLevelsComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AccessService, useValue: fakeAccessService() },
      ],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AccessConfirmationLevelsComponent);
    fixture.detectChanges();
    http.expectOne({ url, method: 'GET' }).flush(levelCatalogue());
    await settle();
    element = fixture.nativeElement as HTMLElement;
  });

  afterEach(() => http.verify());

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;
  const text = (id: string) => byTestId(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

  async function choose(operation: string, level: string): Promise<void> {
    byTestId<HTMLButtonElement>(`access-level-${operation}-${level}`)!.click();
    await settle();
  }

  async function verifyFactor(): Promise<TestRequest> {
    const code = String(100_000 + Math.floor(Math.random() * 899_999));
    const input = byTestId<HTMLInputElement>('access-levels-code')!;
    input.value = code;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    byTestId('access-levels-confirm')!.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
    const verify = http.expectOne(request => request.method === 'POST' && request.url.endsWith('/auth/step-up'));
    const { purpose } = verify.request.body;
    expect(verify.request.body.code).toBe(code);
    expect(purpose).toMatchObject({ action: 'confirmation-level.change', method: 'PUT', path: url, query: '' });
    verify.flush({});
    const put = await vi.waitFor(() => http.expectOne({ url, method: 'PUT' }));
    // The confirmation covers exactly the body that is sent.
    expect(purpose.body).toBe(put.request.serializeBody());
    return put;
  }

  it('lists every operation in its group with a plain label, one line, its default and its last change', () => {
    const groups = [...element.querySelectorAll('[data-testid^="access-levels-group-"] h4')].map(head => head.textContent!.trim());
    expect(groups).toEqual(['Cards', 'Deploy and hosts', 'Gates', 'Models and routing', 'Access, secrets and data']);
    const archive = text('access-level-row-card.archive');
    expect(archive).toContain('Archive a card');
    expect(archive).toContain('Archive a card with a written reason.');
    expect(text('access-level-default-card.archive')).toBe('Default: Free');
    expect(text('access-level-meta-card.archive')).toContain('Never changed');
    expect(text('access-level-meta-gate.rerun')).toContain('Changed by First Owner, 6 Dec 2026, 10:00 UTC');
    expect(byTestId('access-level-card.archive-free')!.getAttribute('aria-pressed')).toBe('true');
    expect(text('access-levels-history')).toContain('First Owner set Re-run a gate to Free');
    expect(text('access-level-row-secrets.change')).toContain('the level applies to API tokens');
  });

  it('says why a fixed row and a level below the floor cannot be chosen', async () => {
    for (const level of ['free', 'click', 'second-factor'])
      expect(byTestId<HTMLButtonElement>(`access-level-observe-${level}`)!.disabled, level).toBe(true);
    expect(text('access-level-reason-observe')).toBe('Fixed at Free: reading is never asked.');
    expect(text('access-level-reason-access.change')).toBe('Fixed at Second factor: access, grants and these levels always need your second factor.');

    expect(byTestId<HTMLButtonElement>('access-level-card.accept-override-free')!.disabled).toBe(true);
    expect(byTestId<HTMLButtonElement>('access-level-card.accept-override-second-factor')!.disabled).toBe(false);
    expect(text('access-level-reason-card.accept-override')).toBe('At least Click: this runs only on your decision of the exact request.');
    expect(byTestId('access-level-reason-card.archive')).toBeNull();
    for (const level of ['free', 'click', 'second-factor'])
      expect(byTestId<HTMLButtonElement>(`access-level-card.archive-override-${level}`)!.disabled, level).toBe(false);

    await choose('card.accept-override', 'free');
    expect(byTestId('access-levels-pending')).toBeNull();
    // Without a change there is no grey Save button, only the next step.
    expect(byTestId('access-levels-save')).toBeNull();
    expect(text('access-levels-idle')).toContain('Saving asks for your second factor once for all changes.');
  });

  it('saves every changed row with one second factor and one request', async () => {
    await choose('card.archive', 'click');
    await choose('gate.rerun', 'second-factor');
    await choose('production.promote', 'second-factor');
    await choose('production.promote', 'click');
    expect(text('access-levels-pending')).toBe('2 unsaved changes');
    expect(byTestId('access-level-row-card.archive')!.dataset['changed']).toBe('true');
    expect(byTestId('access-level-row-production.promote')!.dataset['changed']).toBeUndefined();
    const note = byTestId<HTMLInputElement>('access-levels-note')!;
    note.value = 'Archives need a look this week';
    note.dispatchEvent(new Event('input'));

    // Saving asks for the second factor in place; nothing is sent before it is verified.
    byTestId<HTMLButtonElement>('access-levels-save')!.click();
    await settle();
    expect(text('access-levels-confirm')).toContain('You confirm: set Archive a card to Click, Re-run a gate to Second factor.');
    http.expectNone({ url, method: 'PUT' });

    const put = await verifyFactor();
    expect(put.request.body).toEqual({
      changes: [{ operation: 'card.archive', level: 'click' }, { operation: 'gate.rerun', level: 'second-factor' }],
      note: 'Archives need a look this week',
    });
    put.flush([
      levelView({ level: 'click', changedAt: '2026-12-07T09:00:00Z', changedBy: 'usr_owner' }),
      levelView({ operation: 'gate.rerun', title: 'Re-run a gate', level: 'second-factor', changedAt: '2026-12-07T09:00:00Z', changedBy: 'usr_owner' }),
    ]);
    await vi.waitFor(async () => {
      await settle();
      expect(text('access-levels-saved')).toContain('Saved 2 changes.');
    });
    expect(byTestId('access-levels-pending')).toBeNull();
    expect(byTestId('access-level-card.archive-click')!.getAttribute('aria-pressed')).toBe('true');
    expect(text('access-level-meta-card.archive')).toContain('Changed by First Owner, 7 Dec 2026, 09:00 UTC');
    const history = [...element.querySelectorAll('[data-testid="access-levels-history"] li')].map(item => item.textContent!.trim());
    expect(history[0]).toContain('First Owner set Archive a card to Click');
  });

  it('keeps the draft and says nothing was saved when Studio refuses the save', async () => {
    await choose('card.archive', 'second-factor');
    byTestId<HTMLButtonElement>('access-levels-save')!.click();
    await settle();
    const put = await verifyFactor();
    put.flush({ error: 'confirmation-level-fixed', message: "The level of 'card.archive' is fixed at free." }, { status: 409, statusText: 'Conflict' });
    await vi.waitFor(async () => {
      await settle();
      expect(text('access-levels-save-error')).toBe("Nothing was saved. The level of 'card.archive' is fixed at free.");
    });
    expect(text('access-levels-pending')).toBe('1 unsaved change');
    expect(byTestId('access-level-card.archive-second-factor')!.getAttribute('aria-pressed')).toBe('true');

    byTestId<HTMLButtonElement>('access-levels-discard')!.click();
    await settle();
    expect(byTestId('access-levels-pending')).toBeNull();
    expect(byTestId('access-level-card.archive-free')!.getAttribute('aria-pressed')).toBe('true');
  });
});
