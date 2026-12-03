import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ExecutionWeeklyQuotaComponent } from './execution-weekly-quota';

describe('ExecutionWeeklyQuotaComponent', () => {
  it('mounts in the Operations surface', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionWeeklyQuotaComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionWeeklyQuotaComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});
