import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AccessService } from '../../services/access.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { AccessUsageReaderTokensComponent } from './access-usage-reader-tokens.component';

const PATH = '/api/usage-reader-tokens';
const TOKEN = { id: 'reader-one', name: 'Benchmark', projectName: 'Website', expiresAt: null, revokedAt: null };
const SECRET = ['usr', 'test', 'one-time-secret'].join('.');

describe('AccessUsageReaderTokensComponent', () => {
  let fixture: ComponentFixture<AccessUsageReaderTokensComponent>;
  let http: HttpTestingController;
  const confirm = vi.fn(async () => true);

  beforeEach(async () => {
    confirm.mockClear();
    await TestBed.configureTestingModule({
      imports: [AccessUsageReaderTokensComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AccessService, useValue: fakeAccessService() },
        { provide: ConfirmDialogService, useValue: { confirm } },
      ],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AccessUsageReaderTokensComponent);
    fixture.detectChanges();
  });

  afterEach(() => http.verify());

  const byId = <T extends HTMLElement = HTMLElement>(id: string) =>
    fixture.nativeElement.querySelector(`[data-testid="${id}"]`) as T | null;
  const settle = async () => {
    await fixture.whenStable();
    fixture.detectChanges();
  };

  it('keeps the existing row identity while issuing a token and discards the secret on Done', async () => {
    http.expectOne(PATH).flush([TOKEN]);
    await settle();
    const row = byId('access-usage-reader-revoke-reader-one');
    byId('access-usage-reader-open')!.click();
    fixture.detectChanges();
    expect(byId('access-usage-reader-open')).toBeNull();
    expect(byId<HTMLButtonElement>('access-usage-reader-issue')!.disabled).toBe(true);
    const project = byId<HTMLSelectElement>('access-usage-reader-project')!;
    project.value = 'Website';
    project.dispatchEvent(new Event('change'));
    const name = byId<HTMLInputElement>('access-usage-reader-name')!;
    name.value = '  Another app  ';
    name.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    byId('access-usage-reader-issue')!.click();
    fixture.detectChanges();
    expect(byId('access-usage-reader-issue')!.getAttribute('aria-busy')).toBe('true');
    const req = http.expectOne(PATH);
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ name: 'Another app', projectName: 'Website', expiresAt: null });
    req.flush({ token: { ...TOKEN, id: 'reader-two', name: 'Another app' }, secret: SECRET });
    await settle();
    expect(byId('access-usage-reader-issued-value')?.textContent).toBe(SECRET);
    expect(byId('access-usage-reader-revoke-reader-one')).toBe(row);
    byId('access-usage-reader-issued-done')!.click();
    fixture.detectChanges();
    expect(fixture.componentInstance.issued()).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain(SECRET);
  });

  it('shows a load failure with retry while keeping permission refusals hidden', async () => {
    http.expectOne(PATH).flush(null, { status: 500, statusText: 'Server error' });
    await settle();
    expect(fixture.nativeElement.textContent).toContain('Usage reader tokens could not be loaded');
    expect(byId('access-usage-reader-open')).toBeNull();
    const retry = fixture.componentInstance.load();
    http.expectOne(PATH).flush(null, { status: 403, statusText: 'Forbidden' });
    await retry;
    await settle();
    expect(byId('access-usage-reader-tokens-section')).toBeNull();
  });

  it('keeps a row on failed revocation and removes it once revocation succeeds', async () => {
    http.expectOne(PATH).flush([TOKEN]);
    await settle();
    const button = byId('access-usage-reader-revoke-reader-one')!;
    button.click();
    await Promise.resolve();
    fixture.detectChanges();
    expect(button.getAttribute('aria-busy')).toBe('true');
    http.expectOne(PATH + '/reader-one').flush({ message: 'Try again' }, { status: 500, statusText: 'Server error' });
    await settle();
    expect(byId('access-usage-reader-revoke-reader-one')).toBe(button);
    expect(fixture.nativeElement.textContent).toContain('Try again');
    button.click();
    await Promise.resolve();
    http.expectOne(PATH + '/reader-one').flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    expect(byId('access-usage-reader-revoke-reader-one')).toBeNull();
  });
});
