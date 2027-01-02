import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { HygieneStripComponent } from './hygiene-strip.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('HygieneStripComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [HygieneStripComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(HygieneStripComponent);
    fixture.componentRef.setInput('job', {
      id: 'task-1', taskKey: 'demo::task-1', title: 'Demo task', state: '2-ready', watchPath: '/workspace', projectName: 'demo',
    });
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});
