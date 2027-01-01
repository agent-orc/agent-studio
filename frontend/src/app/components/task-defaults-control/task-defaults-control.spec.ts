import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { provideRouter } from '@angular/router';
import { TaskDefaultsControlComponent } from './task-defaults-control';

describe('TaskDefaultsControlComponent', () => {
  beforeEach(() => localStorage.clear());

  function mount() {
    TestBed.configureTestingModule({
      imports: [TaskDefaultsControlComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(TaskDefaultsControlComponent);
    fixture.detectChanges();
    const defaults = TestBed.inject(HttpTestingController).expectOne(request => request.url.endsWith('/defaults'));
    const label = async () => {
      await new Promise(resolve => setTimeout(resolve));
      fixture.detectChanges();
      return (fixture.nativeElement as HTMLElement).querySelector('[data-testid="workspace-default-agent"] .model-selector__name')!.textContent!.trim();
    };
    return { defaults, label };
  }

  it('says "No model" only after the server answered without one', async () => {
    const { defaults, label } = mount();
    expect(await label()).toBe('Loading model');
    defaults.flush({ defaultCliType: null, defaultModel: null, defaultThinkingLevel: null });
    expect(await label()).toBe('No model');
  });

  it('says that the model is not available when the read fails', async () => {
    const { defaults, label } = mount();
    defaults.flush('down', { status: 500, statusText: 'Error' });
    expect(await label()).toBe('Model not available');
  });

  it('saves the entire agent selection atomically and preserves the previous selection on failure', () => {
    TestBed.configureTestingModule({
      imports: [TaskDefaultsControlComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(TaskDefaultsControlComponent);
    const card = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    card.ngOnInit();
    const read = http.expectOne(request => request.url.endsWith('/defaults'));
    read.flush({ defaultCliType: 'claude', defaultModel: 'old-model', defaultThinkingLevel: null });
    card.commit({ cliType: 'codex', model: 'new-model', thinkingLevel: 'high' });
    const save = http.expectOne(request => request.url.endsWith('/defaults'));
    expect(save.request.body).toEqual({ defaultCliType: 'codex', defaultModel: 'new-model', defaultThinkingLevel: 'high' });
    save.flush({}, { status: 403, statusText: 'Forbidden' });
    expect(card.cli()).toBe('claude');
    expect(card.model()).toBe('old-model');
    expect(card.saving()).toBe(false);
    http.verify();
  });
});
