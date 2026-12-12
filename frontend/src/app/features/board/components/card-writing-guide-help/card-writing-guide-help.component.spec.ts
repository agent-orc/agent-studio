import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { CardWritingGuideHelpComponent } from './card-writing-guide-help.component';

/** AGT-4726: the create dialog's help shows the project's effective card-writing guide. */
describe('CardWritingGuideHelpComponent', () => {
  async function mount(projectName: string | null) {
    await TestBed.configureTestingModule({
      imports: [CardWritingGuideHelpComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(CardWritingGuideHelpComponent);
    fixture.componentRef.setInput('projectName', projectName);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const byTestId = (id: string) => root.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
    return { fixture, byTestId, http: TestBed.inject(HttpTestingController) };
  }

  const guide = (project: string) => ({
    id: 'card-writing-guide', heading: 'Writing a card', version: `1.0.0+project.${project}`, hash: 'a'.repeat(64),
    markdown: `#### Format\n\nGuide for ${project}.`, checklistMarkdown: '1. Check.', platformVersion: '1.0.0',
    projectVersion: project, projectSourcePath: '.agent-studio/prompt-rules/card-writing-guide.md', warnings: [],
  });

  async function settle(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }) {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  it('requests nothing while closed or without a project', async () => {
    const { fixture, byTestId, http } = await mount('Alpha');
    expect(byTestId('create-card-guide-body')).toBeNull();
    fixture.componentRef.setInput('projectName', null);
    fixture.componentRef.setInput('open', true);
    await settle(fixture);
    http.expectNone(() => true);
    http.verify();
  });

  it('loads the guide when opened and again after a project change', async () => {
    const { fixture, byTestId, http } = await mount('Alpha');
    http.expectNone('/api/projects/Alpha/card-writing-guide');

    fixture.componentRef.setInput('open', true);
    await settle(fixture);
    http.expectOne('/api/projects/Alpha/card-writing-guide').flush(guide('Alpha'));
    await settle(fixture);
    expect(byTestId('create-card-guide-body')?.textContent).toContain('Guide for Alpha.');
    expect(byTestId('create-card-guide-version')?.textContent).toContain('1.0.0+project.Alpha');
    const citations = http.expectOne(request => request.url === '/api/decision-records/citations');
    expect(citations.request.params.get('kind')).toBe('rule');
    expect(citations.request.params.get('project')).toBe('Alpha');
    expect(citations.request.params.get('key')).toBe(guide('Alpha').projectSourcePath);
    citations.flush([{ id: 'DEC-ALPHA-1', question: 'Adopt the card-writing guide?' }]);
    await settle(fixture);
    expect((fixture.nativeElement as HTMLElement).querySelector('app-source-citations')?.textContent)
      .toContain('Cited in 1 decision');

    fixture.componentRef.setInput('projectName', 'Beta');
    await settle(fixture);
    http.expectOne('/api/projects/Beta/card-writing-guide').flush('missing', { status: 404, statusText: 'Not Found' });
    await settle(fixture);
    expect(byTestId('create-card-guide-body')).toBeNull();
    expect(byTestId('create-card-guide-error')?.textContent).toContain('unavailable');

    fixture.componentRef.setInput('open', false);
    await settle(fixture);
    expect(byTestId('create-card-guide-error')).toBeNull();
    http.verify();
  });
});
