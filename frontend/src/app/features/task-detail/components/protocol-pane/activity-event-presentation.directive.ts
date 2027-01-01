import { TooltipController } from 'coding-agent-chat/shared';
import {
  AfterViewChecked,
  ApplicationRef,
  Directive,
  ElementRef,
  EnvironmentInjector,
  OnDestroy,
  inject,
  input,
} from '@angular/core';
import { ConversationViewComponent } from 'coding-agent-chat/conversation';
import type { ConversationEvent } from 'coding-agent-chat/core';
import {
  isPresentedRunnerGroupEvent,
  isPresentedToolBurstEvent,
  type PresentedRunnerGroupEvent,
  type PresentedToolBurstEvent,
  type RunnerGroupRow,
} from './activity-event-presentation';
import type { ArtifactGalleryMountController } from './artifact-gallery/artifact-gallery.lazy';

/**
 * Compatibility adapter for compact metadata that coding-agent-chat 0.3.2
 * does not render yet. The normal ToolBurstEvent stays intact, including its
 * expandable details; this directive only enriches the compact Studio row.
 */
@Directive({
  selector: 'cac-conversation-view[appActivityEventPresentation]',
  standalone: true,
})
export class ActivityEventPresentationDirective implements AfterViewChecked, OnDestroy {
  readonly events = input.required<readonly ConversationEvent[]>({
    alias: 'appActivityEventPresentation',
  });

  private readonly hints = inject(TooltipController);
  private readonly hintText = new WeakMap<HTMLElement, string>();
  private activeHint: HTMLElement | null = null;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly conversationView = inject(ConversationViewComponent, { self: true });
  private readonly applicationRef = inject(ApplicationRef);
  private readonly environmentInjector = inject(EnvironmentInjector);
  private galleryController: ArtifactGalleryMountController | null = null;
  private galleryControllerPromise: Promise<typeof import('./artifact-gallery/artifact-gallery.lazy')> | null = null;
  private destroyed = false;

  ngAfterViewChecked(): void {
    this.syncToolBursts();
    this.syncRunnerGroups();
    if (this.activeHint && !this.host.nativeElement.contains(this.activeHint)) {
      this.hints.hide(this.activeHint);
      this.activeHint = null;
    }
    void this.syncArtifactBlocks();
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    if (this.activeHint) this.hints.hide(this.activeHint);
    this.galleryController?.destroy();
    this.galleryController = null;
  }

  private syncToolBursts(): void {
    const events = this.events().filter(isPresentedToolBurstEvent);
    const chips = this.host.nativeElement.querySelectorAll<HTMLElement>(
      '[data-testid="tool-burst-chip"]',
    );

    chips.forEach((chip, index) => {
      const event = events[index];
      if (event) this.syncChip(chip, event);
    });
  }

  /**
   * The library renders every `system.status` row identically: a label chip,
   * an explanation, and its own "trace" button. A run of consecutive
   * runner-category facts collapsed into one `runner-group` event upstream
   * (see {@link groupConsecutiveRunnerStatus} in activity-event-presentation
   * .ts) still renders as one plain `<li>` from the library's point of view;
   * this patches that `<li>` into one heading ("Runner") with the per-fact
   * breakdown nested under a single disclosure, instead of the library
   * repeating a "RUNNER"-styled row per fact with its own trace button. The
   * library's own trace button is left in place - its `rawRange` now spans
   * the whole group, so it stays the one trace affordance for the block.
   * Inside the disclosure each fact gets a quiet per-row trace button that
   * emits the row's own `rawRange` through the view's `openTrace`. The
   * protocol pane listener currently opens Trace mode without focusing that
   * range, so the title promises Trace mode, not the line itself.
   */
  private syncRunnerGroups(): void {
    const groups = this.events().filter(isPresentedRunnerGroupEvent);
    const rows = this.host.nativeElement.querySelectorAll<HTMLElement>(
      '[data-testid="conversation-system-status"][data-category="runner-group"]',
    );
    rows.forEach((row, index) => {
      const event = groups[index];
      if (event) this.syncRunnerGroupRow(row, event);
    });
  }

