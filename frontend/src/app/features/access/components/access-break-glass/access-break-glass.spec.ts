import { describe, expect, it } from 'vitest';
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
    const input = host.querySelector<HTMLInputElement>('[data-testid="break-glass-code"]')!;
    input.value = String(100_000 + Math.floor(Math.random() * 900_000));
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    host.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
    http.expectOne('/api/v1/studio/auth/step-up').flush({});
    await fixture.whenStable();
    expect(host.querySelector('[role=status]')?.textContent).toContain('Verification completed.');

    host.querySelector<HTMLButtonElement>('[data-testid="break-glass-issue"]')!.click();
    http.expectOne('/api/auth/iam/break-glass/credential').flush(body, { status, statusText });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Verify again');
    expect(host.querySelector('[role=status]')).toBeNull();
    http.verify();
  });
});
