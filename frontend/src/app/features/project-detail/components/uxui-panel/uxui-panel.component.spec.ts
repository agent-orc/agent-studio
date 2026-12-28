import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { UxuiPanelComponent } from './uxui-panel.component';
import { designStatusTone } from './uxui-panel-status';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('UxuiPanelComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [UxuiPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(UxuiPanelComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('designStatusTone', () => {
  it('maps design status keywords and falls back to neutral', () => {
    expect(['ok', 'stale', 'failing', 'no iteration', '', null].map(designStatusTone))
      .toEqual(['success', 'warning', 'danger', 'neutral', 'neutral', 'neutral']);
  });
});
