import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { CardReviewRound } from '../../../../../models/card-team.model';
import { cardTeam, reviewRound } from '../testing/card-team-fixtures';
import { ReviewChecksComponent } from './review-checks';

describe('ReviewChecksComponent', () => {
  function show(rounds: CardReviewRound[], selected: string | null = null) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(ReviewChecksComponent);
    fixture.componentRef.setInput('rounds', rounds);
    fixture.componentRef.setInput('selected', selected);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    return { fixture, host, get: (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`) };
  }
  const cells = (row: HTMLElement) => [...row.querySelectorAll('[role="img"]')].map(cell => cell.getAttribute('aria-label'));

  it('has one column per round and a word for each symbol', () => {
    const { fixture, get } = show(cardTeam().rounds, 'rev_3');
    expect(cells(get('review-check-requirements')!)).toEqual(['Failed', 'Passed', 'Has a remark']);
    expect(cells(get('review-check-look')!)).toEqual(['Not checked', 'Not checked', 'Passed']);
    expect(get('review-round-3')!.getAttribute('aria-pressed')).toBe('true');
    const chosen: string[] = [];
    fixture.componentInstance.chosen.subscribe(id => chosen.push(id));
    get('review-round-1')!.click();
    expect(chosen).toEqual(['rev_1']);
  });

  it('shows the last six rounds until the person asks for all', () => {
    const { fixture, host, get } = show(Array.from({ length: 8 }, (_, index) => reviewRound(index + 1)));
    const columns = () => host.querySelectorAll('.round').length;
    expect(columns()).toBe(6);
    expect(get('review-round-2')).toBeNull();
    get('review-checks-all')!.click();
    fixture.detectChanges();
    expect(columns()).toBe(8);
    expect(get('review-checks-all')).toBeNull();
  });

  it('says that no review ran', () => {
    expect(show([]).get('review-checks-empty')!.textContent).toBe('No review has checked this card yet.');
  });
});
