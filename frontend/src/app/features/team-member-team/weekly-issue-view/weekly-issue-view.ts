import { CurrencyPipe, DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, effect, inject, input, signal, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { firstValueFrom } from 'rxjs';
import { magazineHref } from '../../studio-shell/services/studio-route';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';

interface IssueStory { id: string; title: string; teamMember: string; role: string; importance: number;
  teaser: string | null; recommendedOption: string | null; deadlineUtc: string | null; articleRef?: string | null; needsOwner?: boolean | null;
  reason?: string | null; proposal?: string | null; kind?: string }
interface IssueSection { roleId: string; role: string; count: number; stories: IssueStory[]; teaser: string | null }
interface IssueWatchRow { id: string; group: string; label: string; state: string; importance: number; itemCount: number }
interface IssueTrendWeek { week: string; raised: number; accepted: number; tokensUsed: number;
  cardsDelivered: number; costPerAcceptedFinding: number | null; budgetUsePercent: number | null }
interface IssueArticle { scope: string; slug: string; revision: number; title: string;
  summary: string; teamMember: string; teamMemberId: string | null; role: string; reference?: string | null;
  leadImportance?: number | null }
interface IssueMonthlyReview { teamMemberId: string; teamMember: string; roleId: string; value: {
  weightedAcceptedPer100kTokens: number | null; costPerAcceptedUsd: number | null; noisePercent: number | null;
  misses: { name: string; url: string }[]; useful: number; notUseful: number;
  suggestions: { reason: string }[] } }
interface WeeklyIssue { id: string; workspaceId: string; kind: string; masthead: string; coverageLine: string;
  publishedAtUtc?: string; periodStart: string; periodEnd: string; lead: IssueStory | null;
  leadParagraph: string | null; sideStories: IssueStory[]; decisionsNeeded: IssueStory[];
  operationsWatch: IssueWatchRow[]; sections: IssueSection[]; trends: IssueTrendWeek[];
  corrections: IssueStory[]; colophon: string[]; editorSkipped: boolean; articles?: IssueArticle[];
  articleLead?: string | null; citedArticles?: IssueArticle[];
  /** AGT-4976 'Changes and effects': team changes, and other changes grouped per object and day. */
  teamChanges?: IssueChange[];
  reviewMonth: string | null; monthlyReview: IssueMonthlyReview[] }
/** AGT-4978: an entry of kind 'effect' reports a change made earlier whose effect window closed in the period. */
interface IssueChange { id: string; title: string; weeklyCostChangeUsd: number; kind?: 'team-change' | 'change' | 'effect';
  changes?: number; effect?: { state: string; outcome: string | null; afterRuns: number } | null;
  /** AGT-4980: the Organisation department's verdict after the window. */
  verdict?: { recommendation: 'keep' | 'watch-longer' | 'revert'; reason: string; revertProposalId?: string | null } | null }
const verdictLines: Record<string, string> = {
  keep: 'Organisation verdict: keep.', 'watch-longer': 'Organisation verdict: watch longer.',
  revert: 'Organisation verdict: revert proposed.',
};
const effectOutcomes: Record<string, string> = {
  'better': 'better', 'worse': 'worse', 'no-visible-effect': 'no visible effect',
  'not-attributable': 'not attributable, another change overlapped',
};
interface DeckBlock { kind: string; label: string; itemId: string | null; issueId: string;
  sourceField: string | null; value: string | null; role: string | null }
interface DeckSlide { id: string; layout: string; title: string; blocks: DeckBlock[]; speakerNotes: string | null }
interface PresenterDeck { id: string; workspaceId: string; kind: string; audience: string; issueIds: string[]; slides: DeckSlide[] }

@Component({ selector: 'app-weekly-issue-view', standalone: true, imports: [CurrencyPipe, DatePipe, DecimalPipe, NgTemplateOutlet, LoadingSurfaceComponent, MarkdownViewComponent],
  templateUrl: './weekly-issue-view.html', styleUrl: './weekly-issue-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class WeeklyIssueViewComponent {
  readonly workspaceId = input.required<string>();
  readonly issueId = input<string>();
  readonly compact = input(false);
  /** AGT-4976: the line under a grouped change of one object on one day. */
  /** AGT-4978: the measured effect after the entry's line, worded as the HTML and Markdown issues word it. */
  protected effectLine(change: IssueChange): string {
    const effect = change.effect;
    if (!effect) return '';
    const text = effect.outcome ? `Effect: ${effectOutcomes[effect.outcome] ?? effect.outcome}.`
      : effect.state === 'still-measuring' ? 'Effect: still measuring after 60 days.'
        : `Effect: measuring, ${effect.afterRuns} affected runs so far.`;
    return change.kind === 'effect' ? text : ' ' + text;
  }
  /** AGT-4980: worded as the HTML and Markdown issues word it. */
  protected verdictLine(change: IssueChange): string {
    return change.verdict ? ' ' + (verdictLines[change.verdict.recommendation] ?? verdictLines['keep']) : '';
  }
  protected versionCount(changes?: number): string {
    return (changes ?? 1) === 1 ? 'One new version.' : `${changes} new versions on this day.`;
  }
  private readonly http = inject(HttpClient);
  private readonly tabs = inject(StudioTabStateService);
  readonly issues = signal<WeeklyIssue[]>([]);
  readonly latestWeeklies = computed(() => this.issues().filter(issue => issue.kind === 'weekly').slice(0, 3));
  readonly selected = computed(() => {
    const id = this.issueId();
    const rows = this.issues();
    return id ? rows.find(issue => issue.id === id) : rows.find(issue => issue.kind === 'weekly') ?? rows[0];
  });
  readonly articles = computed(() => this.selected()?.articles ?? []);
  private readonly articleLead = computed(() => this.articles().find(article => article.reference === this.selected()?.articleLead
    && !!article.reference));
  readonly dailyLead = computed(() => this.selected()?.kind === 'daily' ? this.articleLead() : undefined);
  readonly lead = computed(() => this.selected()?.kind === 'weekly' ? this.articleLead() : undefined);
  readonly cover = computed(() => {
    const lead = this.lead();
    return lead ? [lead, ...this.articles().filter(article => article !== lead).slice(0, 2)] : [];
  });
  readonly supplementalArticles = computed(() => {
    const cited = this.selected()?.citedArticles ?? [];
    return this.lead() ? cited : [...this.articles(), ...cited];
  });
  readonly findings = computed(() => this.selected()?.sections.flatMap(section => section.stories) ?? []);
  readonly ownerRequests = computed(() => this.findings().filter(story => story.articleRef && story.needsOwner));
  readonly criticalOverflow = computed(() => this.findings().filter(story => story.importance >= 90));
  private readonly citations = computed(() => new Map(
    [...this.articles(), ...(this.selected()?.citedArticles ?? [])]
      .filter(article => article.reference)
      .map(article => [article.reference, article]),
  ));
  readonly dailyLeadBody = signal('');
  readonly dailyLeadError = signal(false);
  readonly loading = signal(false);
  readonly loadError = signal('');
  readonly exportError = signal('');
  readonly decks = signal<PresenterDeck[]>([]);
  readonly selectedDeck = signal<PresenterDeck | null>(null);
  readonly slideIndex = signal(0);
  private readonly issueTitle = viewChild<ElementRef<HTMLHeadingElement>>('issueTitle');
  private readonly deckClose = viewChild<ElementRef<HTMLButtonElement>>('deckClose');
  private deckTrigger?: HTMLElement;

  constructor() {
    effect(onCleanup => {
      const id = this.workspaceId();
      const compact = this.compact();
      this.issues.set([]);
      this.decks.set([]);
      this.loadError.set('');
      this.loading.set(true);
      const root = `/api/workspaces/${encodeURIComponent(id)}/team-members`;
      const issues = this.http.get<WeeklyIssue[]>(`${root}/issues`).subscribe({
        next: rows => { this.issues.set(rows); this.loading.set(false); },
        error: () => { this.loadError.set('Magazine issues could not be loaded.'); this.loading.set(false); },
      });
      const decks = compact ? undefined : this.http.get<PresenterDeck[]>(`${root}/decks`).subscribe({
        next: rows => this.decks.set(rows), error: () => this.decks.set([]),
      });
      onCleanup(() => { issues.unsubscribe(); decks?.unsubscribe(); });
    });
    effect(() => {
      this.workspaceId();
      this.issueId();
      this.selectedDeck.set(null);
      this.deckTrigger = undefined;
      this.exportError.set('');
    });
    effect(onCleanup => {
      const lead = this.dailyLead();
      this.dailyLeadBody.set('');
      this.dailyLeadError.set(false);
      if (!lead) return;
      const path = `/api/magazine/${encodeURIComponent(lead.scope)}/${encodeURIComponent(lead.slug)}`;
      const subscription = this.http.get<{ body: string }>(path, { params: { revision: lead.revision } }).subscribe({
        next: article => this.dailyLeadBody.set(article.body.replaceAll('<', '&lt;').replaceAll('>', '&gt;')),
        error: () => this.dailyLeadError.set(true),
      });
      onCleanup(() => subscription.unsubscribe());
    });
    afterRenderEffect(() => this.deckClose()?.nativeElement.focus());
  }

  openMagazine(issue?: WeeklyIssue): void {
    this.tabs.open({ kind: 'team', teamMemberId: 'magazine', workspaceId: this.workspaceId(), issueId: issue?.id });
    const title = this.issueTitle()?.nativeElement;
    if (title) this.jumpTo(title);
  }

  articleLink(article: IssueArticle): string {
    const issue = this.selected();
    return magazineHref({
      ...article,
      fromIssue: issue ? { workspaceId: issue.workspaceId, issueId: issue.id } : undefined,
    }, window.location.hash);
  }

  storyArticle(story: IssueStory): IssueArticle | undefined {
    return this.citations().get(story.articleRef);
  }

  reportCount(issue: WeeklyIssue): number {
    return (issue.articles ?? []).filter(article => article.reference).length;
  }

  findingCount(issue: WeeklyIssue): number {
    return issue.sections.reduce((total, section) => total + section.stories.filter(story =>
      story.articleRef || story.kind === 'finding').length, 0);
  }

  jumpTo(heading: HTMLElement): void {
    heading.focus({ preventScroll: true });
    heading.scrollIntoView({ block: 'start' });
  }

  deckFor(issue: WeeklyIssue): PresenterDeck | undefined {
    return this.decks().find(deck => deck.kind === 'weekly' && deck.id === issue.id);
  }
  openDeck(deck: PresenterDeck, event: Event): void {
    if (!deck.slides.length) return;
    this.deckTrigger = event.currentTarget as HTMLElement;
    this.selectedDeck.set(deck);
    this.slideIndex.set(0);
  }
  closeDeck(): void {
    this.selectedDeck.set(null);
    this.deckTrigger?.focus();
    this.deckTrigger = undefined;
  }
  moveSlide(delta: number): void {
    const deck = this.selectedDeck();
    if (deck) this.slideIndex.set(Math.max(0, Math.min(deck.slides.length - 1, this.slideIndex() + delta)));
  }
  onKeydown(event: KeyboardEvent): void {
    if (!this.selectedDeck()) return;
    if (event.key === 'Escape') { this.closeDeck(); event.preventDefault(); return; }
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') { this.moveSlide(1); event.preventDefault(); }
    if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') { this.moveSlide(-1); event.preventDefault(); }
  }
  async exportDeck(deck: PresenterDeck, format: 'html' | 'pdf', audience: 'owner' | 'stakeholder'): Promise<void> {
    this.exportError.set('');
    const path = `/api/workspaces/${encodeURIComponent(deck.workspaceId)}/team-members/decks/${encodeURIComponent(deck.id)}/export?format=${format}&audience=${audience}`;
    try {
      const blob = await firstValueFrom(this.http.get(path, { responseType: 'blob' }));
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a'); anchor.href = url; anchor.download = `${deck.id}-${audience}.${format}`; anchor.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch { this.exportError.set('Deck export failed.'); }
  }
  async exportIssue(issue: WeeklyIssue): Promise<void> {
    this.exportError.set('');
    const path = `/api/workspaces/${encodeURIComponent(issue.workspaceId)}/team-members/issues/${encodeURIComponent(issue.id)}/export`;
    try {
      const html = await firstValueFrom(this.http.get(path, { responseType: 'text' }));
      const url = URL.createObjectURL(new Blob([html], { type: 'text/html;charset=utf-8' }));
      const anchor = document.createElement('a'); anchor.href = url; anchor.download = `${issue.id}.html`; anchor.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch { this.exportError.set('Issue export failed.'); }
  }
}
