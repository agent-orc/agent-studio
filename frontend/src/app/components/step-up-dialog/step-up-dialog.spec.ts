import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { STEP_UP_ACTIONS } from '../../models/step-up.model';
import { sessionSecurityInterceptor } from '../../services/session-security.interceptor';
import { StepUpRequestsService } from '../../services/step-up-requests.service';
import { StepUpDialogComponent } from './step-up-dialog';

describe('StepUpDialogComponent', () => {
  let fixture: ComponentFixture<StepUpDialogComponent>;
  let requests: StepUpRequestsService;
  let http: HttpTestingController;

  // The dialog renders in a portal on the body.
  const find = <T extends HTMLElement = HTMLElement>(id: string) => document.querySelector<T>(`[data-testid="${id}"]`);
  const settle = async () => { await new Promise(resolve => setTimeout(resolve)); await fixture.whenStable(); };

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    requests = TestBed.inject(StepUpRequestsService);
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(StepUpDialogComponent);
    await fixture.whenStable();
  });
  afterEach(() => { fixture.destroy(); http.verify(); });

  /** A request the server refused, so the dialog is open; the answer resolves once it closes. */
  async function open() {
    const answer = requests.send(TestBed.inject(HttpClient).post('/api/auth/users', { username: 'reader' }),
      STEP_UP_ACTIONS.userCreate, 'You confirm: create the user reader.');
    http.expectOne('/api/auth/users').flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    return { answer };
  }

  it('stays closed until a request waits, then names it and takes the code at once', async () => {
    expect(find('step-up-dialog')).toBeNull();
    await open();
    expect(find('step-up-action')?.textContent).toBe('You confirm: create the user reader.');
    expect(document.activeElement).toBe(find('step-up-dialog-code'));
  });

  it.each(['step-up-dialog-cancel', 'step-up-dialog-close', 'step-up-dialog-overlay'])('sends nothing when closed through %s', async id => {
    const { answer } = await open();
    find(id)!.click();
    expect(await answer).toBeNull();
    await settle();
    expect(find('step-up-dialog')).toBeNull();
  });

  it('ends the waiting request when the page is left', async () => {
    const { answer } = await open();
    fixture.destroy();
    expect(await answer).toBeNull();
    expect(requests.target()).toBeNull();
  });

  it('stays open with the reason after a wrong code', async () => {
    await open();
    const input = find<HTMLInputElement>('step-up-dialog-code')!;
    input.value = '000000';
    input.dispatchEvent(new Event('input'));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    http.expectOne(request => request.url.endsWith('/auth/step-up'))
      .flush({ error: 'invalid-second-factor' }, { status: 401, statusText: 'Unauthorized' });
    await settle();
    expect(find('step-up-dialog')?.querySelector('[role=alert]')?.textContent).toContain('The code is incorrect.');
  });
});
