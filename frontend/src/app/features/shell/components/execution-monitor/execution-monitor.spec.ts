import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ExecutionMonitorComponent } from './execution-monitor';

describe('ExecutionMonitorComponent', () => {
  it('mounts in the Operations surface', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionMonitorComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionMonitorComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});
