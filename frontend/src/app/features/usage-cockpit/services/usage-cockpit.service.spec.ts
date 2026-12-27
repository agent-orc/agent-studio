import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { UsageCockpitService } from './usage-cockpit.service';

it('usage snapshot: not loaded, failed, loaded, and not loaded again for another workspace (AGT-5403)', () => {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  const http = TestBed.inject(HttpTestingController);
  const usage = TestBed.inject(UsageCockpitService);
  expect([usage.read.state(), usage.readFailed()]).toEqual(['not-loaded', false]);
  usage.refresh();
  http.expectOne('/api/usage/cockpit').flush({}, { status: 500, statusText: 'Server Error' });
  expect([usage.read.state(), usage.read.loadedAt(), usage.readFailed()]).toEqual(['failed', null, true]);
  usage.read.retry();
  http.expectOne('/api/usage/cockpit').flush({ clis: [], runs: [], slots: [] });
  expect([usage.read.state(), usage.readFailed()]).toEqual(['loaded', false]);
  usage.setWorkspace('ws-other');
  expect([usage.read.state(), usage.snapshot()]).toEqual(['not-loaded', null]);
});
