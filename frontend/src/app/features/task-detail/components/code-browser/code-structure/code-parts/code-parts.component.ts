import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, inject, input, signal, viewChild } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { CardPart, CardStructureView } from '../../../../../../models/card-structure.model';
import { CodeBrowserState } from '../../code-browser.state';
import { CodePartListComponent } from '../code-part-list/code-part-list.component';
import { NOT_MEASURED, changeText, count, measuredNote, testedText, usesText } from '../part-facts';
import { AREA_LABELS, layoutPartMap, type PartArrow } from '../part-map.model';

/** Under this panel width the parts are a list. */
const LIST_BELOW = 600;

/** "Parts this change touches": one box per part, and an arrow with its number for every use between two parts. */
@Component({
  selector: 'app-code-parts',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent, CodePartListComponent],
  templateUrl: './code-parts.component.html',
  styleUrl: './code-parts.component.scss',
})
export class CodePartsComponent {
  protected readonly state = inject(CodeBrowserState);
  readonly view = input.required<CardStructureView>();

  private readonly body = viewChild.required<ElementRef<HTMLElement>>('body');
  private readonly width = signal(0);
  protected readonly moreOpen = signal(false);
  /** The part under the pointer or the focus; only its arrows stand out. */
  protected readonly active = signal<string | null>(null);

  protected readonly list = computed(() => this.width() > 0 && this.width() < LIST_BELOW);
  protected readonly map = computed(() => this.width() < LIST_BELOW ? null : layoutPartMap(this.view().parts, this.view().links, this.width()));
  protected readonly note = computed(() => [count(this.view().parts.length, 'part'), measuredNote(this.view())].filter(Boolean).join(' · '));
  protected readonly more = computed(() => {
    const more = this.map()?.more;
    return more ? { ...more, label: `${count(more.parts.length, 'more part')}` } : null;
  });
  protected readonly hints = computed(() => {
    const { measurement, coverage, links, otherFiles } = this.view();
    return [
      !measurement && !coverage ? NOT_MEASURED
        : !measurement ? 'How the parts use each other has not been measured yet.'
          : !coverage ? 'Which lines have a test has not been measured yet.' : '',
      this.list() || !links.length ? '' : 'An arrow means “uses”. The number says how often.',
      measurement && !links.length && this.view().parts.length > 1 ? 'None of these parts uses another one.' : '',
      'A click on a part shows its files.',
      otherFiles ? `${count(otherFiles, 'changed file')} ${otherFiles === 1 ? 'is a test, a document or another file' : 'are tests, documents or other files'} outside these parts.` : '',
    ].filter(Boolean).join(' ');
  });
  /** What the drawing shows, in words, for readers who do not see it. */
  protected readonly sentences = computed(() => {
    const names = new Map(this.view().parts.map(part => [part.id, `${part.name} (${AREA_LABELS[part.area]})`]));
    return this.view().links.map(link => `${names.get(link.from)} uses ${names.get(link.to)} ${usesText(link.uses)}`);
  });

  constructor() {
    afterRenderEffect(onCleanup => {
      const host = this.body().nativeElement;
      const observer = new ResizeObserver(() => this.width.set(host.clientWidth));
      observer.observe(host);
      onCleanup(() => observer.disconnect());
    });
  }

  protected label(part: CardPart): string {
    const tested = this.view().coverage ? `, ${testedText(part)}` : '';
    return `${part.name}, ${AREA_LABELS[part.area]}, ${changeText(part)} lines${tested}. Show its files`;
  }

  protected quiet(arrow: PartArrow): boolean {
    const active = this.active();
    return active !== null && arrow.link.from !== active && arrow.link.to !== active;
  }

  protected onKey(event: Event, act: () => void): void {
    event.preventDefault();
    act();
  }

  protected readonly toggleMore = (): void => this.moreOpen.update(open => !open);
}
