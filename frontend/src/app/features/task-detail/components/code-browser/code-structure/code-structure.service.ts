import { Injectable, computed, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { TaskService } from '../../../../../services/task.service';

interface StructureRequest {
  readonly task: string;
  readonly project: string;
  /** The shown commit of the card; another one reads the structure again. */
  readonly revision: string | null;
}

const same = (a: StructureRequest | undefined, b: StructureRequest | undefined): boolean =>
  a?.task === b?.task && a?.project === b?.project && a?.revision === b?.revision;

/** The structure of the open card (AGT-5862), for the Structure view and for the files of one part. */
@Injectable()
export class CodeStructureService {
  private readonly tasks = inject(TaskService);
  private readonly request = signal<StructureRequest | undefined>(undefined, { equal: same });
  private readonly reply = rxResource({
    params: () => this.request(),
    stream: ({ params }) => this.tasks.getCardStructure(params.task, params.project),
  });

  readonly view = computed(() => this.reply.hasValue() ? this.reply.value() : null);
  readonly failed = computed(() => this.reply.error() !== undefined);

  load(task: string, project: string, revision: string | null): void {
    this.request.set({ task, project, revision });
  }

  retry(): void {
    this.reply.reload();
  }
}
