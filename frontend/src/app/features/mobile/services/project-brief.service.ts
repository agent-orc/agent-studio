import { HttpErrorResponse } from '@angular/common/http';
import { Injectable } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { connectionLost } from '../../../services/server-connection.service';
import { readProjectsBrief, type BriefProject, type ProjectsBrief } from '../models/project-brief';
import { BriefSource } from './brief-source';

/**
 * How every project is doing: `GET /api/operator/projects/brief` (AGT-5590).
 * The pages Projects and Today share the answer.
 */
@Injectable({ providedIn: 'root' })
export class ProjectBriefService extends BriefSource<ProjectsBrief> {
  constructor() {
    // The server measures every five minutes.
    super({ address: '/api/operator/projects/brief', copy: 'projects', refreshMs: 5 * 60_000, parse: readProjectsBrief });
  }

  /** Store what success means for a project. Resolves to the sentence to show when it did not work, else to null. */
  async choose(project: BriefProject, id: string, target: number): Promise<string | null> {
    try {
      await firstValueFrom(this.http.put(`/api/projects/${encodeURIComponent(project.id)}/success-measure`, { id, target }));
    } catch (error: unknown) {
      const status = error instanceof HttpErrorResponse ? error.status : -1;
      return connectionLost(error) ? 'There is no connection. The choice may not be saved.'
        : status === 403 ? 'You do not have the right to choose the measure.' : 'The choice was not saved. Please try again.';
    }
    // A read that started before the choice does not count.
    if (this.reading) await this.reading;
    await this.load();
    return this.failure() === null ? null : 'The choice is saved, but the page could not refresh. It shows when the page loads again.';
  }

  /** The workspace of a project by its id or name, for an address that names only the project. */
  async workspaceOf(project: string): Promise<string | null> {
    if (!this.brief()) await this.load();
    return this.brief()?.projects.find(entry => entry.id === project || entry.name === project)?.workspace ?? null;
  }
}
