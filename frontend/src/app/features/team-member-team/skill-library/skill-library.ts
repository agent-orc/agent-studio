import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient } from '@angular/common/http';
import { DatePipe } from '@angular/common';
import type { Subscription } from 'rxjs';
import { ChangeDetectionStrategy, Component, computed, effect, ElementRef, inject, input, output, signal, viewChild } from '@angular/core';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { laneName } from '../../../models/lane-presentation';
import { TaskState } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { editorMemberMessage } from '../team-editor.model';
import { SkillOutcomesComponent } from './skill-outcomes/skill-outcomes';
import {
  skillDetailPath, skillKindLabel, skillLibraryPath, skillReleaseLabel, skillRevisionProposalPath, skillUsageCardHref,
  type SkillLibraryDetail, type SkillLibraryEntry, type SkillRevisionProposal, type SkillVersionFindings,
} from './skill-library.model';

/**
 * AGT-5076: the Skill library. Lists every skill package the installation delivers and,
 * for the selected skill, the cards whose runs recorded it, newest first. A card's skill
 * link opens the library on that skill (AGT-5262), and each card row links back to its card.
 * Review findings that name the skill are listed per version, and "Propose revision" previews a
 * revision card for the owner role that is created through the task API after confirmation (AGT-5267).
 * Below both, the outcome figures of the selected skill per version and project (AGT-5263).
 */
