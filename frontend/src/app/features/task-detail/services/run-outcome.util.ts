import type { CliExecution } from '../../../models/task.model';

export function shouldShowFailureToast(execution: CliExecution | null): boolean {
  if (!execution) return false;
  if (execution.runOutcome) return execution.runOutcome === 'failed';
  return execution.status === 'failed';
}
