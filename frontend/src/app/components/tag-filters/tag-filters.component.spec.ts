import { aroundEach, describe, expect, it, beforeEach } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { withStorageValues } from '../../../testing/browser-storage';
import { TagFiltersComponent } from './tag-filters.component';
import { TagRegistryStore } from '../../services/tag-registry.store';
import { BoardFiltersService } from '../../features/board/state/board-filters.service';

describe('shared area and tag filters', () => {
  aroundEach(runTest => withStorageValues(localStorage, { sharedTagFilters: null }, runTest));
  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    TestBed.inject(TagRegistryStore).set([
      { id: 'execution-and-runner', label: 'Execution and runner', color: '#999', description: '', kind: 'area' },
      { id: 'decision', label: 'Decision', color: '#888', description: '', kind: 'facet' },
    ]);
  });

  it('writes one shared selection that both controls read', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    fixture.detectChanges();
    const controls = fixture.nativeElement.querySelectorAll('select') as NodeListOf<HTMLSelectElement>;
    controls[0].value = 'execution-and-runner';
    controls[0].dispatchEvent(new Event('change'));
    controls[1].value = 'decision';
    controls[1].dispatchEvent(new Event('change'));
    const selected = TestBed.inject(BoardFiltersService).activeTagFilter();
    expect([...selected]).toEqual(['execution-and-runner', 'decision']);
    controls[0].value = '';
    controls[0].dispatchEvent(new Event('change'));
    expect([...TestBed.inject(BoardFiltersService).activeTagFilter()]).toEqual(['decision']);
  });

  it('lets compact Dossier tags be found by typing their label', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    fixture.componentRef.setInput('compact', true);
    fixture.detectChanges();
    const input = fixture.nativeElement.querySelector('[data-testid="shared-facet-filter"]') as HTMLInputElement;
    expect(input.tagName).toBe('INPUT');
    expect(fixture.nativeElement.querySelector('datalist option[value="Decision"]')).not.toBeNull();
    input.value = 'Decision';
    input.dispatchEvent(new Event('input'));
    expect([...TestBed.inject(BoardFiltersService).activeTagFilter()]).toEqual(['decision']);
    input.value = '';
    input.dispatchEvent(new Event('input'));
    expect(TestBed.inject(BoardFiltersService).activeTagFilter().size).toBe(0);
  });

  it('selects duplicate compact tags by id through distinct suggestions', () => {
    const registry = TestBed.inject(TagRegistryStore);
    registry.set([
      { id: 'decision-a', label: 'Decision', color: '#888', description: '', kind: 'facet' },
      { id: 'decision-b', label: 'Decision', color: '#777', description: '', kind: 'facet' },
    ]);
    const fixture = TestBed.createComponent(TagFiltersComponent);
    fixture.componentRef.setInput('compact', true);
    fixture.detectChanges();
    const input = fixture.nativeElement.querySelector('[data-testid="shared-facet-filter"]') as HTMLInputElement;
    const options = [...fixture.nativeElement.querySelectorAll('datalist option')] as HTMLOptionElement[];
    expect(options.map(option => option.value)).toEqual([
      'Decision (1 of 2, decision-a)', 'Decision (2 of 2, decision-b)',
    ]);
    input.value = 'Decision';
    input.dispatchEvent(new Event('input'));
    expect(TestBed.inject(BoardFiltersService).activeTagFilter().size).toBe(0);
    input.value = options[1].value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect([...TestBed.inject(BoardFiltersService).activeTagFilter()]).toEqual(['decision-b']);
    expect(input.value).toBe(options[1].value);
  });

  it('replaces project-specific options and removes an invalid selection on project change', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('projectName', 'Alpha');
    fixture.detectChanges();
    http.expectOne('/api/projects/Alpha/tags').flush({ items: [
      { id: 'alpha-only', label: 'Alpha only', color: '#777', description: '', kind: 'facet' },
    ] });
    fixture.detectChanges();
    const facet = fixture.nativeElement.querySelector('[data-testid="shared-facet-filter"]') as HTMLSelectElement;
    expect(facet.querySelector('option[value="alpha-only"]')).not.toBeNull();
    expect(TestBed.inject(TagRegistryStore).workspaceTags().some(tag => tag.id === 'alpha-only')).toBe(false);
    facet.value = 'alpha-only';
    facet.dispatchEvent(new Event('change'));
    expect([...TestBed.inject(BoardFiltersService).activeTagFilter()]).toContain('alpha-only');

    fixture.componentRef.setInput('projectName', 'Beta');
    fixture.detectChanges();
    expect(facet.querySelector('option[value="alpha-only"]')).toBeNull();
    http.expectOne('/api/projects/Beta/tags').flush({ items: [
      { id: 'beta-only', label: 'Beta only', color: '#666', description: '', kind: 'facet' },
    ] });
    fixture.detectChanges();
    expect(facet.querySelector('option[value="beta-only"]')).not.toBeNull();
    expect(TestBed.inject(BoardFiltersService).activeTagFilter().size).toBe(0);
    http.verify();
  });

  it('preserves persisted project selections after a failed load and validates only after a successful retry', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    const http = TestBed.inject(HttpTestingController);
    const registry = TestBed.inject(TagRegistryStore);
    const filters = TestBed.inject(BoardFiltersService);
    fixture.componentRef.setInput('projectName', 'Alpha');
    filters.setTagSelection(new Set(['alpha-only', 'retired-tag']));
    const persistedUrl = window.location.href;
    fixture.detectChanges();
    http.expectOne('/api/projects/Alpha/tags').flush('Unavailable', { status: 503, statusText: 'Service Unavailable' });
    fixture.detectChanges();

    expect(registry.activeProjectLoaded()).toBe(false);
    expect([...filters.activeTagFilter()]).toEqual(['alpha-only', 'retired-tag']);
    expect(window.location.href).toBe(persistedUrl);

    // A workspace refresh cannot turn the incomplete project response into a loaded registry.
    registry.set(registry.workspaceTags());
    fixture.detectChanges();
    expect([...filters.activeTagFilter()]).toEqual(['alpha-only', 'retired-tag']);
    expect(window.location.href).toBe(persistedUrl);

    registry.loadProject('Alpha');
    http.expectOne('/api/projects/Alpha/tags').flush({ items: [
      { id: 'alpha-only', label: 'Alpha only', color: '#777', description: '', kind: 'facet' },
    ] });
    fixture.detectChanges();
    expect(registry.activeProjectLoaded()).toBe(true);
    expect([...filters.activeTagFilter()]).toEqual(['alpha-only']);
    expect(new URLSearchParams(window.location.search).get('tag')).toBe('alpha-only');
    const facet = fixture.nativeElement.querySelector('[data-testid="shared-facet-filter"]') as HTMLSelectElement;
    expect(facet.value).toBe('alpha-only');
    http.verify();
  });

  it('keeps project selections while the workspace view resolves the destination project', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    const filters = TestBed.inject(BoardFiltersService);
    filters.setTagSelection(new Set(['alpha-only']));
    const persistedUrl = window.location.href;
    fixture.detectChanges();
    expect([...filters.activeTagFilter()]).toEqual(['alpha-only']);
    expect(window.location.href).toBe(persistedUrl);
    const extra = fixture.nativeElement.querySelector('[data-testid="additional-tag-filter"]') as HTMLButtonElement;
    expect(extra.textContent).toContain('alpha-only');
    expect(extra.getAttribute('aria-label')).toBe('Remove tag filter alpha-only');

    fixture.componentRef.setInput('projectName', 'Alpha');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Alpha/tags').flush('Unavailable', { status: 503, statusText: 'Service Unavailable' });
    fixture.detectChanges();
    expect([...filters.activeTagFilter()]).toEqual(['alpha-only']);
    expect(window.location.href).toBe(persistedUrl);
    http.verify();
  });

  it('shows and clears every selection absent from the workspace dropdowns', () => {
    const fixture = TestBed.createComponent(TagFiltersComponent);
    const filters = TestBed.inject(BoardFiltersService);
    filters.setTagSelection(new Set(['execution-and-runner', 'decision', 'alpha-only', 'beta-only']));
    fixture.detectChanges();
    const extra = () => [...fixture.nativeElement.querySelectorAll('[data-testid="additional-tag-filter"]')] as HTMLButtonElement[];
    expect(extra().map(button => button.textContent?.trim())).toEqual(['alpha-only ×', 'beta-only ×']);
    expect((fixture.nativeElement.querySelector('[data-testid="shared-area-filter"]') as HTMLSelectElement).value)
      .toBe('execution-and-runner');
    expect((fixture.nativeElement.querySelector('[data-testid="shared-facet-filter"]') as HTMLSelectElement).value)
      .toBe('decision');

    extra()[0].click();
    fixture.detectChanges();
    expect(extra().map(button => button.textContent?.trim())).toEqual(['beta-only ×']);
    expect([...filters.activeTagFilter()]).toEqual(['execution-and-runner', 'decision', 'beta-only']);
    expect(new URLSearchParams(window.location.search).get('tag')).toBe('execution-and-runner,decision,beta-only');
  });
});
