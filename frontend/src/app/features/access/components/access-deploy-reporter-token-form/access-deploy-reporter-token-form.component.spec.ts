import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { DEPLOY_REPORTER_TOKENS_PATH } from '../../models/deploy-reporter-token.model';
import { AccessSelectionService } from '../../services/access-selection.service';
import { DeployReporterTokensService } from '../../services/deploy-reporter-tokens.service';
import { REPORTER_SECRET, reporterToken } from '../../testing/deploy-reporter-fixtures';
import { AccessDeployReporterTokenFormComponent } from './access-deploy-reporter-token-form.component';

describe('AccessDeployReporterTokenFormComponent', () => {
  let fixture: ComponentFixture<AccessDeployReporterTokenFormComponent>;
  let element: HTMLElement;
  let http: HttpTestingController;
  let selection: AccessSelectionService;
  let reporters: DeployReporterTokensService;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [AccessDeployReporterTokenFormComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), AccessSelectionService],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
    reporters = TestBed.inject(DeployReporterTokensService);
    selection = TestBed.inject(AccessSelectionService);
    selection.create('deploy-reporter-token');
    fixture = TestBed.createComponent(AccessDeployReporterTokenFormComponent);
    fixture.detectChanges();
    element = fixture.nativeElement as HTMLElement;
  });

  afterEach(() => http.verify());

  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;
  const settle = async () => {
    await new Promise(resolve => setTimeout(resolve));
    fixture.detectChanges();
  };
  function type(id: string, value: string): void {
    const input = byTestId<HTMLInputElement>(id)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  async function issue(): Promise<void> {
    type('access-deploy-reporter-token-name', '  prod chain  ');
    type('access-deploy-reporter-token-expiry', '2027-06-30');
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-issue')!.click();
    const request = http.expectOne(DEPLOY_REPORTER_TOKENS_PATH);
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ name: 'prod chain', expiresAt: '2027-06-30T23:59:59.000Z' });
    request.flush({ token: reporterToken({ id: 'rpt_new', name: 'prod chain', expiresAt: '2027-06-30T23:59:59Z' }), secret: REPORTER_SECRET });
    await settle();
  }

  it('requires a name of at most 80 characters before it issues', () => {
    expect(byTestId<HTMLButtonElement>('access-deploy-reporter-token-issue')!.disabled).toBe(true);
    type('access-deploy-reporter-token-name', 'x'.repeat(81));
    expect(byTestId('access-deploy-reporter-token-missing')?.textContent).toContain('at most 80 characters');
    expect(byTestId<HTMLButtonElement>('access-deploy-reporter-token-issue')!.disabled).toBe(true);
    type('access-deploy-reporter-token-name', 'x'.repeat(80));
    expect(byTestId<HTMLButtonElement>('access-deploy-reporter-token-issue')!.disabled).toBe(false);
  });

  it('shows the new secret exactly once with a copy button and lists the token without its secret', async () => {
    await issue();
    expect(element.querySelectorAll('[data-testid="access-deploy-reporter-token-issued"]')).toHaveLength(1);
    expect(byTestId('access-deploy-reporter-token-issued-value')?.textContent).toBe(REPORTER_SECRET);
    expect(byTestId('access-deploy-reporter-token-issued')?.textContent).toContain('This secret is shown only now.');
    expect(byTestId('access-deploy-reporter-token-issued-copy')?.textContent).toContain('Copy secret');
    expect(element.textContent!.split(REPORTER_SECRET)).toHaveLength(2);
    expect(reporters.tokens().map(token => token.id)).toEqual(['rpt_new']);
    expect(JSON.stringify(reporters.tokens())).not.toContain(REPORTER_SECRET);
  });

  it('drops the secret from state when the reveal is closed', async () => {
    await issue();
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-issued-done')!.click();
    fixture.detectChanges();
    expect(fixture.componentInstance.created()).toBeNull();
    expect(element.textContent).not.toContain(REPORTER_SECRET);
    expect(selection.selection()).toBeNull();
  });

  it('drops the secret from state when the form is unmounted', async () => {
    await issue();
    const component = fixture.componentInstance;
    fixture.destroy();
    expect(component.created()).toBeNull();
  });

  it('shows the server refusal inline and keeps the input', async () => {
    type('access-deploy-reporter-token-name', 'prod chain');
    type('access-deploy-reporter-token-expiry', '2027-06-30');
    byTestId<HTMLButtonElement>('access-deploy-reporter-token-issue')!.click();
    http.expectOne(DEPLOY_REPORTER_TOKENS_PATH)
      .flush({ error: 'invalid-expiry', message: 'Token expiry must be in the future.' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(byTestId('access-deploy-reporter-token-error')?.textContent).toContain('Token expiry must be in the future.');
    expect(byTestId<HTMLInputElement>('access-deploy-reporter-token-name')!.value).toBe('prod chain');
    expect(byTestId<HTMLInputElement>('access-deploy-reporter-token-expiry')!.value).toBe('2027-06-30');
    expect(byTestId('access-deploy-reporter-token-issued')).toBeNull();
  });
});
