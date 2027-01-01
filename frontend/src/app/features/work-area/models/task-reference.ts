import type { TaskInfo } from '../../../models/task.model';

/** The public card reference a `#/tasks/<ref>` link resolves: the key, else the id. */
export function taskReference(task: Pick<TaskInfo, 'key' | 'displayKey' | 'id'>): string {
  return task.key || task.displayKey || task.id;
}