  private syncRunnerGroupRow(row: HTMLElement, event: PresentedRunnerGroupEvent): void {
    // Rebuilding the nested list on every change-detection pass would churn
    // the DOM for no reason; the merged event id is stable across renders of
    // the same group, so a dataset guard makes this idempotent.
    if (row.dataset['runnerGroupSynced'] === event.id) return;
    row.dataset['runnerGroupSynced'] = event.id;

    const chip = row.querySelector<HTMLElement>('.status-row__chip');
    if (chip) chip.textContent = 'Runner';

    const text = row.querySelector<HTMLElement>('.status-row__text');
    if (text) {
      const count = event.runnerGroupRows.length;
      text.textContent = `${count} ${count === 1 ? 'update' : 'updates'}`;
    }

    row.querySelector('[data-testid="runner-group-detail"]')?.remove();

    const doc = row.ownerDocument;
    const detail = doc.createElement('details');
    detail.dataset['testid'] = 'runner-group-detail';
    detail.style.cssText = 'flex-basis:100%;margin-top:4px;';

    const summary = doc.createElement('summary');
    summary.textContent = `${event.runnerGroupRows.length} runner facts`;
    summary.style.cssText = 'cursor:pointer;font-size:11px;color:color-mix(in srgb,currentColor 66%,transparent);';
    detail.append(summary);

    const list = doc.createElement('dl');
    list.dataset['testid'] = 'runner-group-rows';
    list.style.cssText =
      'display:grid;grid-template-columns:max-content 1fr auto;align-items:baseline;gap:2px 10px;margin:4px 0 0;font-size:11.5px;';
    for (const fact of event.runnerGroupRows) {
      const dt = doc.createElement('dt');
      dt.textContent = fact.label;
      dt.style.cssText = 'font-weight:600;white-space:nowrap;';
      const dd = doc.createElement('dd');
      dd.textContent = fact.explanation;
      dd.dataset['testid'] = 'runner-group-row-explanation';
      dd.style.cssText = 'margin:0;color:color-mix(in srgb,currentColor 82%,transparent);';
      list.append(dt, dd, this.runnerRowTrace(doc, fact));
    }
    detail.append(list);
    row.append(detail);
  }

  private runnerRowTrace(doc: Document, fact: RunnerGroupRow): HTMLElement {
    const cell = doc.createElement('dd');
    cell.style.cssText = 'margin:0;';
    const button = doc.createElement('button');
    button.type = 'button';
    button.textContent = 'trace';
    button.dataset['testid'] = 'runner-group-row-trace';
    button.setAttribute('aria-label', `Open ${fact.label} in Trace mode`);
    this.attachHint(button, 'Open Trace mode');
    button.style.cssText =
      'padding:0 5px;border-radius:4px;border:1px solid color-mix(in srgb,currentColor 18%,transparent);background:transparent;cursor:pointer;font:inherit;font-size:10.5px;color:color-mix(in srgb,currentColor 66%,transparent);';
    button.addEventListener('click', () => this.conversationView.openTrace.emit(fact.rawRange));
    cell.append(button);
    return cell;
  }

  private async syncArtifactBlocks(): Promise<void> {
    const hasPresentedArtifacts = this.events().some((event) =>
      event.kind === 'artifact.image' && 'artifactPresentation' in event);
    if (!hasPresentedArtifacts) {
      this.galleryController?.destroy();
      this.galleryController = null;
      return;
    }

    const { ArtifactGalleryMountController } = await this.loadGalleryController();
    if (this.destroyed) return;
    this.galleryController ??= new ArtifactGalleryMountController(
      this.host.nativeElement,
      this.applicationRef,
      this.environmentInjector,
    );
    this.galleryController.sync(this.events());
  }

