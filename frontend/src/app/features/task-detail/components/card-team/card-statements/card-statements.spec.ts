import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { CardStatement } from '../../../../../models/card-team.model';
import { cardTeam } from '../testing/card-team-fixtures';
import { CardStatementsComponent } from './card-statements';

describe('CardStatementsComponent', () => {
  function show(statements: CardStatement[]) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(CardStatementsComponent);
    fixture.componentRef.setInput('statements', statements);
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  it('shows who speaks, the state, the source with its time, and asks that member', () => {
    const { fixture, host } = show(cardTeam().statements);
    const quality = host.querySelector('[data-testid="card-statement-quality-lead"]')!;
    expect(quality.textContent).toContain('Quinn, Quality lead');
    expect(quality.querySelector('[data-testid="card-statement-state"]')!.textContent!.trim()).toBe('Fits, one objection');
    expect(quality.textContent!.replace(/\s+/g, ' ')).toMatch(/Source: Review round 3, Requirements and Look, 28 Dec, \d\d:\d\d/);
    const asked: string[] = [];
    fixture.componentInstance.ask.subscribe(id => asked.push(id));
    quality.querySelector<HTMLButtonElement>('[data-testid="card-statement-ask"]')!.click();
    expect(asked).toEqual(['quinn']);
  });

  it('says why a project without these roles has no statement', () => {
    const { host } = show([]);
    expect(host.querySelector('[data-testid="card-statements-empty"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="card-statements-note"]')).toBeNull();
  });
});
