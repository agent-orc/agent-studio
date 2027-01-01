import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { NotificationService } from '@studio/ui/services/notification.service';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { WorkspaceBannerComponent } from './workspace-banner';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('WorkspaceBannerComponent (smoke)', () => {
  it('delivers the available verdict even when the last project read fails', () => {
    const notify = vi.fn();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: NotificationService, useValue: { notify } }],
    });
    const fixture = TestBed.createComponent(WorkspaceBannerComponent);
    fixture.componentRef.setInput('projects', ['Alpha', 'Beta']);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(req => req.url.startsWith('/api/bus/Alpha/')).flush([
      { id: 'a', createdAt: new Date().toISOString(), topic: 'escalate', summary: 'Review AGT-1' },
    ]);
    http.expectOne(req => req.url.startsWith('/api/bus/Beta/')).flush(null, { status: 503, statusText: 'Unavailable' });

    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ source: 'in Alpha', message: 'Review AGT-1' }));
  });

  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkspaceBannerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkspaceBannerComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});
