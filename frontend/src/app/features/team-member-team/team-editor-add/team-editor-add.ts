import { CurrencyPipe, DatePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, OnInit, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { TeamMemberReportContentComponent } from '../team-member-report-content/team-member-report-content';
import { type TeamMemberReport } from '../team-member-team-view/team-member-team.model';
import { editorMemberMessage, editorPath, type TeamEditorMember, type TeamEditorState, type TeamScope } from '../team-editor.model';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';

interface Choice { id: string; name: string }
interface Answers {
  focus: string; roleId: string; placeId: string; autonomy: string; rhythmDays: number;
  weeklyBudgetUsd: number; reportsTo: string; limits: string;
}
interface Probation {
  id: string; name: string; earliestReviewUtc: string; reportId: string | null; answers: Answers;
}
interface PendingHire { id: string; candidate: string; name: string }
interface Brief {
  partner: string; gap: { summary: string } | null; suggested: Answers | null;
  roles: Choice[]; places: Choice[]; managers: Choice[];
  similarLowUsd: number | null; similarHighUsd: number | null; probations: Probation[]; pending: PendingHire[];
}
interface Candidate {
  id: string; name: string; role: string; model: string; level: string; rhythmDays: number; autonomy: string;
  thoroughness: number; speed: number; weeklyUsd: number; trialUsd: number | null; costBasis: string; coverNote: string;
}
interface Shortlist { id: string; answers: Answers; candidates: Candidate[] }
interface Trial { state: string; estimatedUsd: number; report: string | null; actualUsd: number | null }
interface Hire { member: TeamEditorMember; goal: string | null; team: TeamEditorState }
interface HireApproval { decisionId: string; status: 'pending-owner' }

@Component({
  selector: 'app-team-editor-add',
  imports: [CurrencyPipe, DatePipe, NgTemplateOutlet, FormsModule, OwnerStepUpComponent, PendingButtonDirective, TeamMemberReportContentComponent,
    ChangePreviewComponent],
  templateUrl: './team-editor-add.html',
  styleUrl: './team-editor-add.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorAddComponent implements OnInit {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly scope = input.required<TeamScope>();
  readonly members = input.required<readonly TeamEditorMember[]>();
  readonly inTeam = input.required<readonly string[]>();
  readonly added = output<TeamEditorMember>();
  readonly hired = output<Hire>();
  readonly reviewed = output<TeamEditorMember>();
  readonly closed = output<void>();

  protected readonly brief = signal<Brief | null>(null);
  protected readonly answers = signal<Answers | null>(null);
  protected readonly shortlist = signal<Shortlist | null>(null);
  protected readonly selected = signal<Candidate | null>(null);
  protected readonly trial = signal<Trial | null>(null);
  protected readonly probation = signal<Probation | null>(null);
  protected readonly report = signal<TeamMemberReport | null>(null);
  protected readonly adjusting = signal(false);
  protected readonly existingMode = signal(false);
  protected readonly existingId = signal('');
  protected readonly existing = computed(() => this.members()
    .filter(member => member.state !== 'retired' && !this.inTeam().includes(member.id)));
  protected readonly busy = signal(false);
  /** AGT-4977: a hire shows its consequences, including the team's weekly cost, before it is confirmed. */
  protected readonly hirePreview = signal<ChangePreviewRequest | null>(null);
  protected readonly verification = signal<StepUpTarget | null>(null);
  protected readonly error = signal('');
  protected readonly approval = signal<HireApproval | null>(null);

  ngOnInit(): void {
    this.request<Brief>('/brief', null, brief => {
      this.brief.set(brief);
      this.answers.set(brief.suggested);
    });
  }

  protected patch(change: Partial<Answers>): void {
    this.answers.update(answers => answers && { ...answers, ...change });
  }

  protected buildShortlist(): void {
    this.request<Shortlist>('/shortlist', this.answers(), list => this.shortlist.set(list));
  }

  protected choose(candidate: Candidate): void {
    this.selected.set(candidate);
    this.hirePreview.set(null);
    this.trial.set(null);
    this.verification.set(null);
    this.error.set('');
  }

  protected quote(): void {
    this.request<Trial>('/trial/quote', this.selection(), trial => this.trial.set(trial));
  }

  protected runTrial(estimate: number): void {
    this.request<Trial>('/trial', { ...this.selection(), estimatedUsd: estimate }, trial => this.trial.set(trial));
  }

  protected hire(): void {
    const { id, candidate } = this.selection();
    if (!id || !candidate) return;
    const scope = this.scope();
    this.hirePreview.set({
      kind: 'team', id: scope.projectId ? `${scope.workspaceId}:${scope.projectId}` : scope.workspaceId,
      change: { action: 'hire', shortlistId: id, candidate },
    });
  }

  protected confirmHire(previewId: string): void {
    this.confirm(this.selection(), previewId);
  }

  protected resumeHire(pending: PendingHire): void {
    this.confirm({ id: pending.id, candidate: pending.candidate });
  }

  private confirm(selection: { id?: string; candidate?: string }, previewId?: string): void {
    if (!selection.id || !selection.candidate) return;
    this.request<Hire | HireApproval>('/hire', selection, result => {
      this.hirePreview.set(null);
      if ('member' in result) this.hired.emit(result);
      else this.approval.set(result);
    }, previewId);
  }

  protected backToQuestions(): void {
    this.hirePreview.set(null);
    this.shortlist.set(null);
    this.selected.set(null);
    this.trial.set(null);
    this.error.set('');
    this.verification.set(null);
  }

  protected addExisting(): void {
    const member = this.existing().find(row => row.id === this.existingId());
    if (member) this.added.emit(member);
  }

  protected showReview(probation: Probation): void {
    this.probation.set(probation);
    this.report.set(null);
    this.answers.set(probation.answers);
    this.http.get<TeamMemberReport[]>(`/api/workspaces/${encodeURIComponent(this.scope().workspaceId)}/team-members/reports`)
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: reports => this.report.set(reports.find(report => report.id === probation.reportId) ?? null),
        error: failure => this.error.set(editorMemberMessage(failure, 'The Shadow report could not be loaded.')),
      });
  }

  protected review(choice: 'keep' | 'adjust' | 'retire'): void {
    const probation = this.probation();
    const answers = this.answers();
    this.request<TeamEditorMember>('/review', {
      memberId: probation?.id, reportId: probation?.reportId, choice,
      autonomy: answers?.autonomy, rhythmDays: answers?.rhythmDays, weeklyBudgetUsd: answers?.weeklyBudgetUsd,
      reportsTo: answers?.reportsTo, limits: answers?.limits,
    }, member => this.reviewed.emit(member));
  }

  private selection(): { id: string | undefined; candidate: string | undefined } {
    return { id: this.shortlist()?.id, candidate: this.selected()?.id };
  }

  private sentence(operation: string, body: unknown): string {
    if (operation === '/review') {
      const { choice } = body as { choice: string };
      return `You confirm: ${choice} ${this.probation()?.name ?? 'this team member'} after the Shadow period.`;
    }
    return `You confirm: hire ${this.selected()?.name ?? 'this candidate'}.`;
  }

  private request<T>(operation: string, body: unknown, apply: (result: T) => void, previewId?: string): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    this.http.post<T>(editorPath(this.scope()) + '/hiring' + operation, body, { headers: changePreviewHeaders(previewId) })
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: result => {
          this.busy.set(false);
          this.verification.set(null);
          apply(result);
        },
        error: failure => {
          this.busy.set(false);
          this.verification.set(refusedStepUp(failure, STEP_UP_ACTIONS.teamMemberChange, this.sentence(operation, body)));
          this.error.set(editorMemberMessage(failure, 'The People partner could not complete this request.'));
        },
      });
  }
}
