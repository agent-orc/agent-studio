/** Display labels for AgentStudio.Shared.PipelineTypes, in catalogue order. */
const PIPELINE_TYPE_LABELS: Record<string, string> = {
  task: 'Task',
  bug: 'Bug',
  feature: 'Feature',
  planning: 'Planning',
};

/** Joins a project override's pipeline types into a display label, e.g. "Bug, Feature". */
export function pipelineTypeLabel(types: readonly string[] | undefined): string {
  if (!types?.length) return '';
  return types.map(type => PIPELINE_TYPE_LABELS[type] ?? type).join(', ');
}
