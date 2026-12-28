import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProjectHygieneBadgeComponent, projectHygieneIndicator } from './project-hygiene-badge.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('ProjectHygieneBadgeComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectHygieneBadgeComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectHygieneBadgeComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('maps dirty and unpushed onto the shared status tones and hides when clean', () => {
    expect(projectHygieneIndicator(true, 2)).toEqual({ tone: 'warning', label: 'dirty' });
    expect(projectHygieneIndicator(false, 2)).toEqual({ tone: 'info', label: '2 unpushed' });
    expect(projectHygieneIndicator(false, 0)).toBeNull();
  });
});
