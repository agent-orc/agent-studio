import { CurrencyPipe, DatePipe, DecimalPipe, JsonPipe, NgTemplateOutlet, TitleCasePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription } from 'rxjs';
import { magazineHref, teamHref } from '../../studio-shell/services/studio-route';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { DecisionVersionsComponent } from '../decision-versions/decision-versions.component';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { decisionChoice, decisionRecordUrl, sourceRows, teamFlow, type DecisionContext, type DecisionCost, type DecisionRecord } from '../decision-record';
import { ChangeConsequencesComponent } from '../../change-impact/change-consequences/change-consequences.component';
import { ChangeComparisonComponent } from '../change-comparison/change-comparison.component';
import { ChangeEffectComponent } from '../change-effect/change-effect.component';
import { MemberButtonComponent } from '../../member-menu';
import { TeamDecisionFlowComponent } from '../team-decision-flow/team-decision-flow.component';
import { RevertProposalComponent } from '../revert-proposal/revert-proposal.component';
import { MemberPresentationApprovalComponent, PRESENTATION_PROPOSAL } from '../../member-presentation';
import { ChangeWatchStepComponent } from '../change-watch-step/change-watch-step.component';

@Component({
  selector: 'app-decision-record-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, TitleCasePipe, DecimalPipe, CurrencyPipe, JsonPipe, NgTemplateOutlet,
    LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent, OwnerStepUpComponent, DecisionVersionsComponent,
    ChangeConsequencesComponent, ChangeComparisonComponent, ChangeEffectComponent, TeamDecisionFlowComponent,
    RevertProposalComponent, ChangeWatchStepComponent, MemberButtonComponent, MemberPresentationApprovalComponent],
  templateUrl: './decision-record-view.component.html',
  styleUrl: './decision-record-view.component.scss',
})
export class DecisionRecordViewComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly id = input.required<string>();
  protected readonly record = signal<DecisionRecord | null>(null);
  protected readonly context = signal<DecisionContext | null>(null);
  protected readonly cost = signal<DecisionCost | null>(null);
  protected readonly error = signal('');
  protected readonly contextError = signal(false);
  protected readonly costError = signal(false);
  protected readonly choice = decisionChoice;
  protected readonly sources = computed(() => sourceRows(this.record()?.deciders ?? []));
  protected readonly team = computed(() => {
    const record = this.record();
    return record ? teamFlow(record) : null;
  });
  protected readonly teamVersions = computed(() => this.record()?.versions?.filter(version => version.kind === 'team') ?? []);
  protected readonly replacement = signal('');
  protected readonly reason = signal('');
  protected readonly saving = signal(false);
  protected readonly saveError = signal('');
  protected readonly saved = signal(false);
  protected readonly approvalError = signal('');
  protected readonly verification = signal<StepUpTarget | null>(null);
  protected readonly teamChange = computed(() => this.record()?.timeline[0]?.teamChange);
  protected readonly teamApproval = computed(() => this.record()?.timeline[0]?.teamHireApproval);
  protected readonly consequences = computed(() => this.record()?.timeline[0]?.consequencesShown ?? null);
  /** AGT-4980: an open revert proposal of the Organisation department, answered by its addressee. */
  protected readonly revertProposal = computed(() => this.record()?.timeline[0]?.revertProposal ?? null);
  /** AGT-5580: a member's proposal for its own look and voice. */
  protected readonly presentation = computed(() => {
    const proposal = this.record()?.timeline[0]?.chatProposal;
    return proposal?.kind === PRESENTATION_PROPOSAL ? proposal : null;
  });

  /** AGT-4978: change and team-change records measure their effect before and after. */
  protected readonly isChange = computed(() => ['change', 'team-change'].includes(this.record()?.timeline[0]?.kind ?? ''));
  /** AGT-4979: a prompt or skill change offers a comparison run of its old and new version. */
  protected readonly isComparable = computed(() => this.record()?.timeline[0]?.kind === 'change'
    && ['prompt', 'skill'].includes(this.record()?.timeline[0]?.change?.objectKind ?? ''));
  protected readonly alternatives = computed(() => this.record()?.options.filter(option => option.id !== this.record()?.choice) ?? []);
  protected readonly showOverride = computed(() => this.context()?.canOverride && (this.record()?.status !== 'open'
    || ['prod-promotion-grounds', 'beta-release-grounds'].includes(this.record()?.timeline[0]?.kind ?? '') && this.record()?.timeline.at(-1)?.teamDecision?.role === 'outcome')
    && !this.teamApproval() && !this.revertProposal() && (!this.teamChange() || this.record()?.status === 'decided')
    && (this.alternatives().length > 0 || !this.record()?.options.length));
  protected readonly visiblePlaces = computed(() => {
    const record = this.record();
    const context = this.context();
    if (!record) return [];
    const places = record.places;
    const project = record.project ? encodeURIComponent(record.project) : null;
    const documents = [...new Set([...(places?.documentPaths ?? []), ...(places?.dossierPaths ?? []),
      ...(places?.dossierEntries ?? []).map(entry => entry.path)])];
    const articles = context?.articles ?? [];
    return [
      ...(places?.cardKeys ?? []).map(card => ({ kind: 'Card', label: card, href: this.cardLink(card) })),
      ...documents.map(path => ({ kind: 'Document', label: path, href: project
        ? `#/projects/${project}/wiki?page=${encodeURIComponent(path.replace(/^docs\//, ''))}` : null })),
      ...(places?.teamMemberIds ?? []).map(id => ({
        kind: 'Team member', label: id, href: teamHref({ kind: 'team', teamMemberId: id, workspaceId: context?.workspace ?? undefined }),
      })),
      ...articles.map(article => ({ kind: 'Magazine', label: article.title, href: magazineHref(article) })),
      ...(places?.magazineSlugs ?? []).filter(slug => !articles.some(article => article.slug === slug))
        .map(slug => ({ kind: 'Magazine', label: slug, href: null })),
    ];
  });
  private readonly reloads = signal(0);

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.id());
      this.reloads();
      this.record.set(null);
      this.context.set(null);
      this.cost.set(null);
      this.error.set('');
      this.contextError.set(false);
      this.costError.set(false);
      this.replacement.set('');
      this.reason.set('');
      this.saved.set(false);
      this.saveError.set('');
      this.approvalError.set('');
      this.verification.set(null);
      const requests = new Subscription();
      requests.add(this.http.get<DecisionRecord>(url).subscribe({
        next: value => {
          this.record.set(value);
          requests.add(this.http.get<DecisionContext>(url + '/context').subscribe({
            next: context => {
              this.context.set(context);
              if (context.canOverride && value.timeline[0]?.teamChange
                && value.timeline[0].deciders?.some(decider => decider.kind === 'team-member')) {
                requests.add(this.http.post(url + '/seen', null).subscribe({ error: () => this.contextError.set(true) }));
              }
            },
            error: () => this.contextError.set(true),
          }));
          requests.add(this.http.get<DecisionCost>(url + '/cost').subscribe({
            next: cost => this.cost.set(cost),
            error: () => this.costError.set(true),
          }));
        },
        error: (error: HttpErrorResponse) => this.error.set(error.status === 404
          ? 'Decision record is unavailable.' : 'The decision record could not be loaded.'),
      }));
      onCleanup(() => requests.unsubscribe());
    });
  }

  protected reload(): void { this.reloads.update(value => value + 1); }

  protected cardLink(card: string): string { return '#/tasks/' + encodeURIComponent(card); }

  protected duration(milliseconds: number): string {
    if (milliseconds < 1000) return `${milliseconds} ms`;
    const seconds = Math.floor(milliseconds / 1000);
    const minutes = Math.floor(seconds / 60);
    const hours = Math.floor(minutes / 60);
    const parts = [hours ? `${hours} h` : '', minutes % 60 ? `${minutes % 60} min` : '',
      seconds % 60 ? `${seconds % 60} s` : ''];
    return parts.filter(Boolean).join(' ');
  }

  protected saveOverride(): void {
    const record = this.record();
    const choice = this.teamChange() ? 'undo' : this.replacement().trim();
    const reason = this.reason().trim();
    if (!record || !this.showOverride() || this.saving() || !choice || choice === record.choice || !reason) return;
    this.saving.set(true);
    this.saved.set(false);
    this.saveError.set('');
    this.http.post<DecisionRecord>(decisionRecordUrl(record.id) + '/override', {
      expectedSteps: record.timeline.length, choice, reason,
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: updated => {
        if (this.record()?.id === record.id) {
          this.record.set(updated);
          this.replacement.set('');
          this.reason.set('');
          this.saved.set(true);
        }
        this.saving.set(false);
      },
      error: (error: HttpErrorResponse) => {
        this.saving.set(false);
        if (this.record()?.id === record.id) this.saveError.set(error.error?.message ?? 'The override could not be saved.');
      },
    });
  }

  protected approveHire(): void {
    const record = this.record();
    if (!record || record.status !== 'open' || !this.context()?.canOverride || this.saving()) return;
    this.saving.set(true);
    this.approvalError.set('');
    this.http.post<DecisionRecord>(decisionRecordUrl(record.id) + '/approve-team-hire', null)
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: updated => {
          if (this.record()?.id === record.id) this.record.set(updated);
          this.saving.set(false);
        },
        error: (error: HttpErrorResponse) => {
          this.saving.set(false);
          if (this.record()?.id !== record.id) return;
          this.verification.set(refusedStepUp(error, STEP_UP_ACTIONS.teamMemberChange,
            `You confirm: hire ${this.teamApproval()?.candidate ?? 'this candidate'}.`));
          this.approvalError.set(error.error?.message ?? 'The hire could not be approved.');
        },
      });
  }
}
