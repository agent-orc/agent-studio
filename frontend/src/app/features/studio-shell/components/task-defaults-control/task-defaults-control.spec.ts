import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { TaskDefaultsControlComponent } from './task-defaults-control';

describe('TaskDefaultsControlComponent (AGT-5403)', () => {
  beforeEach(() => localStorage.clear());

  function mount() {
    TestBed.configureTestingModule({
      imports: [TaskDefaultsControlComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(TaskDefaultsControlComponent);
    fixture.detectChanges();
    const defaults = TestBed.inject(HttpTestingController).expectOne(request => request.url.endsWith('/defaults'));
    const label = async () => {
      await new Promise(resolve => setTimeout(resolve));
      fixture.detectChanges();
      return (fixture.nativeElement as HTMLElement).querySelector('[data-testid="studio-titlebar-defaults"] .model-selector__name')!.textContent!.trim();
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
});
