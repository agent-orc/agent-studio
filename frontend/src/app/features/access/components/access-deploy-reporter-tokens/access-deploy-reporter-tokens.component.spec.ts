import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DEPLOY_REPORTER_TOKENS_PATH } from '../../models/deploy-reporter-token.model';
import { ACCESS_CLOCK } from '../../services/access-clock';
import { AccessService } from '../../services/access.service';
import { DeployReporterTokensService } from '../../services/deploy-reporter-tokens.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { reporterTokens } from '../../testing/deploy-reporter-fixtures';
import { AccessDeployReporterTokensComponent } from './access-deploy-reporter-tokens.component';

describe('AccessDeployReporterTokensComponent', () => {
  let fixture: ComponentFixture<AccessDeployReporterTokensComponent>;
  let element: HTMLElement;
  let http: HttpTestingController;
  let confirm: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    confirm = vi.fn(() => Promise.resolve(true));
    await TestBed.configureTestingModule({
      imports: [AccessDeployReporterTokensComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AccessService, useValue: fakeAccessService() },
        { provide: ConfirmDialogService, useValue: { confirm } },
        { provide: ACCESS_CLOCK, useValue: () => Date.parse('2026-12-16T12:00:00Z') },
      ],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
    const loaded = TestBed.inject(DeployReporterTokensService).load();
    http.expectOne(DEPLOY_REPORTER_TOKENS_PATH).flush(reporterTokens().map(token => {
      if (token.id === 'rpt_new') return { ...token, scopes: ['quick'] };
      if (token.id === 'rpt_old') return { ...token, scopes: ['future.scope'] };
      return token;
    }));
    await loaded;
    fixture = TestBed.createComponent(AccessDeployReporterTokensComponent);
    fixture.detectChanges();
    element = fixture.nativeElement as HTMLElement;
  });

  afterEach(() => http.verify());

  const rows = () => [...element.querySelectorAll('[data-testid^="access-deploy-reporter-token-rpt_"]')];
  const rowIds = () => rows().map(row => row.getAttribute('data-testid')!.replace('access-deploy-reporter-token-', ''));
  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;
  /** Lets the awaited confirmation resolve, so the request is sent. */
  const tick = () => new Promise(resolve => setTimeout(resolve));
  const settle = async () => {
    await tick();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  it('lists three unrevoked tokens newest first with creator, creation time and expiry', () => {
    expect(rowIds()).toEqual(['rpt_new', 'rpt_mid', 'rpt_old']);
    const newest = rows()[0].textContent!.replace(/\s+/g, ' ');
    expect(newest).toContain('prod chain');
    expect(newest).toContain('Created by First Owner');
    expect(newest).toContain('15 Dec 2026');
    expect(newest).toContain('30 Jun 2027');
    expect(rows()[1].textContent).toContain('Never');
    expect(rows()[2].textContent).toContain('(expired)');
  });

  it('shows the use of each token and preserves an unknown scope', () => {
    expect(rows().map(row => row.querySelector('[data-label="Use"]')?.textContent?.trim()))
      .toEqual(['Put quick changes live', 'Report deploys', 'future.scope']);
  });

  it('revokes after the confirmation with one DELETE and removes one row', async () => {
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-revoke-rpt_mid')!.click();
    await tick();
    expect(confirm).toHaveBeenCalledWith(expect.objectContaining({
      title: 'Revoke stage chain?', message: expect.stringContaining('can no longer report deploys'),
      confirmLabel: 'Revoke token', kind: 'danger',
    }));
    const request = http.expectOne(`${DEPLOY_REPORTER_TOKENS_PATH}/rpt_mid`);
    expect(request.request.method).toBe('DELETE');
    request.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    expect(rowIds()).toEqual(['rpt_new', 'rpt_old']);
  });

  it('sends nothing when the confirmation is cancelled', async () => {
    confirm.mockResolvedValueOnce(false);
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-revoke-rpt_new')!.click();
    await settle();
    expect(confirm).toHaveBeenCalledWith(expect.objectContaining({
      message: expect.stringContaining('No new quick change goes to Master through Studio until studio-quick has a new token.'),
    }));
    expect(confirm.mock.calls[0][0].message).toContain('A quick change that is already live stays live.');
    http.expectNone(`${DEPLOY_REPORTER_TOKENS_PATH}/rpt_new`);
    expect(rows()).toHaveLength(3);
  });

  it('removes the row of a token the server no longer knows', async () => {
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-revoke-rpt_old')!.click();
    await tick();
    http.expectOne(`${DEPLOY_REPORTER_TOKENS_PATH}/rpt_old`).flush(null, { status: 404, statusText: 'Not Found' });
    await settle();
    expect(rowIds()).toEqual(['rpt_new', 'rpt_mid']);
    expect(byTestId('access-deploy-reporter-token-revoke-error')).toBeNull();
  });

  it('keeps the row and shows the server message inline when the revoke fails', async () => {
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-revoke-rpt_new')!.click();
    await tick();
    http.expectOne(`${DEPLOY_REPORTER_TOKENS_PATH}/rpt_new`)
      .flush({ error: 'forbidden', message: 'Only the installation owner can revoke a token.' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(rows()).toHaveLength(3);
    expect(byTestId('access-deploy-reporter-token-revoke-error')?.textContent).toContain('Only the installation owner can revoke a token.');
  });
});
