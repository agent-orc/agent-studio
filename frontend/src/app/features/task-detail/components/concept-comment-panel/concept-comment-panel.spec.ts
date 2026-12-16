import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import { ConceptCommentPanelComponent } from './concept-comment-panel';

async function mount(locked = false) {
  await TestBed.configureTestingModule({
    imports: [ConceptCommentPanelComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ConceptCommentPanelComponent);
  fixture.componentRef.setInput('sections', ['Alternatives', 'Evidence']);
  fixture.componentRef.setInput('comments', [{ id: 1, section: 'Evidence', text: 'Cite the tickets.' }]);
  fixture.componentRef.setInput('locked', locked);
  const added: unknown[] = [];
  const removed: number[] = [];
  let sent = 0;
  fixture.componentInstance.add.subscribe(value => added.push(value));
  fixture.componentInstance.remove.subscribe(value => removed.push(value));
  fixture.componentInstance.send.subscribe(() => sent++);
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, added, removed, sent: () => sent };
}

describe('ConceptCommentPanelComponent', () => {
  it('adds a comment on a named section, removes one and sends them as one round', async () => {
    const { fixture, host, added, removed, sent } = await mount();

    const section = host.querySelector('[data-testid="concept-comment-section"]') as HTMLSelectElement;
    section.value = 'Alternatives';
    section.dispatchEvent(new Event('change'));
    const input = host.querySelector('[data-testid="concept-comment-input"]') as HTMLTextAreaElement;
    input.value = '  Name the data classes. ';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (host.querySelector('[data-testid="concept-comment-add"]') as HTMLButtonElement).click();
    (host.querySelector('[data-testid="concept-comment-remove"]') as HTMLButtonElement).click();
    (host.querySelector('[data-testid="concept-review-send-comments"]') as HTMLButtonElement).click();

    expect(added).toEqual([{ section: 'Alternatives', text: 'Name the data classes.' }]);
    expect(removed).toEqual([1]);
    expect(sent()).toBe(1);
    expect(host.querySelector('[data-testid="concept-review-send-comments"]')?.textContent).toContain('Send 1 comment as follow-up round');
  });

  it('takes no comment while locked', async () => {
    const { host } = await mount(true);

    expect((host.querySelector('[data-testid="concept-comment-input"]') as HTMLTextAreaElement).disabled).toBe(true);
    expect((host.querySelector('[data-testid="concept-review-send-comments"]') as HTMLButtonElement).disabled).toBe(true);
  });
});
