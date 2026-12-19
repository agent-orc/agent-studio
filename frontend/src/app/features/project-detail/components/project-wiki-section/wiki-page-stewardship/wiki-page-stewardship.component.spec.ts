import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { ProductStateValue } from '@studio/ui';
import type { WikiPageStewardship } from '../../../../../models/project-docs.model';
import { WikiPageStewardshipComponent } from './wiki-page-stewardship.component';

const guide: WikiPageStewardship = {
  kind: 'guide',
  kindSource: 'folder-rule',
  owner: 'operations-warden',
  ownerTitle: 'Operations warden',
  ownerSource: 'sidecar',
  contributors: ['historian'],
};

const changed: ProductStateValue = {
  state: 'on-develop',
  changedAfterRelease: true,
  environments: [],
  plannedNotDeployed: [],
};

async function render(
  stewardship: WikiPageStewardship | null,
  productState: ProductStateValue | null,
  compact = false,
): Promise<HTMLElement> {
  await TestBed.configureTestingModule({ imports: [WikiPageStewardshipComponent] }).compileComponents();
  const fixture = TestBed.createComponent(WikiPageStewardshipComponent);
  fixture.componentRef.setInput('stewardship', stewardship);
  fixture.componentRef.setInput('productState', productState);
  fixture.componentRef.setInput('compact', compact);
  fixture.componentRef.setInput('testId', 'page');
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('WikiPageStewardshipComponent (AGT-4786)', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('shows the kind chip, the owner team member and the product state badge in the page header', async () => {
    const host = await render(guide, changed);
    expect(host.querySelector('[data-testid="page-kind"]')?.textContent?.trim()).toBe('Guide');
    expect(host.querySelector('[data-testid="page-owner"]')?.textContent).toContain('Operations warden');
    expect(host.querySelector('[data-testid="page-state"]')?.textContent).toContain('Changed on develop, not released');
  });

  it('renders the owner as a team member glyph and the state as a toned dot in compact rows', async () => {
    const host = await render(guide, changed, true);
    const owner = host.querySelector('[data-testid="page-owner"]');
    expect(owner?.getAttribute('aria-label')).toBe('Owner Operations warden');
    const dot = host.querySelector('[data-testid="page-state"]');
    expect(dot?.getAttribute('aria-label')).toBe('Changed on develop, not released');
    expect(dot?.getAttribute('data-tone')).toBe('warning');
    expect(dot?.textContent?.trim()).toBe('');
  });

  it('renders nothing for an unset kind, no owner and an unknown state', async () => {
    const host = await render(
      { kind: null, kindSource: null, owner: null, ownerSource: null, contributors: [] },
      { ...changed, state: 'unknown', changedAfterRelease: false });
    expect(host.querySelector('[data-testid="page"]')).toBeNull();
  });
});
