import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/** Figures per team version (AGT-4965). Mirrors TeamEvaluationService in the backend. */
export interface TeamFigureDefinition {
  id: string;
  code: string;
  label: string;
  unit: string;
  lowerIsBetter: boolean;
}

export interface TeamFigureValue {
  figure: string;
  value: number | null;
  basis: number;
}

export type FigureDirection = 'better' | 'worse' | 'same';

export interface TeamEvaluationCell extends TeamFigureValue {
  previousValue: number | null;
  direction: FigureDirection | null;
}

export interface TeamEvaluationVersion {
  version: string;
  number: number | null;
  keptAtUtc: string | null;
  current: boolean;
  decisions: number;
  figures: TeamEvaluationCell[];
}

interface TeamEvaluationPlace {
  projectId: string | null;
  name: string;
  teamId: string;
  templateVersion: number | null;
  version: string | null;
  versionNumber: number | null;
  decisions: number;
  figures: TeamFigureValue[];
  self: boolean;
}

export interface TeamFigurePoint {
  figure: string;
  team: string;
  version: string;
  week: string;
  value: number | null;
  basis: number;
}

export type AssessmentStatus = 'good' | 'watch' | 'bad';

interface TeamAssessmentFigure {
  figure: string;
  label: string;
  unit: string;
  value: number;
  previousValue: number | null;
  direction: FigureDirection | 'up' | 'down' | null;
}

interface TeamAssessment {
  team: string;
  month: string;
  status: AssessmentStatus;
  statusReason: string;
  figures: TeamAssessmentFigure[];
  recommendation: string;
  version: string | null;
  versionNumber: number | null;
  authorInstanceId: string;
  writtenAtUtc: string;
  /** AGT-4980: the section "Changes this month"; absent on assessments written before it. */
  changes?: TeamMonthChanges | null;
}

interface TeamMonthCount { id: string; label: string; count: number }

export interface TeamMonthChanges {
  total: number;
  kinds: TeamMonthCount[];
  outcomes: TeamMonthCount[];
  openReverts: { decisionId: string; question: string; changeDecisionId: string; addresseeKind: 'owner' | 'team-member'; addressee: string }[];
  notes: { available: boolean; written: number; members: number; kinds: TeamMonthCount[]; summary: string };
}

export interface TeamEvaluation {
  teamId: string;
  workspaceId: string;
  projectId: string | null;
  name: string;
  templateName: string | null;
  templateVersion: number | null;
  definitions: TeamFigureDefinition[];
  versions: TeamEvaluationVersion[];
  decisionsWithoutTeamVersion: number;
  sameTemplate: TeamEvaluationPlace[];
  series: TeamFigurePoint[];
  assessments: TeamAssessment[];
  ledgerAvailable: boolean;
  computedAtUtc: string;
}

export const ASSESSMENT_TONES: Record<AssessmentStatus, StatusTone> = { good: 'success', watch: 'warning', bad: 'danger' };

export const DIRECTION_TONES: Record<FigureDirection, StatusTone> = { better: 'success', worse: 'danger', same: 'neutral' };

/** Figures the template catalog and the project comparison show in their compact rows. */
export const SUMMARY_FIGURES = ['q1-effect-p50', 'q2-overrides', 'q5-cost', 'q7-later-errors', 'q9-department-status'];

/** `evaluation` is the workspace team; `evaluation:<project>` a project team. */
export function teamEvaluationProject(route: string | null): string | null | undefined {
  if (route === 'evaluation') return null;
  return route?.startsWith('evaluation:') ? route.slice('evaluation:'.length) : undefined;
}

export function teamEvaluationPath(workspaceId: string, projectId: string | null): string {
  return projectId
    ? `/api/projects/${encodeURIComponent(projectId)}/team/evaluation`
    : `/api/workspaces/${encodeURIComponent(workspaceId)}/team/evaluation`;
}

export function versionLabel(version: Pick<TeamEvaluationVersion, 'number' | 'version'>): string {
  return version.number ? `Version ${version.number}` : `Version ${version.version.slice(0, 7)}`;
}

/** Direction of `value` against `previous` for one figure; null when either is missing. */
export function figureDirection(definition: TeamFigureDefinition | undefined, value: number | null | undefined,
  previous: number | null | undefined): FigureDirection | null {
  if (!definition || value == null || previous == null) return null;
  if (Math.abs(value - previous) <= Math.max(Math.abs(previous), 1e-9) * 0.005) return 'same';
  return (value < previous) === definition.lowerIsBetter ? 'better' : 'worse';
}

export function formatFigure(definition: TeamFigureDefinition | undefined, value: number | null | undefined): string {
  if (value == null) return '–';
  if (definition?.id === 'q9-department-status') return ['Bad', 'Watch', 'Good'][Math.round(value)] ?? String(value);
  if (definition?.unit === 'USD') return '$' + value.toFixed(value !== 0 && Math.abs(value) < 0.01 ? 4 : 2);
  return value.toLocaleString('en', { maximumFractionDigits: 1 });
}

const SUMMARY_LABELS: Record<string, { label: string; unit: string }> = {
  'q1-effect-p50': { label: 'Time to effect p50', unit: 'hours' },
  'q2-overrides': { label: 'Overrides', unit: 'per 100 decisions' },
  'q5-cost': { label: 'Cost per decision', unit: 'USD' },
  'q7-later-errors': { label: 'Later errors', unit: 'per 100 decisions' },
  'q9-department-status': { label: 'Department status', unit: '' },
};

/** Compact figures of a template row: the decisions they rest on and the summary figures with a value. */
export function templateFigureSummary(figures: TeamFigureValue[] | undefined): { decisions: number; items: { id: string; label: string; text: string }[] } {
  const values = figures ?? [];
  const decisions = values.find(value => value.figure === 'q2-overrides')?.basis ?? 0;
  const items = SUMMARY_FIGURES.flatMap(id => {
    const value = values.find(entry => entry.figure === id);
    const meta = SUMMARY_LABELS[id];
    if (!value || value.value == null || !meta) return [];
    const text = formatFigure({ id, code: '', label: meta.label, unit: meta.unit, lowerIsBetter: true }, value.value);
    return [{ id, label: meta.label, text: meta.unit && meta.unit !== 'USD' ? `${text} ${meta.unit}` : text }];
  });
  return { decisions, items };
}
