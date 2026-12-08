import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import {
  InstructionCatalogResponse,
  InstructionCatalogService,
} from '../../../../services/instruction-catalog.service';
import { InstructionCatalogueComponent, UNOWNED } from './instruction-catalogue.component';
import { CATALOG } from './testing/instruction-fixtures';

async function mount(catalog: InstructionCatalogResponse = CATALOG, projectName: string | null = null) {
  await TestBed.configureTestingModule({
    imports: [InstructionCatalogueComponent],
    providers: [
      provideZonelessChangeDetection(),
      { provide: InstructionCatalogService, useValue: { catalog: () => Promise.resolve(catalog) } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(InstructionCatalogueComponent);
  fixture.componentRef.setInput('projectName', projectName);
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
    // Product state is a slot: no column or filter while every item has null.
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

  it('keeps only the scoped project overrides in a project view and offers the product state filter once states arrive', async () => {
    const withState = {
      ...CATALOG,
      items: CATALOG.items.map(entry => entry.type === 'skill' ? { ...entry, productState: { label: 'Live on PROD' } } : entry),
    };
    const fixture = await mount(withState, 'alpha');
    const host = fixture.nativeElement as HTMLElement;

    expect(rowIds(host)).not.toContain('prompt-override:project:Beta:aspect-code-quality');
    expect(rowIds(host)).toContain('prompt-override:project:Alpha:aspect-code-quality');
    expect(host.querySelector('[data-testid="instruction-filter-product-state"]')).not.toBeNull();

    fixture.componentInstance.setProductState('Live on PROD');
    fixture.detectChanges();
    expect(rowIds(host)).toEqual(['skill:.agents/skills/visual-design/SKILL.md']);
  });
});
