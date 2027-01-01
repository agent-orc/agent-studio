import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ConceptHelpComponent } from './concept-help.component';

describe('ConceptHelpComponent', () => {
  it.each([['orchestrator', 'i'], ['codex-runs', '?']])('renders the shared help trigger for %s', async (concept, symbol) => {
    await TestBed.configureTestingModule({
      imports: [ConceptHelpComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ConceptHelpComponent);
    fixture.componentRef.setInput('concept', concept);
    fixture.detectChanges();
    const trigger = fixture.nativeElement.querySelector('button');
    expect(trigger.textContent.trim()).toBe(symbol);
    expect(getComputedStyle(trigger).borderRadius).toBe('var(--studio-compat-radius-6)');
  });
});
