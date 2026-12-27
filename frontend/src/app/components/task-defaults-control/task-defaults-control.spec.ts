import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TaskDefaultsControlComponent } from './task-defaults-control';

describe('TaskDefaultsControlComponent', () => {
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
