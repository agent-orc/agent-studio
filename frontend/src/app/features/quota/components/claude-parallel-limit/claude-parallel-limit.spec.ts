import { beforeEach, describe, expect, it } from 'vitest';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { ClaudeParallelLimitComponent } from './claude-parallel-limit';
import type { ClaudeParallelLimit } from '../../services/quota-api.service';

const URL = '/api/cli/quota/claude-parallel-limit';
const status = (over: Partial<ClaudeParallelLimit> = {}): ClaudeParallelLimit =>
  ({ limit: 6, activeAttempts: 4, defaultLimit: 6, minLimit: 1, maxLimit: 40, canChange: true, ...over });

describe('ClaudeParallelLimitComponent (AGT-5482)', () => {
  let fixture: ComponentFixture<ClaudeParallelLimitComponent>;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [ClaudeParallelLimitComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(ClaudeParallelLimitComponent);
  });

  const text = (id: string) => fixture.nativeElement.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
  const control = <T extends HTMLElement>(id: string): T => fixture.nativeElement.querySelector(`[data-testid="${id}"]`);
  const enter = async (value: string) => {
    const field = control<HTMLInputElement>('claude-limit-value');
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const click = async (id: string) => {
    control(id).click();
    await fixture.whenStable();
  };
  const load = async (value: ClaudeParallelLimit) => {
    http.expectOne(URL).flush(value);
    await fixture.whenStable();
  };

  it('shows the value in force and the count, and saves a new value', async () => {
    await load(status());
    expect([text('claude-limit-in-force'), text('claude-limit-active')]).toEqual(['6', '4']);

    await enter('12');
    await click('claude-limit-save');
    const put = http.expectOne({ method: 'PUT', url: URL });
    expect(put.request.body).toEqual({ limit: 12 });
    put.flush(status({ limit: 12 }));
    await fixture.whenStable();
    expect(text('claude-limit-in-force')).toBe('12');
  });

  it('sends null only for "No shared limit"; an empty field is refused without a request', async () => {
    await load(status());
    await enter('');
    await click('claude-limit-save');
    http.expectNone({ method: 'PUT', url: URL });
    await fixture.whenStable();
    expect(text('claude-limit-error')).toContain('from 1 to 40');

    await click('claude-limit-unlimited');
    await click('claude-limit-save');
    const put = http.expectOne({ method: 'PUT', url: URL });
    expect(put.request.body).toEqual({ limit: null });
    put.flush(status({ limit: null }));
    await fixture.whenStable();
    expect(text('claude-limit-in-force')).toBe('No shared limit');
  });

  it('keeps a refused value in the field across a background read, and the old value in force', async () => {
    await load(status());
    await enter('41');
    await click('claude-limit-save');
    http.expectOne({ method: 'PUT', url: URL })
      .flush({ error: 'The shared limit must be a whole number from 1 to 40.' }, { status: 400, statusText: 'Bad Request' });
    fixture.componentInstance.refresh();
    await load(status({ activeAttempts: 5 }));

    expect(text('claude-limit-error')).toContain('from 1 to 40');
    expect([text('claude-limit-in-force'), text('claude-limit-active')]).toEqual(['6', '5']);
    expect(control<HTMLInputElement>('claude-limit-value').value).toBe('41');
  });

  it('says why the limit could not be read and recovers with the next read', async () => {
    http.expectOne(URL).flush({ error: 'The policy file is unreadable.' }, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(text('claude-limit-load-error')).toBe('The policy file is unreadable.');
    expect(control('claude-limit-save')).toBeNull();

    fixture.componentInstance.refresh();
    await load(status());
    expect(control('claude-limit-load-error')).toBeNull();
    expect(text('claude-limit-in-force')).toBe('6');
  });

  it('locks the form for a session without the right', async () => {
    await load(status({ canChange: false }));
    expect(fixture.nativeElement.querySelector('[data-testid="claude-limit-save"]').disabled).toBe(true);
    expect(text('claude-limit-read-only')).toContain('right to change usage caps');
  });
});
