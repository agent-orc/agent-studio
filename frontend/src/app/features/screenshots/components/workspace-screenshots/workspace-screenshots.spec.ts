import { aroundEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { WorkspaceScreenshotsComponent } from './workspace-screenshots';
import { withStorageValues } from '../../../../../testing/browser-storage';

describe('WorkspaceScreenshotsComponent', () => {
  aroundEach(runTest => withStorageValues(localStorage, { 'workspaceScreenshots.windowHours': null }, runTest));

  async function mount() {
    await TestBed.configureTestingModule({
      imports: [WorkspaceScreenshotsComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkspaceScreenshotsComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const read = () => http.expectOne(request => request.url.endsWith('/workspace/screenshots'));
    return { fixture, read, component: fixture.componentInstance };
  }

  it('lets the user retry after a failed screenshot read', async () => {
    const { fixture, read } = await mount();
    read().flush({}, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    const refresh = fixture.nativeElement.querySelector('[data-testid="wss-refresh"]') as HTMLButtonElement;
    expect(refresh.disabled).toBe(false);
    refresh.click();
    read().flush({ screenshots: [] });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="wss-empty"]')).toBeTruthy();
  });

  it('keeps the selected window when the original read finishes last', async () => {
    const { component, read } = await mount();
    const initial = read();
    const hours = component.windowHours() === 24 ? 72 : 24;
    component.setWindow(hours);
    const latest = read();
    expect(latest.request.params.get('windowHours')).toBe(String(hours));
    latest.flush({ screenshots: [] });
    if (!initial.cancelled) initial.flush({ screenshots: [{ caption: 'Outside the window' }] });
    expect(component.entries()).toEqual([]);
    expect(component.loading()).toBe(false);
  });
});
