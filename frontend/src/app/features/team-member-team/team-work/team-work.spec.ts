import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import { TeamWorkComponent } from './team-work';

const answer = (today: number) => ({
  team: { state: 'working', permission: 'valid', canRenew: true, members: 1, workingMembers: 1 },
  goals: [], members: [], activity: [], next: [], today, proposalsOpen: 0, week: { used: 1, limit: 4 },
});

describe('TeamWorkComponent', () => {
  const contexts = signal(0);
  let reconnected: () => void = vi.fn();

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(),
      { provide: JobsHubClient, useValue: { orchestratorContextsRevision: contexts, workbenchCatalogueRevision: signal(0),
        onReconnected: (run: () => void) => { reconnected = run; return vi.fn(); } } }] });
  });
  afterEach(() => vi.useRealTimers());

  function render() {
    const fixture = TestBed.createComponent(TeamWorkComponent);
    fixture.componentRef.setInput('workspaceId', 'one');
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    return { fixture, http, find: (id: string) => root.querySelector(`[data-testid="${id}"]`),
      request: (workspace = 'one') => http.expectOne(`/api/workspaces/${workspace}/team-members/brief?view=work`) };
  }

  it('shows placeholders, then the answer, and reads again after a push and a reconnect', () => {
    const { fixture, http, find, request } = render();
    expect(find('work-loading')).not.toBeNull();
    expect(find('work-today')).toBeNull();
    request().flush(answer(3));
    fixture.detectChanges();
    expect(find('work-today')?.textContent).toContain('3');

    contexts.update(value => value + 1);
    fixture.detectChanges();
    contexts.update(value => value + 1);
    fixture.detectChanges();
    vi.advanceTimersByTime(1_000);
    request().flush(answer(4));
    reconnected();
    request().flush(answer(5));
    fixture.detectChanges();
    expect(find('work-today')?.textContent).toContain('5');
    http.verify();
  });

  it('keeps the earlier answer when a refresh fails and says so', () => {
    const { fixture, find, request } = render();
    request().flush(answer(3));
    fixture.componentRef.setInput('refresh', 1);
    fixture.detectChanges();
    request().flush({}, { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    expect(find('work-failed')?.textContent).toContain('could not be refreshed');
    expect(find('work-today')?.textContent).toContain('3');
  });

  it('never shows one team under the name of another', () => {
    const { fixture, find, request } = render();
    const first = request();
    fixture.componentRef.setInput('workspaceId', 'two');
    fixture.detectChanges();
    expect(first.cancelled).toBe(true);
    expect(find('work-loading')).not.toBeNull();
    request('two').flush(answer(7));
    fixture.detectChanges();
    expect(find('work-today')?.textContent).toContain('7');
  });
});