@Component({
  selector: 'app-skill-library',
  imports: [AppTooltipDirective, DatePipe, LoadingSurfaceComponent, SkillOutcomesComponent, StatusIndicatorComponent],
  templateUrl: './skill-library.html',
  styleUrl: './skill-library.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SkillLibraryComponent {
  private readonly http = inject(HttpClient);
  private readonly tabs = inject(StudioTabStateService);
  private readonly tasks = inject(TaskService);
  readonly workspaceId = input.required<string>();
  readonly workspaceName = input.required<string>();
  readonly back = output<void>();

  protected readonly skills = signal<SkillLibraryEntry[] | null>(null);
  protected readonly selectedPackage = signal('');
  protected readonly detail = signal<SkillLibraryDetail | null>(null);
  protected readonly loadingList = signal(true);
  protected readonly loadingDetail = signal(false);
  protected readonly error = signal('');
  protected readonly detailError = signal('');
  protected readonly proposal = signal<SkillRevisionProposal | null>(null);
  protected readonly proposalProject = signal('');
  protected readonly proposalBusy = signal(false);
  protected readonly proposalError = signal('');
  protected readonly createdCard = signal<{ id: string; href: string | null } | null>(null);
  private readonly reloads = signal(0);
  private readonly detailHeading = viewChild<ElementRef<HTMLElement>>('detailHeading');
  private readonly proposalHeading = viewChild<ElementRef<HTMLElement>>('proposalHeading');
  /** The pending preview request; a newer skill selection cancels it. */
  private previewRequest: Subscription | null = null;

  protected readonly selected = computed(() => this.skills()?.find(entry => entry.package === this.selectedPackage()) ?? null);
  protected readonly releases = computed(() => {
    const current = this.detail()?.skill;
    return new Map((this.skills() ?? []).map(entry => {
      const status = current?.package === entry.package && current.version === entry.version
        ? current.status ?? entry.status : entry.status;
      return [entry.package, skillReleaseLabel(status)];
    }));
  });
  protected readonly errorCount = computed(() => this.skills()?.filter(entry => entry.error).length ?? 0);
  protected readonly kindLabel = skillKindLabel;
  protected readonly laneName = laneName;
  protected readonly cardHref = skillUsageCardHref;
  /** The skill a card's link asks for (`?skill=`), such as `studio/angular`. */
  private readonly requestedSkill = computed(() => {
    const tab = this.tabs.activeTab();
    return tab?.kind === 'team' && tab.teamMemberId === 'skills' ? tab.skillId ?? null : null;
  });
  /** The requested skill applies once per value, so it never overrides a later choice in the list. */
  private appliedSkill: string | null = null;

  constructor() {
    effect(onCleanup => {
      const workspaceId = this.workspaceId();
      this.reloads();
      this.loadingList.set(true);
      this.error.set('');
      const request = this.http.get<SkillLibraryEntry[]>(skillLibraryPath(workspaceId)).subscribe({
        next: skills => {
          this.skills.set(skills);
          const requested = this.requestedSkill();
          const match = requested && requested !== this.appliedSkill ? skills.find(entry => entry.id === requested) : undefined;
          if (match) {
            this.appliedSkill = requested;
            this.selectedPackage.set(match.package);
          } else if (!skills.some(entry => entry.package === this.selectedPackage())) {
            this.selectedPackage.set(skills[0]?.package ?? '');
          }
          this.loadingList.set(false);
        },
        error: failure => {
          this.error.set(editorMemberMessage(failure, 'The skill library could not be loaded.'));
          this.loadingList.set(false);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
    // A later skill link reuses the open library tab, so a new request selects without a list reload.
    effect(() => {
      const requested = this.requestedSkill();
      const match = requested && requested !== this.appliedSkill ? this.skills()?.find(entry => entry.id === requested) : undefined;
      if (!match) return;
      this.appliedSkill = requested;
      this.selectedPackage.set(match.package);
    });
    // An opened preview sits below the findings; focus brings it into view for keyboard and pointer users.
    effect(() => this.proposalHeading()?.nativeElement.focus());
    effect(onCleanup => {
      const skill = this.selected();
      this.detail.set(null);
      this.detailError.set('');
      this.proposal.set(null);
      this.proposalError.set('');
      this.createdCard.set(null);
      if (!skill?.id) return;
      this.loadingDetail.set(true);
      const request = this.http.get<SkillLibraryDetail>(skillDetailPath(this.workspaceId(), skill.id)).subscribe({
        next: detail => {
          this.detail.set(detail);
          this.loadingDetail.set(false);
        },
        error: failure => {
          this.detailError.set(editorMemberMessage(failure, 'The cards that used this skill could not be loaded.'));
          this.loadingDetail.set(false);
        },
      });
      // A newer selection cancels this request; it must not leave the panel loading.
      onCleanup(() => {
        request.unsubscribe();
        this.loadingDetail.set(false);
        this.cancelPreviewRequest();
      });
    });
  }

  /** Loads the revision card preview for one version's findings; nothing is created yet. */
  protected proposeRevision(group: SkillVersionFindings): void {
    const skillId = this.selected()?.id;
    if (!skillId || this.proposalBusy()) return;
    this.proposalBusy.set(true);
    this.proposalError.set('');
    this.createdCard.set(null);
    this.previewRequest = this.http.get<SkillRevisionProposal>(skillRevisionProposalPath(this.workspaceId(), skillId, group.version)).subscribe({
      next: proposal => {
        this.previewRequest = null;
        this.proposal.set(proposal);
        this.proposalProject.set(proposal.projects[0]?.id ?? '');
        this.proposalBusy.set(false);
      },
      error: failure => {
        this.previewRequest = null;
        this.proposalError.set(editorMemberMessage(failure, 'The revision card preview could not be loaded.'));
        this.proposalBusy.set(false);
      },
    });
  }

  /** A preview of the previous skill must not open under the next one, nor leave its button busy. */
  private cancelPreviewRequest(): void {
    if (!this.previewRequest) return;
    this.previewRequest.unsubscribe();
    this.previewRequest = null;
    this.proposalBusy.set(false);
  }

  /** Creates the previewed card in the Backlog of the chosen project through the task API. */
  protected confirmRevision(): void {
    const proposal = this.proposal();
    const project = this.proposalProject();
    const skillPackage = this.selectedPackage();
    if (!proposal || !project || this.proposalBusy()) return;
    this.proposalBusy.set(true);
    this.proposalError.set('');
    this.tasks.createJob({
      title: proposal.title,
      summary: proposal.summary,
      promptMarkdown: proposal.promptMarkdown,
      agent: 'claude',
      watchPath: project,
      targetState: TaskState.Backlog,
      kind: 'task',
      mode: 'coding',
      taskType: 'chore',
    }).subscribe({
      next: created => {
        this.proposalBusy.set(false);
        // The card exists either way; its confirmation shows only under the skill it revises.
        if (this.selectedPackage() !== skillPackage) return;
        this.createdCard.set({ id: created.id, href: this.cardHref({ cardKey: created.id, title: proposal.title }) });
        this.proposal.set(null);
      },
      error: failure => {
        this.proposalBusy.set(false);
        if (this.selectedPackage() !== skillPackage) return;
        this.proposalError.set(editorMemberMessage(failure, 'The revision card could not be created.'));
      },
    });
  }

  protected cancelRevision(): void {
    this.proposal.set(null);
    this.proposalError.set('');
  }

  protected reload(): void {
    this.reloads.update(count => count + 1);
  }

  protected select(entry: SkillLibraryEntry, moveFocus = false): void {
    this.selectedPackage.set(entry.package);
    if (moveFocus) queueMicrotask(() => this.detailHeading()?.nativeElement.focus());
  }

  /** Arrow keys move through the list; Enter on a row also moves focus to the detail panel. */
  protected onListKey(event: KeyboardEvent, index: number): void {
    const skills = this.skills() ?? [];
    const step = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0;
    if (!step) return;
    event.preventDefault();
    const next = skills[Math.min(skills.length - 1, Math.max(0, index + step))];
    if (!next) return;
    this.select(next);
    const list = (event.currentTarget as HTMLElement).closest('ul');
    list?.querySelectorAll<HTMLButtonElement>('button.skill-choice')[skills.indexOf(next)]?.focus();
  }
}
