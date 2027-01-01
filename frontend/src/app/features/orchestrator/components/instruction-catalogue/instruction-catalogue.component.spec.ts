import { studioHint } from '../../../../../testing/studio-hint';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import {
  InstructionCatalogResponse,
  InstructionCatalogService,
} from '../../../../services/instruction-catalog.service';
import { InstructionCatalogueComponent, UNOWNED } from './instruction-catalogue.component';
import { CATALOG, CHANGED_ON_DEVELOP, LIVE_ON_PROD } from './testing/instruction-fixtures';
import { instructionStateLines } from './instruction-product-state';

async function mount(catalog: InstructionCatalogResponse = CATALOG, projectName: string | null = null, workspaceInstructions = false) {
  await TestBed.configureTestingModule({
    imports: [InstructionCatalogueComponent],
    providers: [
      provideZonelessChangeDetection(),
      { provide: InstructionCatalogService, useValue: { catalog: () => Promise.resolve(catalog) } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(InstructionCatalogueComponent);
  fixture.componentRef.setInput('projectName', projectName);
  fixture.componentRef.setInput('workspaceInstructions', workspaceInstructions);
  fixture.detectChanges();
  for (let i = 0; i < 4; i++) await Promise.resolve();
  fixture.detectChanges();
  return fixture;
}

function rowIds(host: HTMLElement): string[] {
  return Array.from(host.querySelectorAll('tbody tr[data-testid]'))
    .map(row => row.getAttribute('data-testid')!.replace('instruction-row-', ''));
}

describe('InstructionCatalogueComponent', () => {
  it('lists all four types with owner, release and override labels', async () => {
    const fixture = await mount();
    const host = fixture.nativeElement as HTMLElement;

    expect(rowIds(host)).toEqual(CATALOG.items.map(entry => entry.id));
    expect(host.querySelector('[data-testid="instruction-owner-charter:quality-lead"]')?.textContent).toContain('Quality lead');
    expect(host.querySelector('[data-testid="instruction-row-prompt:code-review-step.md"]')?.textContent).toContain('in v0.9.5');
    expect(host.querySelector('[data-testid="instruction-row-prompt-override:project:Alpha:aspect-code-quality"]')?.textContent)
      .toContain('Override in Alpha · aspect-code-quality');
    expect(host.querySelector('[data-testid="instruction-owner-prompt-override:project:Beta:aspect-code-quality"]')?.textContent)
      .toContain('Unowned');
    // Without a Studio source project the catalogue carries no product state: no column, no filter.
    expect(host.querySelector('[data-testid="instruction-filter-product-state"]')).toBeNull();
    expect(host.textContent).not.toContain('Product state');
  });

  it('filters by type and by owner, including unowned', async () => {
    const fixture = await mount();
    const host = fixture.nativeElement as HTMLElement;
    const component = fixture.componentInstance;

    component.typeFilter.set('prompt');
    component.setOwner('quality-lead');
    fixture.detectChanges();
    expect(rowIds(host)).toEqual(['prompt:code-review-step.md', 'prompt-override:project:Alpha:aspect-code-quality']);

    component.typeFilter.set('all');
    component.setOwner(UNOWNED);
    fixture.detectChanges();
    expect(rowIds(host)).toEqual(['prompt-override:project:Beta:aspect-code-quality']);
    expect(host.querySelector('[data-testid="instruction-visible-count"]')?.textContent).toContain('1 of 6');
  });

  it('shows known revisions and leaves the version and telemetry empty for an unversioned override', async () => {
    const catalogue: InstructionCatalogResponse = {
      ...CATALOG,
      items: CATALOG.items.map(item => item.type === 'charter' ? { ...item, revision: '2026.12.5' } : item),
    };
    const fixture = await mount(catalogue, null, true);
    const host = fixture.nativeElement as HTMLElement;
    const version = (id: string) => host.querySelector(
      `[data-testid="instruction-row-${id}"] [data-testid="instruction-version"]`
    )?.textContent?.trim();
    expect(version('prompt:code-review-step.md')).toBe('aaaaaaa');
    expect(version('charter:quality-lead')).toBe('2026.12.5');
    expect(version('prompt-override:project:Alpha:aspect-code-quality')).toBe('');
    expect(host.querySelector('[data-testid="instruction-renders"]')?.textContent?.trim()).toBe('');
  });

  it('fills the version column from the catalogue version without Git history and shows no history notice', async () => {
    const withoutGit: InstructionCatalogResponse = {
      ...CATALOG,
      history: { state: 'unavailable', refreshedAt: null, reason: 'The installation has no Git checkout of the product source.', releasesKnown: false },
      items: CATALOG.items.map(item => ({
        ...item,
        lastChange: null,
        version: item.id === 'prompt:code-review-step.md' ? { label: 'v3', id: 'sha256:' + 'b'.repeat(64), source: 'kept' as const }
          : item.type === 'skill' ? { label: 'c0ffee1', id: 'sha256:c0ffee1' + '0'.repeat(57), source: 'digest' as const }
          : null,
      })),
    };
    const fixture = await mount(withoutGit, null, true);
    const host = fixture.nativeElement as HTMLElement;
    const headers = [...host.querySelectorAll('thead th')].map(cell => cell.textContent?.trim());
    expect(headers).toEqual(['Identifier', 'Version', 'Kind', 'Owner', '7d renders', 'State']);
    const version = (id: string) => host.querySelector(
      `[data-testid="instruction-row-${id}"] [data-testid="instruction-version"] code`);
    expect(version('prompt:code-review-step.md')?.textContent?.trim()).toBe('v3');
    expect(studioHint(version('prompt:code-review-step.md'))).toContain('Kept prompt version sha256:bbbb');
    expect(version('skill:.agents/skills/visual-design/SKILL.md')?.textContent?.trim()).toBe('c0ffee1');
    expect(host.querySelector('[data-testid="instruction-history-note"]')).toBeNull();
    expect(host.textContent).not.toContain('No Git history');
  });

  it('shows the installed package version and its source', async () => {
    const catalogue: InstructionCatalogResponse = {
      ...CATALOG,
      items: CATALOG.items.map(item => item.type === 'skill' ? {
        ...item, version: { label: '1.2.3', id: 'sha256:abc', source: 'package' },
      } : item),
    };
    const fixture = await mount(catalogue, null, true);
    const version = (fixture.nativeElement as HTMLElement).querySelector(
      '[data-testid="instruction-row-skill:.agents/skills/visual-design/SKILL.md"] [data-testid="instruction-version"] code');
    expect(version?.textContent?.trim()).toBe('1.2.3');
    expect(studioHint(version)).toBe('Package version sha256:abc');
    expect(version?.parentElement?.textContent).toContain('Package version');
  });

  it('keeps the last change column and the history notice on the project prompts page', async () => {
    const withoutGit: InstructionCatalogResponse = {
      ...CATALOG,
      history: { state: 'unavailable', refreshedAt: null, reason: 'no checkout', releasesKnown: false },
    };
    const fixture = await mount(withoutGit);
    const host = fixture.nativeElement as HTMLElement;
    const headers = [...host.querySelectorAll('thead th')].map(cell => cell.textContent?.trim());
    expect(headers).toEqual(['Instruction', 'Type', 'Owner', 'Last change', 'Review']);
    expect(host.querySelector('[data-testid="instruction-history-note"]')?.textContent).toContain('No Git history: no checkout');
  });

  it('keeps only the scoped project overrides in a project view', async () => {
    const fixture = await mount(CATALOG, 'alpha');
    const host = fixture.nativeElement as HTMLElement;

    expect(rowIds(host)).not.toContain('prompt-override:project:Beta:aspect-code-quality');
    expect(rowIds(host)).toContain('prompt-override:project:Alpha:aspect-code-quality');
  });

  it('shows the product state badge per row and filters live on PROD apart from changed on develop', async () => {
    const withStates: InstructionCatalogResponse = {
      ...CATALOG,
      productStates: { project: 'Agent Studio', availability: 'complete', detail: null },
      items: CATALOG.items.map(entry =>
        entry.type === 'skill' ? { ...entry, productState: LIVE_ON_PROD }
        : entry.id === 'prompt:code-review-step.md' ? { ...entry, productState: CHANGED_ON_DEVELOP }
        : entry),
    };
    const fixture = await mount(withStates);
    const host = fixture.nativeElement as HTMLElement;
    const cell = (id: string) => host.querySelector(`[data-testid="instruction-product-state-${id}"]`);

    expect(cell('skill:.agents/skills/visual-design/SKILL.md')?.textContent).toContain('Live on PROD · 0.9.5');
    expect(cell('prompt:code-review-step.md')?.textContent).toContain('Changed on develop, not released');
    expect(cell('prompt-override:project:Beta:aspect-code-quality')?.textContent?.trim()).toBe('-');
    const options = [...host.querySelectorAll('[data-testid="instruction-filter-product-state"] option')]
      .map(option => option.textContent?.trim());
    expect(options).toEqual(['All states', 'Live (1)', 'Changed on develop, not released (1)', 'No product state (4)']);

    fixture.componentInstance.setProductState('live');
    fixture.detectChanges();
    expect(rowIds(host)).toEqual(['skill:.agents/skills/visual-design/SKILL.md']);
    fixture.componentInstance.setProductState('changed-after-release');
    fixture.detectChanges();
    expect(rowIds(host)).toEqual(['prompt:code-review-step.md']);
  });

  it('reads the catalogue again while the product states warm up', async () => {
    vi.useFakeTimers();
    try {
      const warming: InstructionCatalogResponse = { ...CATALOG,
        productStates: { project: 'Agent Studio', availability: 'warming', detail: null } };
      const ready: InstructionCatalogResponse = { ...CATALOG,
        productStates: { project: 'Agent Studio', availability: 'complete', detail: null } };
      const catalog = vi.fn().mockResolvedValueOnce(warming).mockResolvedValue(ready);
      TestBed.configureTestingModule({
        imports: [InstructionCatalogueComponent],
        providers: [provideZonelessChangeDetection(), { provide: InstructionCatalogService, useValue: { catalog } }],
      });
      const fixture = TestBed.createComponent(InstructionCatalogueComponent);
      fixture.detectChanges();
      await vi.advanceTimersByTimeAsync(0);
      fixture.detectChanges();
      const host = fixture.nativeElement as HTMLElement;
      expect(host.querySelector('[data-testid="instruction-product-state-note"]')?.textContent).toContain('Reading the product states');

      await vi.advanceTimersByTimeAsync(3_000);
      fixture.detectChanges();
      expect(catalog).toHaveBeenCalledTimes(2);
      expect(host.querySelector('[data-testid="instruction-product-state-note"]')).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('instructionStateLines', () => {
  it('says since when the revision is live on PROD', () => {
    expect(instructionStateLines(LIVE_ON_PROD)).toEqual([
      { lead: 'Revision live on PROD since', at: '2026-12-01T10:00:00Z', tail: ' · 0.9.5' },
    ]);
  });

  it('says what PROD still runs and since when develop has the change', () => {
    expect(instructionStateLines(CHANGED_ON_DEVELOP)).toEqual([
      { lead: 'Previous revision live on PROD since', at: '2026-12-01T10:00:00Z', tail: ' · 0.9.5' },
      { lead: 'Changed on develop since', at: '2026-12-05T14:30:00Z', tail: ', not released' },
    ]);
  });
});
