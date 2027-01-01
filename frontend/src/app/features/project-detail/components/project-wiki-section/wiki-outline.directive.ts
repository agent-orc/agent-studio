import { Directive, DestroyRef, ElementRef, computed, inject, signal } from '@angular/core';
import type { OutlineItem } from '../../../../components/page-outline/page-outline.component';

/** Keeps the outline in sync with the Markdown renderer, including revision and live updates. */
@Directive({ selector: '[appWikiOutline]' })
export class WikiOutlineDirective {
  private readonly headings = signal<ReadonlyMap<string, HTMLElement>>(new Map());
  readonly items = computed<OutlineItem[]>(() =>
    [...this.headings()].map(([id, heading]) => ({ id, label: heading.textContent?.trim() ?? '' })));
  readonly resolveTarget = (id: string): HTMLElement | null => this.headings().get(id) ?? null;

  constructor() {
    const reader = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    const update = (): void => {
      const headings = [...reader.querySelectorAll<HTMLElement>('.markdown-body :is(h2, h3, h4, h5, h6)')]
        .filter(heading => heading.textContent?.trim());
      this.headings.set(new Map(headings.map((heading, index) =>
        [`${index}-${heading.textContent?.trim()}`, heading])));
    };
    const observer = new MutationObserver(update);
    observer.observe(reader, { childList: true, subtree: true, characterData: true });
    inject(DestroyRef).onDestroy(() => observer.disconnect());
    update();
  }
}
