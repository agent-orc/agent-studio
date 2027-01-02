import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { cardTeam } from '../card-team/testing/card-team-fixtures';
import { ShortBriefComponent } from './short-brief.component';

it('gives each line of "Accepted when" its state only while the conditions are the same', () => {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(ShortBriefComponent);
  const items = cardTeam().conditions.items;
  const states = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('[data-testid="condition-state"]')].map(item => item.textContent!.trim());
  fixture.componentRef.setInput('brief', { goal: 'Keep the lease.', built: [], accepted: items.map(item => item.text), leftOut: [], source: 'brief', writtenAt: '' });
  fixture.detectChanges();
  expect(states()).toEqual([]);
  fixture.componentRef.setInput('conditions', items);
  fixture.detectChanges();
  expect(states()).toEqual(['Proven', 'Proven', 'In part', 'Proven']);
  fixture.componentRef.setInput('conditions', items.slice(1));
  fixture.detectChanges();
  expect(states()).toEqual([]);
});
