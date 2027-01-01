import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { FIXTURE_PREVIOUS_WALK, FIXTURE_WALK, fixtureDesignWalks } from '../testing/design-walk-fixtures';
import { DesignWalkEntryComponent } from './design-walk-entry';

describe('DesignWalkEntryComponent (AGT-5057)', () => {
  function render(index: number): HTMLElement {
    TestBed.configureTestingModule({ imports: [DesignWalkEntryComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(DesignWalkEntryComponent);
    fixture.componentRef.setInput('walk', fixtureDesignWalks()[index]);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }
  const all = (root: ParentNode, id: string) => Array.from(root.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const text = (root: ParentNode, id: string) => all(root, id)[0]?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

  it('shows the week, counts by kind and rule, and one before-and-after pair per finding', () => {
    const root = render(0);
    expect(text(root, 'design-walk-week')).toBe('2026-W50');
    expect(text(root, 'design-walk-title')).toBe('Design walk · Week 50 · 11 Dec 2026');
    expect(text(root, 'design-walk-state')).toContain('3 findings');
    expect(text(root, 'design-walk-previous')).toBe('Compared with the walk of 4 Dec 2026');
    const [kind] = all(root, 'design-walk-kind');
    expect(kind.querySelector('.studio-label')!.textContent!.trim()).toBe('Soft rules');
    expect(kind.querySelector('.walk__number')!.textContent!.trim()).toBe('3');
    expect(all(root, 'design-walk-rule').map(rule => rule.getAttribute('data-rule'))).toEqual(['DR-13', 'DR-20', 'DR-24']);
    expect(all(root, 'design-walk-rule-change').map(change => change.textContent!.trim())).toEqual(['+1', '±0', '−2']);

    const findings = all(root, 'design-walk-finding');
    expect(findings).toHaveLength(3);
    const [light] = findings;
    expect(light.querySelector('[data-testid="design-walk-before"] img')!.getAttribute('src'))
      .toBe(`/fixture-walks/${FIXTURE_PREVIOUS_WALK}/overview-light.png`);
    expect(light.querySelector('[data-testid="design-walk-after"] img')!.getAttribute('src'))
      .toBe(`/fixture-walks/${FIXTURE_WALK}/overview-light.png`);
    expect(findings[2].querySelector('[data-testid="design-walk-before"]')!.textContent).toContain('No capture from an earlier walk');
  });

  it('lists the proposed cards with their key, state indicator and lane', () => {
    const root = render(0);
    const cards = all(root, 'design-walk-card');
    expect(cards.map(card => card.getAttribute('data-item'))).toEqual(['TMI-41', 'TMI-42']);
    expect(cards[0].querySelector('[data-testid="design-walk-card-key"]')!.getAttribute('href')).toBe('#/tasks/DEMO-118');
    expect(text(cards[0], 'design-walk-card-state')).toContain('Card open');
    expect(text(cards[0], 'design-walk-card-lane')).toBe('In Progress');
    expect(cards[0].querySelector('[data-lane-tone]')!.getAttribute('data-lane-tone')).toBe('progress');
    expect(text(cards[1], 'design-walk-card-state')).toContain('Waits for the team lead');
    expect(all(cards[1], 'design-walk-card-key')).toHaveLength(0);
    expect(all(cards[1], 'design-walk-card-lane')).toHaveLength(0);
  });

  it('names a first walk', () => {
    const root = render(1);
    expect(text(root, 'design-walk-previous')).toBe('First walk, no earlier capture to compare');
    expect(text(all(root, 'design-walk-card')[0], 'design-walk-card-state')).toContain('Card done');
  });
});
