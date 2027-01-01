import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { liveSourcesFixture, liveStructureFixture, virtualRunnerFixture } from '../live-structure.fixtures';
import { LiveStructureViewComponent } from './live-structure-view.component';

function setup(initialLayers: string | null = null) {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(LiveStructureViewComponent);
  fixture.componentRef.setInput('data', liveStructureFixture);
  fixture.componentRef.setInput('initialLayers', initialLayers);
  const http = TestBed.inject(HttpTestingController);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  return { fixture, http, root, view: root.querySelector<HTMLElement>('[data-testid="live-structure"]')! };
}

describe('LiveStructureViewComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('opens with performance, network and warnings on and reads the optional sources once', () => {
    const { fixture, http, view, root } = setup();
    expect(view.dataset['layers']).toBe('perf,network,warnings');
    http.expectOne('/api/operator/backups').flush(liveSourcesFixture.backup);
    http.expectOne('/api/v1/management/remote-hosts').flush(liveSourcesFixture.runners);
    http.expectOne('/api/v1/management/environment').flush(liveSourcesFixture.environment);
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="live-layer-fact-backup"]')!.textContent).toBe('0 of 4 covered');
    expect(root.querySelector('[data-testid="live-layer-fact-warnings"]')!.textContent).toBe('8 open');
    http.verify();
  });

  it('says not observed when the optional sources cannot be read', () => {
    const { fixture, http, root } = setup();
    http.expectOne('/api/operator/backups').flush('', { status: 403, statusText: 'Forbidden' });
    http.expectOne('/api/v1/management/remote-hosts').flush('', { status: 403, statusText: 'Forbidden' });
    http.expectOne('/api/v1/management/environment').flush('', { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="live-layer-fact-backup"]')!.textContent).toBe('not observed');
    expect(root.querySelector('[data-testid="live-layer-fact-perf"]')!.textContent).toBe('5 of 12 slots busy');
  });

  it('switches layers by the visible switch and by the keys 1 to 5, and reports the state to remember', () => {
    const { fixture, view, root } = setup('backup');
    expect(view.dataset['layers']).toBe('backup');
    const remembered: { layers: string; focus: string | null }[] = [];
    fixture.componentRef.setInput('persist', (state: { layers: string; focus: string | null }) => remembered.push(state));
    root.querySelector<HTMLButtonElement>('[data-testid="live-layer-storage"]')!.click();
    fixture.detectChanges();
    expect(view.dataset['layers']).toBe('storage,backup');
    // The layer switched on last leads the order the zoom levels add facts in.
    expect(fixture.componentInstance.order()).toEqual(['storage', 'backup']);
    view.dispatchEvent(new KeyboardEvent('keydown', { key: '5', bubbles: true }));
    fixture.detectChanges();
    expect(view.dataset['layers']).toBe('storage,backup,warnings');
    expect(fixture.componentInstance.order()[0]).toBe('warnings');
    expect(remembered.at(-1)).toEqual({ layers: 'storage,backup,warnings', focus: null });
  });

  it('keeps outline, card details and selection in step', () => {
    const { fixture, view, root } = setup();
    root.querySelector<HTMLButtonElement>('[data-outline-id="machine:gate-1"]')!.click();
    fixture.detectChanges();
    expect(view.dataset['selected']).toBe('machine:gate-1');
    expect(root.querySelector('[data-testid="live-details-name"]')!.textContent).toBe('Gate host');
    expect(root.querySelector('[data-outline-id="machine:gate-1"]')!.getAttribute('aria-current')).toBe('true');
    root.querySelector<HTMLButtonElement>('[data-testid="live-details-close"]')!.click();
    fixture.detectChanges();
    expect(view.dataset['selected']).toBeUndefined();
    expect(root.querySelector('[data-testid="live-details-name"]')!.textContent).toBe('Agent Studio installation');
  });

  it('reserves room for storage only while the selected service shares its VM with a disk', () => {
    const { fixture, root } = setup();
    const data = virtualRunnerFixture();
    const runner = data.nodes.find(node => node.kind === 'host-service')!;
    const panel = root.querySelector<HTMLElement>('[data-testid="live-panel"]')!;
    fixture.componentRef.setInput('data', data);
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>(`[data-outline-id="${runner.id}"]`)!.click();
    fixture.componentInstance.phone.set(true);
    fixture.componentInstance.toggleSheet();
    fixture.detectChanges();
    expect(panel.dataset['sheet']).toBe('open');
    expect(panel.classList.contains('lsv__panel--vm-service')).toBe(true);
    fixture.componentRef.setInput('data', { ...data, nodes: data.nodes.filter(node => node.kind !== 'disk'), revision: 2 });
    fixture.detectChanges();
    expect(panel.dataset['sheet']).toBe('open');
    expect(panel.classList.contains('lsv__panel--vm-service')).toBe(false);
  });

  it('keeps the selected runner and its full title when a refresh reorders siblings', () => {
    const { fixture, view, root } = setup();
    const data = virtualRunnerFixture();
    const runner = data.nodes.find(node => node.kind === 'host-service')!;
    const fullName = 'coding' + 'runner'.repeat(10);
    runner.label = fullName;
    fixture.componentRef.setInput('data', data);
    fixture.detectChanges();
    const row = `[data-outline-id="${runner.id}"]`;
    root.querySelector<HTMLButtonElement>(row)!.click();
    fixture.detectChanges();
    const title = root.querySelector('[data-testid="live-details-name"]')!;
    expect(title.textContent).toBe(fullName);
    fixture.componentRef.setInput('data', { ...data, nodes: [...data.nodes].reverse(), revision: 2 });
    fixture.detectChanges();
    expect(view.dataset['selected']).toBe(runner.id);
    expect(title.textContent).toBe(fullName);
    expect(root.querySelector(row)!.getAttribute('aria-current')).toBe('true');
  });

  it('jumps from the jump field and always offers the way back', () => {
    const { fixture, view, root } = setup();
    const back = root.querySelector<HTMLButtonElement>('[data-testid="live-back"]')!;
    expect(back.disabled).toBe(true);
    expect(root.querySelector('[data-testid="live-zoom-fit"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="live-crumbs"]')).not.toBeNull();
    // The slash key opens the jump field from anywhere in the view.
    view.dispatchEvent(new KeyboardEvent('keydown', { key: '/', bubbles: true }));
    const field = root.querySelector<HTMLInputElement>('[data-testid="live-jump-field"]')!;
    expect(document.activeElement).toBe(field);
    field.value = 'gate host';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    fixture.detectChanges();
    expect(view.dataset['selected']).toBe('machine:gate-1');
    expect(root.querySelector('[data-testid="live-details-name"]')!.textContent).toBe('Gate host');
    expect(back.disabled).toBe(false);
    // Escape goes back: here it drops the selection the jump made.
    view.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(view.dataset['selected']).toBeUndefined();
    // Typing in the field never switches a layer or moves the plan.
    field.dispatchEvent(new KeyboardEvent('keydown', { key: '1', bubbles: true }));
    fixture.detectChanges();
    expect(view.dataset['layers']).toBe('perf,network,warnings');
  });
});