  private loadGalleryController(): Promise<typeof import('./artifact-gallery/artifact-gallery.lazy')> {
    this.galleryControllerPromise ??= import('./artifact-gallery/artifact-gallery.lazy');
    return this.galleryControllerPromise;
  }

  private syncChip(chip: HTMLElement, event: PresentedToolBurstEvent): void {
    chip.dataset['activityEventId'] = event.id;
    const row = chip.querySelector<HTMLElement>('[data-testid="tool-burst-row"]');
    const count = row?.querySelector<HTMLElement>('[data-testid="tool-burst-count"]');
    const summary = count?.parentElement;
    if (!row || !count || !summary) return;

    row.dataset['activitySummary'] = event.rowPresentation.kind;
    count.textContent = event.rowPresentation.primaryLabel;

    const failure = summary.querySelector<HTMLElement>('[data-testid="tool-burst-failures"]');
    this.syncSummaryPart(summary, failure, 'activity-tool-mix', event.rowPresentation.mixLabel);
    const filePart = this.syncSummaryPart(
      summary,
      failure,
      'activity-edit-files',
      event.rowPresentation.pathLabel,
    );
    if (filePart && event.rowPresentation.fileTooltip) {
      this.attachHint(filePart, event.rowPresentation.fileTooltip);
      filePart.setAttribute(
        'aria-label',
        `Edited files: ${event.rowPresentation.fileTooltip.replace(/\n/g, ', ')}`,
      );
    }

    if (failure) {
      failure.textContent = `· ${event.rowPresentation.outcomeLabel}`;
      this.removeSummaryPart(summary, 'activity-tool-outcome');
    } else {
      this.syncSummaryPart(
        summary,
        null,
        'activity-tool-outcome',
        event.rowPresentation.outcomeLabel,
      );
    }

    const expandedFiles = chip.querySelectorAll<HTMLElement>(
      '[data-testid="tool-burst-files"] code',
    );
    expandedFiles.forEach((file, index) => {
      const detail = event.fileDetails?.[index];
      if (!detail) return;
      this.attachHint(file, detail.fullPath);
      file.setAttribute('aria-label', `${detail.displayPath}. Full path: ${detail.fullPath}`);
    });
  }

  // These rows belong to the conversation renderer, outside Angular's template.
  // Reuse the controller behind cacTooltip and register listeners once per node.
  private attachHint(element: HTMLElement, text: string): void {
    const attached = this.hintText.has(element);
    this.hintText.set(element, text);
    if (attached) return;
    if (element.tabIndex < 0) element.tabIndex = 0;
    const show = () => {
      this.activeHint = element;
      this.hints.show(element, this.hintText.get(element)!);
    };
    const hide = () => {
      if (this.activeHint !== element) return;
      this.hints.hide(element);
      this.activeHint = null;
    };
    element.addEventListener('mouseenter', show);
    element.addEventListener('focus', show);
    element.addEventListener('mouseleave', hide);
    element.addEventListener('blur', hide);
    element.addEventListener('keydown', event => {
      if (event.key === 'Escape') hide();
    });
  }

  private syncSummaryPart(
    summary: HTMLElement,
    before: HTMLElement | null,
    testId: string,
    label: string | undefined,
  ): HTMLElement | null {
    let part = summary.querySelector<HTMLElement>(`[data-testid="${testId}"]`);
    if (!label) {
      part?.remove();
      return null;
    }
    if (!part) {
      part = summary.ownerDocument.createElement('span');
      part.dataset['testid'] = testId;
      summary.insertBefore(part, before);
    }
    part.textContent = `· ${label}`;
    return part;
  }

  private removeSummaryPart(summary: HTMLElement, testId: string): void {
    summary.querySelector<HTMLElement>(`[data-testid="${testId}"]`)?.remove();
  }
}
