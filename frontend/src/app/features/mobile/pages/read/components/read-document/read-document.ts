import { HttpErrorResponse } from '@angular/common/http';
import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal, untracked, viewChild,
} from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { filter, map, switchMap, take, type Observable, type Subscription } from 'rxjs';
import type { WorkbenchDecisionResult } from '../../../../../../models/project-docs.model';
import { AuthSessionState } from '../../../../../../services/auth.service';
import { ProjectDocsService } from '../../../../../../services/project-docs.service';
import type { DocumentHeading } from '../../../../../../services/sandboxed-html-reading';
import {
  DECISION_OWNER, DossierDecisionStateStore, DossierReportFrameComponent, changedQuestion, reportResponses, type ReportReading,
} from '../../../../../dossier-reader';
import { ReleasePagesService } from '../../../../../release-pages';
import { MobileSheetComponent } from '../../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../../kit/mobile-state/mobile-state';
import { MobileRouteService } from '../../../../services/mobile-route.service';
import { documentContent, releaseContent, reportContent, type ReadingContent } from '../../models/reading-content';
import { READ_TO_END, RELEASE_PATH, REPORT_PATH, count, minutesLeft, versionOf } from '../../models/reading-item';
import { readingQuestions } from '../../models/reading-questions';
import { ReadingListStore, isOffline } from '../../state/reading-list.store';
import { ReadingMemoryStore, type ReadingSegment, type ReadingTextSize } from '../../state/reading-memory.store';
import { ReadQuestionsComponent } from '../read-questions/read-questions';

type ReaderState = 'loading' | 'ready' | 'offline' | 'gone' | 'denied' | 'error';

const SEGMENTS: readonly SegmentedOption<ReadingSegment>[] = [
  { value: 'short', label: 'Short', testid: 'read-segment-short' },
  { value: 'full', label: 'Full', testid: 'read-segment-full' },
  { value: 'contents', label: 'Contents', testid: 'read-segment-contents' },
];
const SIZES: readonly SegmentedOption<ReadingTextSize>[] = [
  { value: 'small', label: 'Small', testid: 'read-size-small' },
  { value: 'medium', label: 'Medium', testid: 'read-size-medium' },
  { value: 'large', label: 'Large', testid: 'read-size-large' },
];
/** The kit's text sizes; the frame cannot read the Studio's tokens, so it gets their value. */
const SIZE_TOKENS: Readonly<Record<ReadingTextSize, string>> = {
  small: '--studio-mobile-body', medium: '--studio-mobile-card', large: '--studio-mobile-heading',
};

