import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { CardTeamView } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { cardTeam, oldCardTeam, resolvedCardTeam } from '../testing/card-team-fixtures';
import { AcceptedWhenComponent } from './accepted-when';

describe('AcceptedWhenComponent', () => {
  function show(team: CardTeamView) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(AcceptedWhenComponent);
    fixture.componentRef.setInput('info', { id: 'card 1', projectName: 'a b' } as TaskInfo);
    fixture.componentRef.setInput('team', team);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    return { fixture, host, get: <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`) };
  }
  const states = (host: HTMLElement) => [...host.querySelectorAll('[data-testid="condition-state"]')].map(item => item.textContent!.trim());

  it('shows the state and the proof of each condition and the objection below its row', () => {
    const { host, get } = show(cardTeam());
    expect(states(host)).toEqual(['Proven', 'Proven', 'In part', 'Proven']);
    expect(get('accepted-when-note')!.textContent).toBe('3 of 4 proven');
    expect(get('accepted-when-3')!.contains(get('condition-objection-3'))).toBe(true);
    expect(host.querySelectorAll('.objection')).toHaveLength(1);
  });

  it('keeps the words of the review beside the later check', () => {
    const { host, get } = show(resolvedCardTeam());
    const box = get('condition-objection-3')!;
    expect(states(host)[2]).toBe('In part');
    expect(box.textContent).toContain('Objection, checked again');
    expect(box.textContent).toContain('Review round 3, In part: The test covers a restart during a build');
    expect(get('condition-check')!.textContent).toMatch(/Sam, 28 Dec, \d\d:\d\d: Seen on the test host/);
    expect(get('condition-check-open')).toBeNull();
  });

  it('says "Not recorded" for an old card', () => {
    const { host, get } = show(oldCardTeam());
    expect(states(host)).toEqual(Array(4).fill('Not recorded'));
    expect(get('accepted-when-note')!.textContent).toBe('The last review did not record them');
  });

  it('offers the answer only with the right to accept', () => {
    expect(show(cardTeam({ mayCheck: false })).get('condition-check-open')).toBeNull();
  });

  it('stores the answer with the review it is about, and keeps the text when the server refuses', () => {
    const { fixture, get } = show(cardTeam());
    const http = TestBed.inject(HttpTestingController);
    let checked = 0;
    fixture.componentInstance.checked.subscribe(() => checked++);
    get('condition-check-open')!.click();
    fixture.detectChanges();
    const field = get<HTMLTextAreaElement>('condition-check-reason')!;
    expect(get<HTMLButtonElement>('condition-check-save')!.disabled).toBe(true);
    field.value = ' Seen on the host. ';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    const save = () => { get('condition-check-save')!.click(); return http.expectOne('/api/tasks/card%201/conditions/check?project=a%20b'); };

    save().flush({ error: 'A newer review answered the conditions.' }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(get('condition-objection-3')!.querySelector('[role="alert"]')!.textContent).toBe('A newer review answered the conditions.');
    expect(get<HTMLTextAreaElement>('condition-check-reason')!.value).toBe(' Seen on the host. ');

    const request = save();
    expect(request.request.body).toEqual({ attemptId: 'rev_3', number: 3, reason: 'Seen on the host.' });
    request.flush(resolvedCardTeam().conditions);
    fixture.detectChanges();
    expect(checked).toBe(1);
    expect(get('condition-check-reason')).toBeNull();
  });
});
