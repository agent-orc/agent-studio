import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { StepUpDialogComponent } from '../../../../components/step-up-dialog/step-up-dialog';
import { sessionSecurityInterceptor } from '../../../../services/session-security.interceptor';
import { AccessSelectionService } from '../../services/access-selection.service';
import { AccessService } from '../../services/access.service';
import { accessOverview } from '../../testing/access-fixtures';
import { AccessApiTokenFormComponent } from './access-api-token-form.component';

/** AGT-5465: the form, the real service and the dialog as the Access page renders them. */
describe('creating an API token asks for the second factor in place', () => {
  let fixture: ComponentFixture<AccessApiTokenFormComponent>;
  let dialog: ComponentFixture<StepUpDialogComponent>;
  let access: AccessService;
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      imports: [AccessApiTokenFormComponent, StepUpDialogComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(withInterceptors([sessionSecurityInterceptor])),
        provideHttpClientTesting(), AccessSelectionService],
    });
    access = TestBed.inject(AccessService);
    http = TestBed.inject(HttpTestingController);
    access.overview.set(accessOverview());
    access.projects.set([{ id: 'PROJ-001', displayName: 'Website' }, { id: 'PROJ-002', displayName: 'Mobile App' }]);
    access.state.set('ready');
    // The last created root stays in the document, and the dialog brings its own portal.
    dialog = TestBed.createComponent(StepUpDialogComponent);
    fixture = TestBed.createComponent(AccessApiTokenFormComponent);
    await settled();
  });
  afterEach(() => { dialog.destroy(); fixture.destroy(); http.verify(); });

  const settled = () => Promise.all([fixture.whenStable(), dialog.whenStable()]);

  // The dialog renders in a portal on the body.
  const find = <T extends HTMLElement = HTMLElement>(id: string) => document.querySelector(`[data-testid="${id}"]`) as T | null;
  const click = async (id: string) => { find(id)!.click(); await settled(); };
  const type = async (id: string, value: string) => {
    const input = find<HTMLInputElement>(id)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await settled();
  };
  const answer = async (request: TestRequest, body: object, status = 200) => {
    request.flush(body, { status, statusText: status === 200 ? 'OK' : 'Forbidden' });
    await new Promise(resolve => setTimeout(resolve));
    await settled();
  };
  const refuse = () => answer(http.expectOne('/api/auth/api-tokens'), { error: 'step-up-required', message: 'Verify first.' }, 403);

  async function fillAndCreate(): Promise<void> {
    await type('access-api-token-name', 'nightly report');
    await click('access-api-token-role-viewer');
    await click('access-api-token-all-projects');
    await click('access-api-token-project-PROJ-002');
    await click('access-api-token-create');
  }

  it('keeps name, role and projects when the dialog is closed', async () => {
    await fillAndCreate();
    await refuse();
    expect(find('step-up-dialog')).not.toBeNull();
    expect(find('step-up-action')?.textContent)
      .toBe('You confirm: create the API token nightly report with the role Viewer for Mobile App.');

    await click('step-up-dialog-cancel');
    expect(find('step-up-dialog')).toBeNull();
    expect(find<HTMLInputElement>('access-api-token-name')!.value).toBe('nightly report');
    expect(find<HTMLInputElement>('access-api-token-role-viewer')!.checked).toBe(true);
    expect(find<HTMLInputElement>('access-api-token-all-projects')!.checked).toBe(false);
    expect(find<HTMLInputElement>('access-api-token-project-PROJ-002')!.checked).toBe(true);
    expect(find<HTMLInputElement>('access-api-token-project-PROJ-001')!.checked).toBe(false);
    expect(find<HTMLButtonElement>('access-api-token-create')!.disabled).toBe(false);
    expect([access.state(), access.error(), access.busy()]).toEqual(['ready', null, false]);
  });

  it('sends the confirmed request again unchanged and shows the token', async () => {
    await fillAndCreate();
    const refused = http.expectOne('/api/auth/api-tokens');
    const body = refused.request.body;
    await answer(refused, { error: 'step-up-required' }, 403);
    await type('step-up-dialog-code', '123456');
    find('step-up-dialog-code')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    const verification = http.expectOne(request => request.url.endsWith('/auth/step-up'));
    expect(verification.request.body.purpose).toEqual({ action: 'api-token.create', method: 'POST', path: '/api/auth/api-tokens', query: '',
      body: JSON.stringify(body) });
    await answer(verification, {});
    expect(find('step-up-dialog')).toBeNull();

    const sent = http.expectOne('/api/auth/api-tokens');
    expect(sent.request.body).toEqual(body);
    const secret = ['api', 'tok', 'once'].join('.');
    await answer(sent, { token: { id: 'tok', name: 'nightly report', expiresAt: body.expiresAt }, secret });
    http.match(() => true).forEach(request => request.flush(request.request.url === '/api/auth/iam' ? accessOverview() : []));
    await new Promise(resolve => setTimeout(resolve));
    await settled();
    expect(find('access-api-token-issued-value')?.textContent).toBe(secret);
  });
});
