import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { RemoteHostsService } from './remote-hosts.service';
import { ReviewQueueService } from './review-queue.service';

const DOWN = { status: 500, statusText: 'Server Error' };

function setup() {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  return TestBed.inject(HttpTestingController);
}

it('review queue: not loaded, failed, loaded (AGT-5403)', () => {
  const http = setup();
  const queue = TestBed.inject(ReviewQueueService);
  expect(queue.read.state()).toBe('not-loaded');
  queue.refresh();
  http.expectOne('/api/runner/auto-review-queue').flush({}, DOWN);
  expect(queue.read.state()).toBe('failed');
  queue.read.retry();
  http.expectOne('/api/runner/auto-review-queue').flush({ queueDepth: 0, activeJobs: 0 });
  expect(queue.read.state()).toBe('loaded');
});

it('runner slots: the seeded host list is not an answer; failed, then loaded with the capability registry (AGT-5403)', () => {
  const http = setup();
  const hosts = TestBed.inject(RemoteHostsService);
  hosts.refresh();
  expect(hosts.hosts().length).toBeGreaterThan(0);
  expect(hosts.slotsRead.state()).toBe('not-loaded');
  http.expectOne('/api/clients').flush({}, DOWN);
  expect(hosts.slotsRead.state()).toBe('failed');
  hosts.slotsRead.retry();
  http.expectOne('/api/clients').flush([]);
  expect(hosts.slotsRead.state()).toBe('not-loaded');
  http.expectOne('/api/v1/management/remote-hosts').flush([]);
  expect(hosts.slotsRead.state()).toBe('loaded');
});
