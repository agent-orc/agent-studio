import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProjectSupervisorSectionComponent, supervisorRunnerTone } from './project-supervisor-section';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('ProjectSupervisorSectionComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectSupervisorSectionComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSupervisorSectionComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('supervisorRunnerTone', () => {
  it('maps the raw runner status and falls back to neutral', () => {
    expect(['paused', 'auto (active)', 'manual', 'unknown', '', null].map(supervisorRunnerTone))
      .toEqual(['warning', 'running', 'neutral', 'neutral', 'neutral', 'neutral']);
  });
});