/** One document of the Read page: short version, full text and contents, with the questions inside (AGT-5396). */
@Component({
  selector: 'app-read-document',
  imports: [
    DossierReportFrameComponent, MobileSheetComponent, MobileStateComponent, PendingButtonDirective, ReadQuestionsComponent,
    SegmentedControlComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './read-document.html',
  styleUrl: './read-document.scss',
  host: {
    '[class.read-fills]': "content() !== null && segment() === 'full'",
    '(window:online)': "state() === 'offline' && load()",
  },
})
export class ReadDocumentComponent {
  readonly path = input.required<readonly string[]>();

  private readonly route = inject(MobileRouteService);
  private readonly list = inject(ReadingListStore);
  private readonly memory = inject(ReadingMemoryStore);
  private readonly docs = inject(ProjectDocsService);
  private readonly releasePages = inject(ReleasePagesService);
  private readonly decisions = inject(DossierDecisionStateStore);
  private readonly session = inject(AuthSessionState);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly questionCards = viewChild('questionCards', { read: ElementRef<HTMLElement> });
  private readonly sentMessage = viewChild<ElementRef<HTMLElement>>('sentMessage');
  private readonly listState = toObservable(this.list.state);

  protected readonly segments = SEGMENTS;
  protected readonly sizes = SIZES;
  protected readonly plural = count;
  readonly content = signal<ReadingContent | null>(null);
  readonly state = signal<ReaderState>('loading');
  protected readonly sizeOpen = signal(false);
  protected readonly notice = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected readonly sent = signal<string | null>(null);
  protected readonly sendError = signal<string | null>(null);

  private readonly key = signal('');
  private readonly mark = computed(() => this.memory.marks()[this.key()]);
  protected readonly segment = computed(() => this.mark()?.segment ?? 'short');
  protected readonly textSize = computed(() => this.mark()?.textSize ?? 'medium');
  private readonly progress = computed(() => this.mark()?.progress ?? 0);
  protected readonly percent = computed(() => Math.round(this.progress() * 100));
  protected readonly timeLeft = computed(() => {
    const content = this.content();
    if (!content) return '';
    return this.progress() >= READ_TO_END ? 'Read' : `${count(minutesLeft(content.minutes, this.progress()), 'minute')} left`;
  });

  private readonly heading = signal<DocumentHeading | null>(null);
  protected readonly reading = computed<ReportReading>(() => {
    // Opening the full text again starts at the place reached before.
    this.segment();
    return { size: tokenValue(SIZE_TOKENS[this.textSize()]), position: untracked(this.progress), heading: this.heading() };
  });

  private readonly answered = computed<ReadonlySet<string>>(() => new Set(this.mark()?.answered ?? []));
  private readonly decisionStates = computed(() => {
    const content = this.content();
    return content?.projectName && content.document.workbench.openDecisionCount
      ? this.decisions.states(content.projectName, content.document) : [];
  });
  protected readonly questions = computed(() => {
    const content = this.content();
    return content ? readingQuestions(content.document, this.decisionStates(), this.answered()) : [];
  });
  protected readonly answerable = computed(() => this.questions().filter(question => question.options.length > 0).length);
  protected readonly toSend = computed(() => this.questions().filter(question => question.choice.length > 0).map(question => question.id));
  protected readonly reportAnswers = computed(() => reportResponses(this.decisionStates()), {
    equal: (a, b) => JSON.stringify(a) === JSON.stringify(b),
  });
  private request: Subscription | null = null;

  constructor() {
    effect(() => {
      this.path();
      untracked(() => this.load());
    });
    inject(DestroyRef).onDestroy(() => this.request?.unsubscribe());
  }

  load(): void {
    this.request?.unsubscribe();
    this.content.set(null);
    this.state.set('loading');
    this.notice.set(null);
    this.sent.set(null);
    this.sendError.set(null);
    this.busy.set(false);
    this.heading.set(null);
    let answered = false;
    this.request = this.read().subscribe({
      next: content => {
        answered = true;
        if (!content) {
          this.state.set('gone');
          return;
        }
        this.memory.open(this.key());
        this.content.set(content);
        this.state.set('ready');
      },
      error: error => this.state.set(isOffline(error) ? 'offline' : failureState(error)),
      complete: () => { if (!answered) this.state.set('denied'); },
    });
  }

  protected back(): void {
    this.route.up([]);
  }

  protected show(segment: ReadingSegment): void {
    this.heading.set(null);
    this.notice.set(null);
    this.openSegment(segment);
  }

  protected jump(heading: DocumentHeading): void {
    this.heading.set(heading);
    this.openSegment('full');
  }

  protected toQuestions(): void {
    this.show('short');
    afterNextRender(() => this.questionCards()?.nativeElement.scrollIntoView({ block: 'start' }), { injector: this.injector });
  }

  protected setTextSize(textSize: ReadingTextSize): void {
    this.memory.update(this.key(), { textSize });
  }

  protected remember(progress: number): void {
    const content = this.content();
    if (!content) return;
    this.memory.update(this.key(), { progress, ...(progress >= READ_TO_END ? { readVersion: versionOf(content.version) } : {}) });
  }

  /** A link to another page: a document of the list opens here, any other page only in the full Studio. */
  protected openPage(page: string | null): void {
    const project = this.path()[0];
    const document = page?.split('/').slice(0, -1).reverse()
      .map(folder => this.list.find(project, folder)).find(item => item !== null);
    if (document) this.route.open('read', document.path);
    else this.notice.set('This page opens only in the full Studio.');
  }

  protected pick({ questionId, optionIds }: { questionId: string; optionIds: readonly string[] }): void {
    const content = this.content();
    if (!content?.projectName || this.busy()) return;
    this.decisions.mark(content.projectName, content.document, questionId, optionIds);
    this.answer(questionId, optionIds.length > 0);
  }

  /** A choice made on the inline controls of the full text. */
  protected onReportChange(value: unknown): void {
    const content = this.content();
    if (!content?.projectName || this.busy()) return;
    const before = this.reportAnswers();
    const after = this.decisions.fromReport(content.projectName, content.document, value);
    const changed = after && changedQuestion(before, after);
    if (changed) this.answer(changed, after.some(response => response.decisionId === changed && response.selectedOptionIds.length > 0));
  }

  protected send(): void {
    const content = this.content();
    const questionIds = this.toSend();
    if (!content?.projectName || this.busy() || questionIds.length === 0) return;
    this.busy.set(true);
    this.sent.set(null);
    this.sendError.set(null);
    const user = this.session.status()?.user;
    this.request?.unsubscribe();
    this.request = this.decisions.confirm(content.projectName, content.document, questionIds, user?.displayName || DECISION_OWNER).subscribe({
      next: result => {
        this.content.set(withResult(content, result));
        this.memory.update(this.key(), { answered: [...this.answered()].filter(id => !questionIds.includes(id)) });
        this.sent.set(questionIds.length === 1 ? 'Your answer is saved.' : `Your ${questionIds.length} answers are saved.`);
        // The message stands above the questions; the button that sent the answer may be far below it.
        afterNextRender(() => this.sentMessage()?.nativeElement.scrollIntoView({ block: 'center' }), { injector: this.injector });
        this.list.refresh();
        this.reload();
      },
      error: error => {
        this.sendError.set(sendFailure(error));
        // The document changed or its state is unknown: read it again, so the next try starts from what is stored.
        if (isOffline(error)) this.busy.set(false);
        else this.reload();
      },
    });
  }

  /** Reads the document again without leaving the page; the shown one stays when that fails. */
  private reload(): void {
    this.request = this.read().subscribe({
      next: content => {
        if (!content) return;
        // An own answer changes the date of the document, not whether the person has read it.
        if (this.mark()?.readVersion) this.memory.update(this.key(), { readVersion: versionOf(content.version) });
        this.content.set(content);
      },
      error: () => this.busy.set(false),
      complete: () => this.busy.set(false),
    });
  }

  private answer(questionId: string, chosen: boolean): void {
    const answered = [...this.answered()].filter(id => id !== questionId);
    this.sent.set(null);
    this.sendError.set(null);
    this.memory.update(this.key(), { answered: chosen ? [...answered, questionId] : answered });
  }

  private openSegment(segment: ReadingSegment): void {
    this.memory.update(this.key(), { segment });
    // The segments share the page's scroll area; each starts at its top.
    const scroller = this.host.nativeElement.closest('.m-scroll');
    if (scroller) scroller.scrollTop = 0;
  }

  private read(): Observable<ReadingContent | null> {
    const path = this.path();
    this.key.set(path.join('/'));
    if (path.length === 3 && path[0] === RELEASE_PATH)
      return this.releasePages.page(path[1], path[2]).pipe(map(page => releaseContent(page, path[1])));
    if (path.length === 3 && path[0] === REPORT_PATH)
      return this.list.report(path[1], path[2]).pipe(map(found => found && reportContent(path[1], found.report, found.member)));
    // The list knows the project's name, the reading time and the change date; without it the address alone must do.
    this.list.ensureLoaded();
    return this.listState.pipe(filter(state => state !== 'loading'), take(1), switchMap(() => {
      const item = this.list.find(path[0], path[1]);
      if (item) this.key.set(item.path.join('/'));
      const project = item?.project?.name ?? path[0];
      return this.docs.getWorkbench(project, item?.document?.id ?? path[1]).pipe(
        map(document => documentContent(document, item, project)));
    }));
  }
}

function withResult(content: ReadingContent, result: WorkbenchDecisionResult): ReadingContent {
  const { document } = content;
  return { ...content, document: {
    ...document, revision: result.revision, fingerprint: result.fingerprint,
    workbench: { ...document.workbench, recordedResponses: result.responses },
  } };
}

function failureState(error: unknown): ReaderState {
  const status = error instanceof HttpErrorResponse ? error.status : null;
  return status === 404 ? 'gone' : status === 403 ? 'denied' : 'error';
}

function sendFailure(error: unknown): string {
  const status = error instanceof HttpErrorResponse ? error.status : null;
  if (status === 0) return 'There is no connection. Your answer stays on this phone. Send it again later.';
  if (status === 403) return 'Your account may not answer questions here. Your answer stays on this phone.';
  if (status === 409) return 'The document has changed. Check your answer and send it again.';
  return 'Your answer could not be sent. It stays on this phone. Try again.';
}

function tokenValue(token: string): string {
  return getComputedStyle(document.documentElement).getPropertyValue(token).trim() || '17px';
}
