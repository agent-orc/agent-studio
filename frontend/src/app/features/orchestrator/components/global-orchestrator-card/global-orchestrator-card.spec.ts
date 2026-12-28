import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { GlobalOrchestratorCardComponent } from './global-orchestrator-card';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('GlobalOrchestratorCardComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [GlobalOrchestratorCardComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(GlobalOrchestratorCardComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('GlobalOrchestratorCardComponent · compact status line', () => {
  it('removes the narrative reply and discloses session metrics on demand', async () => {
    await TestBed.configureTestingModule({
      imports: [GlobalOrchestratorCardComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(GlobalOrchestratorCardComponent);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController)
      .expectOne(request => request.url.includes('/api/runner/global/orchestrator-session'))
      .flush({
        project: '(global)',
        session: {
          sessionId: 'session-123',
          model: 'gpt-5.6-terra',
          bootedAt: '2026-08-10T08:00:00Z',
          bootPromptPreview: 'Monitor every project.',
          bootReplyPreview: 'Monitoring 12 projects. What would help?',
          cumulativeInputTokens: 120000,
          cumulativeOutputTokens: 18000,
          cumulativeCacheReadTokens: 420000,
          cumulativeCacheCreationTokens: 12000,
          calls: 24,
          lastUsedAt: '2026-08-10T09:00:00Z',
          lastError: null,
        },
      });
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    const status = root.querySelector<HTMLElement>('[data-testid="global-orchestrator-status"]');
    expect(status?.textContent).toContain('Scope All projects');
    expect(status?.textContent).toContain('Model gpt-5.6-terra');
    expect(status?.textContent).toContain('Talk to it');
    expect(status?.textContent).toContain('claude -r session-123');
    expect(root.textContent).not.toContain('Monitoring 12 projects');
    expect(root.querySelector('[data-testid="global-orchestrator-details"]')).toBeNull();

    fixture.componentInstance.toggleDetails();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="global-orchestrator-details"]')?.textContent)
      .toContain('120,000 / 18,000');
  });
});
