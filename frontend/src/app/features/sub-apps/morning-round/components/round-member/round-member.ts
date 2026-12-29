import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, input, linkedSignal, viewChild } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { teamHref } from '../../../../../core/navigation/studio-route';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { NowTickService } from '../../../../../services/now-tick.service';
import { TaskService } from '../../../../../services/task.service';
import { ReportWidgetCardComponent } from '../../../../report-widgets';
import { MemberPlayerComponent } from '../../../../round-player';
import { SubAppRouteService } from '../../../services/sub-app-route.service';
import { SETUP } from '../../models/round-address';
import { studioPageOf } from '../../models/round-figures';
import { cardKeys, entryOf, madeBy, objectionsTo, oldFigures, pageText, roundTime, roundTitle, runStateOf, type RoundRunState, type SourceContext } from '../../models/round-page';
import { memberAsked, pageExcerpt, type AskedMember } from '../../models/round-ask';
import type { RoundProject } from '../../models/round-project';
import { notesFor, type NoteAuthor, type RoundRow } from '../../models/round-question';
import { lineOf, notStaffed, portraitOf, ready, seatLabel, type RoundSeat, type RoundStop } from '../../models/round-seat';
import { counted, inSentence, stampText } from '../../models/round-text';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundAnswersService } from '../../services/round-answers.service';
import { RoundAskComponent } from '../round-ask/round-ask';
import { RoundComparisonComponent } from '../round-comparison/round-comparison';
import { RoundKeyFiguresComponent } from '../round-key-figures/round-key-figures';
import { RoundLiveFigureComponent } from '../round-live-figure/round-live-figure';
import { RoundMadeComponent } from '../round-made/round-made';
import { RoundObjectionsComponent } from '../round-objections/round-objections';
import { RoundPeopleComponent } from '../round-people/round-people';
import { RoundPreparedComponent } from '../round-prepared/round-prepared';
import { RoundQuestionComponent } from '../round-question/round-question';
import { RoundReportTextComponent } from '../round-report-text/round-report-text';
import { RoundTalkComponent } from '../round-talk/round-talk';

interface TextQuery { readonly project: RoundProject; readonly instanceId: string; readonly before: string }

function sameQuery(a: TextQuery | undefined, b: TextQuery | undefined): boolean {
  return a?.project.id === b?.project.id && a?.instanceId === b?.instanceId && a?.before === b?.before;
}

