import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { ProductStateBadgeComponent } from './product-state-badge.component';
import {
  productStateDetail,
  productStateLabel,
  productStateTone,
  type ProductStateEnvironment,
  type ProductStateRelease,
  type ProductStateValue,
} from './product-state';

const release: ProductStateRelease = {
  id: 'rel-3',
  version: '2026.12.07.3',
  commitSha: '0acd12a517',
  createdAtUtc: '2026-12-07T13:40:00Z',
  productVersion: '0.9.5',
  productTag: 'v0.9.5',
  commitsAfterTag: 214,
};

function environment(overrides: Partial<ProductStateEnvironment>): ProductStateEnvironment {
  return { environmentId: 'production', name: 'Production', kind: 'production', state: 'not-deployed', planned: false, ...overrides };
}

function value(overrides: Partial<ProductStateValue>): ProductStateValue {
  return { state: 'on-develop', changedAfterRelease: false, environments: [], plannedNotDeployed: [], ...overrides };
}

describe('product state labels', () => {
  it('names the production environment and the product version of a live object', () => {
    const live = value({
      state: 'live',
      release,
      environments: [
        environment({ environmentId: 'stage', name: 'Staging', kind: 'staging', state: 'live', release }),
        environment({ state: 'live', release, sinceUtc: '2026-12-07T14:02:00Z' }),
      ],
    });

    expect(productStateLabel(live)).toBe('Live on Production · 0.9.5');
    expect(productStateTone(live)).toBe('success');
  });

  it('reads the other states compactly', () => {
    expect(productStateLabel(value({ state: 'released', release }))).toBe('Released · 0.9.5');
    expect(productStateLabel(value({}))).toBe('On develop');
    expect(productStateLabel(value({ state: 'planned' }))).toBe('Planned');
    expect(productStateLabel(value({ state: 'no-delivery' }))).toBe('No delivery');
    expect(productStateLabel(value({ state: 'unknown' }))).toBe('State unknown');
    const changed = value({ changedAfterRelease: true, release });
    expect(productStateLabel(changed)).toBe('Changed on develop, not released');
    expect(productStateTone(changed)).toBe('warning');
  });

  it('adds the live share of a document whose cards are mixed', () => {
    const counts = { planned: 1, onDevelop: 1, released: 0, live: 3, noDelivery: 1, unknown: 0 };
    expect(productStateLabel(value({ state: 'planned', counts }))).toBe('Planned · 3 of 5 live');
    expect(productStateLabel(value({ state: 'live', counts: { ...counts, planned: 0, onDevelop: 0 } })))
      .toBe('Live');
  });

  it('lists every environment, planned environments, counts, the last change and own files in the tooltip', () => {
    const detail = productStateDetail(value({
      changedAfterRelease: true,
      release,
      environments: [
        environment({ state: 'older', release, sinceUtc: '2026-12-07T14:02:00Z' }),
        environment({ environmentId: 'stage', name: 'Staging', kind: 'staging', state: 'not-deployed', planned: true }),
      ],
      plannedNotDeployed: ['Staging'],
      counts: { planned: 1, onDevelop: 0, released: 0, live: 2, noDelivery: 0, unknown: 0 },
      lastChange: { sha: '11de15e8b8d0a1', atUtc: '2026-12-08T08:30:00Z' },
      files: [value({ subject: 'docs/plan/index.html', state: 'live', release,
        environments: [environment({ state: 'live', release })] })],
    })).split('\n');

    expect(detail).toEqual([
      'Changed on develop, not released · 2 of 3 live',
      'Production: older version live since 2026-12-07 14:02 UTC · release 2026.12.07.3 = 0.9.5, 214 commits after v0.9.5',
      'Staging: not deployed (planned)',
      'Planned for Staging, not deployed yet',
      'Cards: 2 live, 1 planned',
      'Last change on develop 2026-12-08 08:30 UTC · 11de15e8',
      'index.html: Live on Production · 0.9.5',
    ]);
  });
});

describe('ProductStateBadgeComponent', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProductStateBadgeComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
  });

  it('renders the label on the shared status indicator and marks the state', () => {
    const fixture = TestBed.createComponent(ProductStateBadgeComponent);
    fixture.componentRef.setInput('value', value({ changedAfterRelease: true, release }));
    fixture.componentRef.setInput('testId', 'state');
    fixture.detectChanges();

    const indicator = fixture.nativeElement.querySelector('[data-testid="state"]') as HTMLElement;
    expect(indicator.textContent?.trim()).toBe('Changed on develop, not released');
    expect(indicator.dataset['tone']).toBe('warning');
    expect(indicator.getAttribute('tabindex')).toBe('0');
    const host = fixture.nativeElement.querySelector('sui-status-indicator') as HTMLElement;
    expect(host.dataset['productState']).toBe('on-develop');
    expect(host.dataset['changedAfterRelease']).toBe('true');
  });
});
