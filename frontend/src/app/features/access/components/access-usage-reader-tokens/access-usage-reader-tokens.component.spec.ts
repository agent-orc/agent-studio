import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AccessService } from '../../services/access.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { AccessUsageReaderTokensComponent } from './access-usage-reader-tokens.component';

describe('AccessUsageReaderTokensComponent', () => {
  const path = '/api/usage-reader-tokens';
  const secret = ['usr', 'new-token', 'one-time'].join('.');
  const existing = { id: 'existing', project: 'PROJ-001', name: 'Website usage', revokedAt: null };
  let fixture: ComponentFixture<AccessUsageReaderTokensComponent>;
  let http: HttpTestingController;
  let element: HTMLElement;
  let confirm: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    confirm = vi.fn(async () => true);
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
    element = fixture.nativeElement as HTMLElement;
    fixture.detectChanges();
    http.expectOne(path).flush([existing]);
    await settle();
  });

  afterEach(() => http.verify());

  const byId = <T extends HTMLElement = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`)!;
  const settle = async () => {
    await new Promise(resolve => setTimeout(resolve));
    fixture.detectChanges();
  };
  function enterName(name: string): void {
    const project = byId<HTMLSelectElement>('usage-reader-project');
    project.value = 'PROJ-002';
    project.dispatchEvent(new Event('change'));
    const input = byId<HTMLInputElement>('usage-reader-name');
    input.value = name;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  it('validates input, issues once, preserves existing row identity and clears the revealed secret', async () => {
    const row = byId('usage-reader-row-existing');
    const issue = byId<HTMLButtonElement>('usage-reader-issue');
    expect(issue.disabled).toBe(true);
    enterName('x'.repeat(81));
    expect(issue.disabled).toBe(true);
    enterName('  App usage  ');
    issue.click();
    fixture.detectChanges();
    expect(issue.getAttribute('aria-busy')).toBe('true');
    const request = http.expectOne(path);
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ project: 'PROJ-002', name: 'App usage' });
    request.flush({ token: { id: 'new', name: 'App usage', project: 'PROJ-002', revokedAt: null }, secret });
    await settle();
    expect(byId('usage-reader-row-existing')).toBe(row);
    expect(byId('access-usage-reader-issued-value').textContent).toBe(secret);
    expect(byId('usage-reader-row-new').textContent).toContain('App · PROJ-002');
    expect(JSON.stringify(fixture.componentInstance.tokens())).not.toContain(secret);
    byId<HTMLButtonElement>('access-usage-reader-issued-done').click();
    fixture.detectChanges();
    expect(fixture.componentInstance.created()).toBeNull();
    expect(element.textContent).not.toContain(secret);
    expect(fixture.componentInstance.project()).toBe('');
    expect(byId<HTMLSelectElement>('usage-reader-project').value).toBe('');
    const nextName = byId<HTMLInputElement>('usage-reader-name');
    nextName.value = 'Another token';
    nextName.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(byId<HTMLButtonElement>('usage-reader-issue').disabled).toBe(true);
  });

  it('retains the input after a refusal and permits retry', async () => {
    enterName('App usage');
    byId<HTMLButtonElement>('usage-reader-issue').click();
    http.expectOne(path).flush({ message: 'Project unavailable' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(element.querySelector('[role="alert"]')?.textContent).toContain('Project unavailable');
    expect(byId<HTMLInputElement>('usage-reader-name').value).toBe('App usage');
    expect(byId<HTMLButtonElement>('usage-reader-issue').disabled).toBe(false);
  });

  it('retains a token on cancelled or failed revocation and removes it after confirmation and success', async () => {
    confirm.mockResolvedValueOnce(false);
    byId<HTMLButtonElement>('usage-reader-revoke-existing').click();
    await settle();
    http.expectNone(`${path}/existing`);
    byId<HTMLButtonElement>('usage-reader-revoke-existing').click();
    await settle();
    const denied = http.expectOne(`${path}/existing`);
    expect(denied.request.method).toBe('DELETE');
    denied.flush({ message: 'Try again' }, { status: 500, statusText: 'Server error' });
    await settle();
    expect(byId('usage-reader-row-existing')).not.toBeNull();
    byId<HTMLButtonElement>('usage-reader-revoke-existing').click();
    await settle();
    http.expectOne(`${path}/existing`).flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    expect(byId('usage-reader-row-existing')).toBeNull();
  });
});
