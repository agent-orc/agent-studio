import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { sessionSecurityInterceptor } from '../../../../services/session-security.interceptor';
import { AccessBreakGlassComponent } from './access-break-glass';

describe('AccessBreakGlassComponent', () => {
  it('mounts the Owner control', async () => {
    await TestBed.configureTestingModule({
      imports: [AccessBreakGlassComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(AccessBreakGlassComponent);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="access-break-glass"]')).toBeTruthy();
  });

  it.each([
    { status: 403, statusText: 'Forbidden', body: { error: 'step-up-required' } },
    { status: 401, statusText: 'Unauthorized', body: { code: 'step-up-required' } },
  ])('clears completed verification when the protected action requires step-up ($status)', async ({ status, statusText, body }) => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(AccessBreakGlassComponent);
    const host: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    http.expectOne('/api/auth/iam/break-glass/windows').flush([]);
    expect(host.querySelector('[data-testid="break-glass-code"]')).toBeNull();
    host.querySelector<HTMLButtonElement>('[data-testid="break-glass-issue"]')!.click();
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="step-up-action"]')?.textContent).toContain('You confirm: issue a new sealed break-glass credential.');
    const input = host.querySelector<HTMLInputElement>('[data-testid="break-glass-code"]')!;
    input.value = String(100_000 + Math.floor(Math.random() * 900_000));
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    host.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
    const verify = http.expectOne('/api/v1/studio/auth/step-up');
    expect(verify.request.body.purpose).toMatchObject({ action: 'break-glass.credential.issue', path: '/api/auth/iam/break-glass/credential', body: '{}' });
    verify.flush({});
    const issue = await vi.waitFor(() => http.expectOne('/api/auth/iam/break-glass/credential'));
    issue.flush(body, { status, statusText });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Verify again');
    expect(host.querySelector('[role=status]')).toBeNull();
    http.verify();
  });

  it('asks for a code only once the window is complete', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(AccessBreakGlassComponent);
    const host: HTMLElement = fixture.nativeElement;
    fixture.detectChanges();
    const open = host.querySelector<HTMLButtonElement>('[data-testid="break-glass-open"]')!;
    open.click();
    fixture.detectChanges();
    const action = () => host.querySelector('[data-testid="step-up-action"]')?.textContent;
    const code = () => host.querySelector<HTMLInputElement>('[data-testid="break-glass-code"]')!;
    expect(action()).toContain('Complete the window first');
    expect(code().disabled).toBe(true);
    // The dialog's own button is now the one primary action.
    expect(open.classList).toContain('access-secondary');
    expect([...host.querySelectorAll('.factor-controls button')].map(button => button.textContent?.trim())).toEqual(['Verify and open', 'Cancel']);

    const { credential, sessions, project, hours } = fixture.componentInstance;
    credential.set('sealed');
    sessions.set(' ses_a, ses_b ');
    project.set('PROJ-001');
    hours.set(3);
    fixture.detectChanges();
    expect(code().disabled).toBe(true);
    hours.set(1);
    fixture.detectChanges();
    expect(action()).toContain('You confirm: open a break-glass window of 1 hour for ses_a, ses_b in PROJ-001.');
    expect(code().disabled).toBe(false);
  });
});
