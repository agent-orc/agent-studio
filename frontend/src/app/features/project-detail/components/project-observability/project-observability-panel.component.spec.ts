import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProjectObservabilityPanelComponent } from './project-observability-panel.component';
import type { AgentMessage } from '../../../../models/agent-bus.model';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('ProjectObservabilityPanelComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectObservabilityPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectObservabilityPanelComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('groups categorized runner issues in the outcome strip', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectObservabilityPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectObservabilityPanelComponent);
    fixture.componentRef.setInput('projectName', '');
    // Use "now" as the createdAt so the messages fall inside whatever
    // time-window the default filter is set to. The earlier hard-coded
    // 2026-05-11 timestamp broke this spec a week later because the
    // default "Last 6h" filter dropped everything older.
    const now = new Date().toISOString();
    fixture.componentInstance.messages.set([
      makeMessage('m1', 'permission-blocked', 'High', '', now),
      makeMessage('m2', 'classifier-unknown', 'Warn', '', now),
      makeMessage('m3', 'soft-intervention', 'Warn', 'category: permission-blocked', now),
    ]);
    fixture.detectChanges();

    const permission = fixture.nativeElement.querySelector('[data-testid="observability-outcome-permission-blocked"]') as HTMLElement | null;
    const classifier = fixture.nativeElement.querySelector('[data-testid="observability-outcome-classifier-unknown"]') as HTMLElement | null;
    expect(permission?.textContent).toContain('2');
    expect(permission?.textContent).toContain('Permission blocked');
    expect(classifier?.textContent).toContain('Classifier unknown');
  });
});

function makeMessage(id: string, topic: string, severity: 'Warn' | 'High', body = '', createdAt = new Date().toISOString()): AgentMessage {
  return {
    schemaVersion: 1,
    id,
    createdAt,
    participantId: 'orchestrator',
    role: 'assistant',
    kind: topic === 'soft-intervention' ? 'intervention' : 'decision',
    severity,
    topic,
    summary: body || topic,
    body,
  };
}
