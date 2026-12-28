import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AccessService } from '../../services/access.service';
import { OperatorApprovalsService } from '../../services/operator-approvals.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { operatorApproval } from '../../testing/approval-fixtures';
import { AccessOperatorApprovalsComponent } from './access-operator-approvals.component';

describe('AccessOperatorApprovalsComponent with OperatorApprovalsService', () => {
  const url = '/api/auth/iam/operator-approvals';
  const request = operatorApproval();
  let fixture: ComponentFixture<AccessOperatorApprovalsComponent>;
  let service: OperatorApprovalsService;
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      imports: [AccessOperatorApprovalsComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AccessService, useValue: fakeAccessService() },
      ],
    });
    service = TestBed.inject(OperatorApprovalsService);
    http = TestBed.inject(HttpTestingController);
    const load = service.load();
    http.expectOne({ url, method: 'GET' }).flush([request]);
    await load;
    fixture = TestBed.createComponent(AccessOperatorApprovalsComponent);
    fixture.detectChanges();
  });

  afterEach(() => http.verify());

  function getByTestId<T extends HTMLElement>(id: string): T {
    return fixture.nativeElement.querySelector(`[data-testid="${id}"]`) as T;
  }

  async function openDecision() {
    const note = getByTestId<HTMLInputElement>('access-approval-note-apr_wait');
    note.value = 'Duplicate confirmed';
    note.dispatchEvent(new Event('input'));
    const decide = vi.spyOn(service, 'decide');
    getByTestId<HTMLButtonElement>('access-approval-approve-apr_wait').click();
    fixture.detectChanges();
    const code = String(100_000 + Math.floor(Math.random() * 899_999));
    const input = getByTestId<HTMLInputElement>('access-approval-code');
    input.value = code;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    fixture.nativeElement.querySelector('app-owner-step-up button').click();
    const verify = http.expectOne({ url: '/api/v1/studio/auth/step-up', method: 'POST' });
    expect(verify.request.body).toEqual({ code, purpose: {
      action: 'operator-approval.decide', method: 'POST', path: `${url}/apr_wait/approve`, query: '', body: '{"note":"Duplicate confirmed"}',
    } });
    verify.flush({});
    const post = await vi.waitFor(() => http.expectOne({ url: `${url}/apr_wait/approve`, method: 'POST' }));
    expect(post.request.body).toEqual({ note: 'Duplicate confirmed' });
    return { post, note, completed: decide.mock.results[0].value };
  }

  it('keeps the refusal and note on the request after the list confirms it is still pending', async () => {
    const { post, note, completed } = await openDecision();
    post.flush({ message: 'Owner confirmation expired.' }, { status: 409, statusText: 'Conflict' });
    const read = await vi.waitFor(() => http.expectOne({ url, method: 'GET' }));
    read.flush([request]);
    await completed;
    fixture.detectChanges();

    const row = getByTestId('access-approval-apr_wait');
    expect(row.textContent).toContain('Owner confirmation expired.');
    expect(note.value).toBe('Duplicate confirmed');
    expect(getByTestId<HTMLButtonElement>('access-approval-approve-apr_wait').disabled).toBe(false);
  });

  it('guards direct duplicate decisions and retains the confirmed POST result if the read fails', async () => {
    const { post, completed } = await openDecision();
    // Call the service directly so a disabled DOM control cannot mask a missing service guard.
    expect(await service.decide('apr_wait', 'reject', '')).toBeNull();
    http.expectNone(`${url}/apr_wait/reject`);

    post.flush(operatorApproval({ state: 'approved', decisionNote: 'Duplicate confirmed' }));
    const read = await vi.waitFor(() => http.expectOne({ url, method: 'GET' }));
    read.flush({ message: 'List unavailable.' }, { status: 503, statusText: 'Unavailable' });
    await completed;
    fixture.detectChanges();

    expect(getByTestId('access-approval-apr_wait').dataset['state']).toBe('approved');
    expect(getByTestId('access-approval-error').textContent).toContain('List unavailable.');
    expect(await service.decide('apr_wait', 'approve', '')).toBeNull();
    http.expectNone(`${url}/apr_wait/approve`);
  });
});
