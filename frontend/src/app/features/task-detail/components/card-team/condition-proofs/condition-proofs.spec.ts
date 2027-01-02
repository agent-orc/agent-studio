import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { cardTeam, resolvedCardTeam } from '../testing/card-team-fixtures';
import { ConditionProofsComponent } from './condition-proofs';

it('shows condition, proof with its reference, and state, or why there is nothing', () => {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(ConditionProofsComponent);
  const host = fixture.nativeElement as HTMLElement;
  const row = (number: number) => host.querySelector(`[data-testid="condition-proof-${number}"]`)!.textContent!.replace(/\s+/g, ' ');
  fixture.componentRef.setInput('team', resolvedCardTeam());
  fixture.detectChanges();
  expect(row(4)).toMatch(/The guide names the time limit\. ?The chapter names 90 seconds\. docs\/operations\/runner\.md ?Proven/);
  expect(row(3)).toMatch(/In part ?Checked again/);

  fixture.componentRef.setInput('team', cardTeam({ conditions: { ...cardTeam().conditions, items: [] } }));
  fixture.detectChanges();
  expect(host.querySelector('[data-testid="condition-proofs-empty"]')!.textContent).toBe('The brief names no condition.');
});
