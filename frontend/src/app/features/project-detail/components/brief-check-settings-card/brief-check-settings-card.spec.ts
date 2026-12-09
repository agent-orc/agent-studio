import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { BriefCheckSettingsCardComponent } from './brief-check-settings-card';

describe('BriefCheckSettingsCardComponent', () => {
  it('loads the effective setting and stores the switch with the stored override', () => {
    TestBed.configureTestingModule({
      imports: [BriefCheckSettingsCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(BriefCheckSettingsCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Agent%20Studio/brief-check').flush({
      enabled: true, cliType: 'codex', model: 'gpt-6.2-sol', thinkingLevel: 'medium',
      configured: { model: 'gpt-6.2-sol' },
    });
    fixture.detectChanges();
    const element: HTMLElement = fixture.nativeElement;
    expect(element.querySelector('[data-testid="project-settings-brief-check-state"]')?.textContent).toContain('On');

    const toggle = element.querySelector<HTMLInputElement>('[data-testid="project-settings-brief-check-enabled"]')!;
    toggle.checked = false;
    toggle.dispatchEvent(new Event('change'));

    const put = http.expectOne((request) => request.method === 'PUT' && request.url === '/api/projects/Agent%20Studio/brief-check');
    expect(put.request.body).toEqual({ model: 'gpt-6.2-sol', enabled: false });
    put.flush({ enabled: false, cliType: 'codex', model: 'gpt-6.2-sol', thinkingLevel: 'medium', configured: { model: 'gpt-6.2-sol', enabled: false } });
    fixture.detectChanges();
    expect(element.querySelector('[data-testid="project-settings-brief-check-state"]')?.textContent).toContain('Off');
  });
});
