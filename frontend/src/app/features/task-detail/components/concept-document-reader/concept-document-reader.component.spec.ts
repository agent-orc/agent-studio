import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import { ConceptDocumentReaderComponent } from './concept-document-reader.component';
import type { ConceptParagraph } from '../concept-review.model';

const PARAGRAPHS: ConceptParagraph[] = [
  { index: 0, kind: 'heading', text: 'Export retention' },
  { index: 1, kind: 'paragraph', text: 'Rendered exports are copies of customer data.' },
];

async function mount(comments: Record<number, string> = {}) {
  await TestBed.configureTestingModule({
    imports: [ConceptDocumentReaderComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ConceptDocumentReaderComponent);
  fixture.componentRef.setInput('paragraphs', PARAGRAPHS);
  fixture.componentRef.setInput('comments', comments);
  const changes: { index: number; text: string }[] = [];
  fixture.componentInstance.commentChange.subscribe(change => changes.push(change));
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, changes };
}

describe('ConceptDocumentReaderComponent', () => {
  it('lets each paragraph take a comment, but not a heading', async () => {
    const { fixture, host, changes } = await mount();

    expect(host.querySelectorAll('[data-testid="concept-paragraph"]')).toHaveLength(1);
    (host.querySelector('[data-testid="concept-paragraph-comment-open"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const input = host.querySelector('[data-testid="concept-paragraph-comment-input"]') as HTMLTextAreaElement;
    input.value = 'Name the data classes.';
    input.dispatchEvent(new Event('input'));

    expect(changes).toEqual([{ index: 1, text: 'Name the data classes.' }]);
  });

  it('shows a saved comment under its paragraph', async () => {
    const { host } = await mount({ 1: 'Name the data classes.' });
    expect(host.querySelector('[data-testid="concept-paragraph-comment"]')?.textContent).toContain('Name the data classes.');
  });
});