/** The report of one role: headline, key figures, charts, the written text, the comparison and the open decisions. */
@Component({
  selector: 'app-round-member',
  imports: [
    MemberPlayerComponent, ReportWidgetCardComponent, RoundAskComponent, RoundComparisonComponent, RoundKeyFiguresComponent, RoundLiveFigureComponent, RoundMadeComponent,
    RoundObjectionsComponent, RoundPeopleComponent, RoundPreparedComponent, RoundQuestionComponent, RoundReportTextComponent, RoundTalkComponent, StatusIndicatorComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-member.html',
  styleUrl: './round-member.scss',
})
export class RoundMemberComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly tasks = inject(TaskService);
  private readonly injector = inject(Injector);
  protected readonly round = inject(MorningRoundService);
  protected readonly answers = inject(RoundAnswersService);
  protected readonly now = inject(NowTickService).now;

  readonly seat = input.required<RoundSeat>();
  /** All six members in the order of the round. */
  readonly stops = input.required<readonly RoundStop[]>();
  readonly project = input.required<RoundProject>();
  readonly overviewHref = input.required<string>();
  readonly minutesHref = input.required<string>();

  protected readonly member = computed(() => ready(this.seat().member));
  protected readonly absent = computed(() => notStaffed(this.seat()));
  protected readonly figure = computed(() => ready(this.seat().figure));
  protected readonly portrait = computed(() => portraitOf(this.seat()));
  protected readonly line = computed(() => lineOf(this.seat()));
  protected readonly page = computed(() => {
    const { label, route } = studioPageOf(this.seat().role.figure, this.project());
    return { label, href: withRouteSegment(window.location.hash, route) };
  });
  protected readonly setupHref = computed(() => this.route.href(this.round.subPath(this.project(), SETUP)));
  protected readonly roleSetupHref = computed(() => this.route.href(this.round.subPath(this.project(), SETUP, this.seat().role.id)));

  // The round and the text of this member.
  private readonly texts = computed(() => ready(this.round.texts()));
  private readonly runs = computed(() => ready(this.round.runs()) ?? []);
  private readonly entry = computed(() => {
    const member = this.member();
    return member && entryOf(this.texts(), member.id);
  });
  /** Set while the newest round has no text of this member: then the last one of the days before is shown. */
  private readonly earlierQuery = computed<TextQuery | undefined>(() => {
    const before = this.texts()?.date;
    const member = this.member();
    return member && before && !this.entry()?.text ? { project: this.project(), instanceId: member.id, before } : undefined;
  }, { equal: sameQuery });
  private readonly earlier = rxResource({
    params: () => this.earlierQuery(), stream: ({ params }) => this.round.earlierText(params.project, params.instanceId, params.before),
  });
  private readonly stored = computed(() => this.entry()?.text ?? (this.earlierQuery() && this.earlier.hasValue() ? this.earlier.value() : null));
  protected readonly text = computed(() => {
    const stored = this.stored();
    return stored && pageText(stored);
  });
  protected readonly textState = computed(() => {
    if (this.text()) return 'ready';
    const state = this.round.texts().state;
    if (state !== 'ready') return state;
    return !this.earlierQuery() ? 'none' : this.earlier.status() === 'error' ? 'failed' : this.earlier.hasValue() ? 'none' : 'loading';
  });
  protected readonly head = computed(() => {
    const answer = this.texts();
    return answer ? { title: roundTitle(answer.date, this.round.today()), time: roundTime(answer, new Date(this.now())) } : { title: 'Morning round', time: '' };
  });
  private readonly isToday = computed(() => (this.texts()?.date ?? '') >= this.round.today());
  protected readonly state = computed<RoundRunState>(() => {
    const member = this.member();
    return member ? runStateOf(this.entry(), this.runs(), member.id, this.isToday()) : { kind: 'normal' };
  });
  protected readonly failure = computed(() => {
    const state = this.state();
    return state.kind === 'failed' ? { reason: state.reason, time: this.stamp(state.atUtc) } : null;
  });
  protected readonly made = computed(() => {
    const member = this.member();
    return member && this.text() ? madeBy(this.runs(), member.id) : null;
  });
  protected readonly runsFailed = computed(() => !!this.text() && this.round.runs().state === 'failed');
  protected readonly oldFigures = computed(() => {
    const stored = this.stored();
    return stored ? oldFigures(stored, this.figure()) : [];
  });
  /** They belong to the text of this round, never to one of an earlier day. */
  protected readonly objections = computed(() => {
    const entry = this.entry();
    return entry?.text && entry.instanceId ? objectionsTo(this.texts(), entry.instanceId) : [];
  });
  private readonly cards = rxResource({
    params: () => cardKeys(this.text(), this.objections()).join(' ') || undefined, stream: ({ params }) => this.tasks.getReferenceStatuses(params.split(' ')),
  });
  protected readonly sources = computed<SourceContext>(() => ({
    project: this.project(), memberId: this.member()?.id ?? '', cards: this.cards.hasValue() ? this.cards.value() : [],
  }));

  /** The newest regular report; it speaks while the round has no text. */
  protected readonly report = computed(() => {
    const member = this.member();
    return member && ready(member.report);
  });

  // The spoken report: only a text of today is offered, not the last one of the days before.
  protected readonly spoken = computed(() => this.isToday() && !!this.entry()?.text);
  private readonly listenCard = viewChild<ElementRef<HTMLElement>>('listenCard');
  private readonly player = viewChild(MemberPlayerComponent);
  /** The length the player shows on its own button; empty while it has nothing to play. The brackets read its protected members. */
  protected readonly listenTime = computed(() => {
    const player = this.player();
    return player?.['host'].ready() ? player['time']() : '';
  });

  // A question to the member.
  protected readonly asked = computed<AskedMember | null>(() => {
    const member = this.member();
    return member && memberAsked(member.id, member.name, this.seat().role);
  }, { equal: (a, b) => a?.id === b?.id && a?.name === b?.name && a?.page === b?.page });
  /** Every prepared question opened on this page, also when it is closed again; a new text starts over. */
  protected readonly opened = linkedSignal<string, readonly number[]>({
    source: () => `${this.member()?.id} ${this.text()?.writtenAtUtc}`, computation: () => [],
  });
  /** What the page says and which prepared answers were opened. */
  protected readonly excerpt = computed(() => {
    const questions = this.text()?.questions ?? [];
    return pageExcerpt(this.member()?.name ?? '', this.text()?.headline ?? this.report()?.sentence ?? '', this.opened().map(index => questions[index]));
  });

  // Figures and charts.
  protected readonly board = computed(() => ready(this.round.board())?.members.find(row => row.roleId === this.seat().role.id) ?? null);
  protected readonly widgets = computed(() => {
    const board = this.board();
    return board ? board.report.flatMap(id => board.widgets.find(widget => widget.id === id) ?? []) : [];
  });

  // Decisions and the way through the round.
  /** Answered elsewhere or sent: such a question stands in the minutes only. */
  protected readonly questions = computed(() => this.answers.of(this.seat().role.id).filter(row => row.waiting));
  /** A question Studio answers elsewhere never goes to the minutes. */
  protected readonly answerable = computed(() => this.questions().some(row => row.question?.kind !== 'elsewhere'));
  /** Every member may explain a decision; the one of this page comes first. */
  private readonly authors = computed<readonly NoteAuthor[]>(() => {
    const own = this.member();
    const stored = this.stored();
    const others = this.stops().flatMap(({ seat }) => {
      const member = ready(seat.member);
      const text = member && member.id !== own?.id ? entryOf(this.texts(), member.id)?.text : null;
      return text ? [{ name: member!.name, text }] : [];
    });
    return own && stored ? [{ name: own.name, text: stored }, ...others] : others;
  });
  protected readonly open = computed(() => this.stops().find(stop => stop.current)?.open ?? 0);
  private readonly index = computed(() => this.stops().findIndex(stop => stop.current));
  protected readonly previous = computed(() => this.stops()[this.index() - 1] ?? null);
  protected readonly next = computed(() => this.stops()[this.index() + 1] ?? null);

  protected readonly seatLabel = seatLabel;
  protected readonly inSentence = inSentence;
  protected readonly counted = counted;
  protected readonly reportHref = computed(() => this.teamHref(this.report()?.id));
  protected readonly memberHref = computed(() => this.teamHref());

  constructor() {
    this.round.openReports();
  }

  protected noteOpened(index: number): void {
    this.opened.update(opened => [...opened.filter(other => other !== index), index]);
  }

  protected notes(row: RoundRow) {
    return notesFor(row, this.answers.rows(), this.authors());
  }

  protected stamp(utc: string): string {
    return stampText(new Date(utc), new Date(this.now()));
  }

  /** Starts the player of the card and shows it. A report that plays already goes on. */
  protected listen(): void {
    const player = this.player();
    if (!player) return;
    // Within the click, or the browser refuses the sound.
    if (!player['host'].playing()) player['toggle']();
    // The card grows when the sound starts; the keyboard goes on from there, next to "Stop".
    afterNextRender(() => {
      const card = this.listenCard()?.nativeElement;
      card?.focus({ preventScroll: true });
      card?.scrollIntoView?.({ block: 'start' });
    }, { injector: this.injector });
  }

  protected retry(): void {
    this.round.retry();
    if (this.earlier.status() === 'error') this.earlier.reload();
  }

  /** The page of the member, open at one report, or the Team page while nobody holds the role. */
  private teamHref(reportId?: string): string {
    return teamHref({
      kind: 'team', teamMemberId: this.member()?.id ?? null, workspaceId: this.project().workspaceId, ...(reportId ? { reportId } : {}),
    }, window.location.hash);
  }
}
