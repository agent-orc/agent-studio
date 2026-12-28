import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { TaskService } from '../../../services/task.service';
import { placeOf, workspaceOf, type MemberInstance, type MemberPlace, type MemberRef } from '../models/member-place';

/** Finds the project and the role of a member that a page only knows by id and name. */
@Injectable({ providedIn: 'root' })
export class MemberPlaceService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);

  /** Null when the workspace does not know the member; fails when a read fails. */
  async find(member: MemberRef): Promise<MemberPlace | null> {
    const workspace = workspaceOf(member, await firstValueFrom(this.tasks.getRegistryWorkspaces()));
    if (!workspace) return null;
    const instances = await firstValueFrom(this.http.get<MemberInstance[]>(`/api/workspaces/${encodeURIComponent(workspace.id)}/team-members/instances`));
    return placeOf(member, workspace, instances);
  }
}
