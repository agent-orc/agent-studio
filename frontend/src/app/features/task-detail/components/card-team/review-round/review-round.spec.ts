import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { CardReviewRound } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { resolvedCardTeam, reviewRound } from '../testing/card-team-fixtures';
import { ReviewRoundComponent } from './review-round';

describe('ReviewRoundComponent', () => {
  function show(round: CardReviewRound) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ReviewRoundComponent);
    for (const [name, value] of Object.entries({ info: { id: 'card-1' } as TaskInfo, team: resolvedCardTeam(), round })) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('describes each aspect and keeps the objection with its later check', () => {
    const host = show(resolvedCardTeam().rounds[2]);
    expect(host.querySelector('h2')!.textContent).toBe('Round 3 in words');
    expect(host.querySelector('[data-testid="review-aspect-documentation-impact"]')!.textContent).toContain('Taken over from an earlier round.');
    const box = host.querySelector('[data-testid="condition-objection-3"]')!.textContent!;
    expect(box).toContain('A restart during a review keeps the lease too.');
    expect(box).toContain('Objection, checked again');
  });

  it('shows no objection on an earlier round and a dash without a machine', () => {
    const host = show(reviewRound(1, { machine: null, aspects: [] }));
    expect(host.querySelector('.objections')).toBeNull();
    expect(host.textContent).toContain('machine –');
    expect(host.textContent).toContain('This round recorded no text.');
  });
});
