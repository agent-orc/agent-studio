import { HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { DeviceCopyStore } from './device-copy.store';

export interface ProjectGoalTitle {
  readonly key: string;
  readonly title: string;
}

/** The open goals of a project, and when the server gave them if they come from this device. */
export interface ProjectGoalTitles {
  readonly goals: readonly ProjectGoalTitle[];
  readonly copyAt: number | null;
}

type KeptGoals = Readonly<Record<string, { readonly at: number; readonly goals: readonly ProjectGoalTitle[] }>>;

/** The goals the Team page lists, too: no draft, no finished one. */
const OPEN_STATES = ['proposed', 'active', 'paused'];

/** The goals of one project for its phone page (AGT-5590). The titles of every project read once stay on this device. */
@Injectable({ providedIn: 'root' })
export class ProjectGoalTitlesService {
  private readonly goals = inject(ProjectGoalsService);
  private readonly copy = inject(DeviceCopyStore);

  /** Null when neither the server nor this device has them. */
  async read(project: string): Promise<ProjectGoalTitles | null> {
    try {
      const { items } = await firstValueFrom(this.goals.list(project));
      const goals = items.filter(goal => goal.type === 'outcome' && OPEN_STATES.includes(goal.state)).map(({ key, title }) => ({ key, title }));
      void this.keep(project, goals);
      return { goals, copyAt: null };
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && [403, 404].includes(error.status)) {
        void this.keep(project, null);
        return null;
      }
      const kept = (await this.copy.read<KeptGoals>('project-goals'))?.value[project];
      return kept ? { goals: kept.goals, copyAt: kept.at } : null;
    }
  }

  private async keep(project: string, goals: readonly ProjectGoalTitle[] | null): Promise<void> {
    const kept = { ...(await this.copy.read<KeptGoals>('project-goals'))?.value };
    if (goals) kept[project] = { at: Date.now(), goals };
    else delete (kept as Record<string, unknown>)[project];
    await this.copy.write('project-goals', kept);
  }
}
