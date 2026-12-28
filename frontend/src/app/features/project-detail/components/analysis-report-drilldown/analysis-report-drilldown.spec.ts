import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { AnalysisReportDrilldownComponent } from './analysis-report-drilldown';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('AnalysisReportDrilldownComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [AnalysisReportDrilldownComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(AnalysisReportDrilldownComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('reportId', 'report-1');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});
