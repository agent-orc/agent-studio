import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { CardTeamView } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { cardTeam } from '../testing/card-team-fixtures';
import { TeamSaysComponent } from './team-says';

describe('TeamSaysComponent', () => {
  function show(team: CardTeamView) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(TeamSaysComponent);
    fixture.componentRef.setInput('info', { id: 'card-1', key: 'FIX-1' } as TaskInfo);
    fixture.componentRef.setInput('team', team);
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }
  const recommendation = (host: HTMLElement) => host.querySelector('[data-testid="team-says-recommendation"]')?.textContent ?? null;

  it('ends with the verdict of the review lead only when there is one', () => {
    expect(recommendation(show(cardTeam()).host)).toBe('Riley recommends: Accept');
    TestBed.resetTestingModule();
    expect(recommendation(show(cardTeam({ recommendation: { ...cardTeam().recommendation!, choice: 'reject' } })).host)).toBe('Riley recommends: Send back');
    TestBed.resetTestingModule();
    expect(recommendation(show(cardTeam({ recommendation: null })).host)).toBeNull();
  });

  it('opens the Team tab in the page and keeps the address for a new tab', () => {
    const { fixture, host } = show(cardTeam());
    let opened = 0;
    fixture.componentInstance.openTeam.subscribe(() => opened++);
    const link = host.querySelector<HTMLAnchorElement>('[data-testid="team-says-all"]')!;
    expect(link.getAttribute('href')).toBe('#/tasks/FIX-1/team');
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    const aside = new MouseEvent('click', { bubbles: true, cancelable: true, ctrlKey: true });
    link.addEventListener('click', event => event.preventDefault(), { once: true });
    link.dispatchEvent(aside);
    expect(opened).toBe(1);
  });
});
