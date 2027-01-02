import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ReferencesSectionComponent } from './references-section.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('ReferencesSectionComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ReferencesSectionComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ReferencesSectionComponent);
    fixture.componentRef.setInput('info', {
      id: 'task-1', taskKey: 'demo::task-1', title: 'Demo task', state: '2-ready', watchPath: '/workspace', projectName: 'demo',
    });
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();

    fixture.componentRef.setInput('info', {
      id: 'task-1', taskKey: 'demo::task-1', title: 'Demo task', state: '2-ready', watchPath: '/workspace', projectName: 'demo',
      waitsOn: {
        blocked: false, cycleDetected: false,
        items: [{ key: 'DEP-1', resolved: true, fulfilled: true, fulfillmentRule: 'merge-round' }],
      },
    });
    expect(fixture.componentInstance.chipTooltip('DEP-1')).toContain('open, does not hold this merge round');
    expect(fixture.componentInstance.isWaiting('dependsOn', 'DEP-1')).toBe(false);
  });
});
