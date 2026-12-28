import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ResultBarsComponent, decisionBadge, figure, outcomeBadge, resultBars } from '../../improvements';
import { PictureComparisonComponent } from '../../screenshots';
import type { JournalEntry } from '../models/journal.model';
import { KINDS, cardHref, decisionHref, responsibleText, sourceLinks, whenText } from '../models/journal-text';

/**
 * One opened entry: its facts, the full texts, the first picture pair of a
 * change, the values and the lesson of a check, or the way to a decision, and
 * the sources. The desktop and the phone show the same content.
 */
@Component({
  selector: 'app-journal-entry',
  imports: [PictureComparisonComponent, ResultBarsComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './journal-entry.html',
  styleUrl: './journal-entry.scss',
})
export class JournalEntryComponent {
  readonly entry = input.required<JournalEntry>();
  /** The days count from this time. */
  readonly now = input.required<Date>();
  /** On the phone the page shows the title and the way to the decision, and links lead to phone pages. */
  readonly phone = input(false);

  protected readonly kind = computed(() => KINDS[this.entry().kind]);
  protected readonly facts = computed(() => {
    const entry = this.entry();
    const responsible = responsibleText(entry.responsible);
    return [whenText(entry.at, this.now()), entry.project, responsible && `Responsible: ${responsible}`].filter(Boolean).join(' · ');
  });
  protected readonly pairs = computed(() => {
    const picture = this.entry().picture;
    return picture ? [picture.pair] : [];
  });
  protected readonly bars = computed(() => {
    const result = this.entry().result;
    return result ? resultBars(result.before, result.after) : [];
  });
  protected readonly outcome = computed(() => outcomeBadge(this.entry().result?.outcome ?? null));
  protected readonly decided = computed(() => decisionBadge(this.entry().result?.lesson ?? null));
  protected readonly decision = computed(() => this.phone() ? null : decisionHref(this.entry(), false));
  protected readonly sources = computed(() => sourceLinks(this.entry(), this.phone()));
  protected readonly cardHref = cardHref;
  protected readonly figure = figure;
}
