import type { CliType, TaskInfo } from '../../../../../models/task.model';
import { cliTypeLabel } from '../../../../../services/format.util';
import { shortTime } from '../../delivery/delivery-view.model';

export interface TechnicalFact { id: string; label: string; value: string | null }

/** What the connections read says about the card itself. */
export interface RecordedFacts { integrationBranch: string; branch?: string | null; createdAt?: string | null }

export interface NextAttempt { model: string; cliType: CliType; thinkingLevel: string | null }

/** The rows of "Technical details". A value no record holds is null. */
export function technicalFacts(info: TaskInfo, next: NextAttempt, recorded: RecordedFacts | null): TechnicalFact[] {
  const commits = (info.commits ?? []).filter(commit => !commit.supersededByAttempt);
  const last = commits.at(-1);
  const created = info.createdAt || recorded?.createdAt;
  const merged = info.integration?.status === 'integrated' ? info.integration.sha : null;
  const facts: [string, string, string | null | undefined][] = [
    ['type', 'Card type', [info.kind === 'decision' ? 'decision' : info.taskType, info.mode].filter(Boolean).join(', ')],
    ['model', 'Model for the next attempt', next.model],
    ['runs-with', 'Runs with', [cliTypeLabel(next.cliType), next.thinkingLevel].filter(Boolean).join(', ')],
    ['branch', 'Branch', info.executionLocation?.branch || info.gitContext?.branch || info.provenance?.branch || recorded?.branch],
    ['delivery', 'Delivery', last?.resultSha || last?.sha],
    ['merged', `On ${info.integration?.integrationBranch || recorded?.integrationBranch || 'develop'} as`, merged],
    ['commits', 'Commits', commits.map(commit => commit.shortSha).join(' ')],
    ['created', 'Created', created ? shortTime(created) : null],
    ['log', 'Log', info.folderPath ? `${info.folderPath}/logs/cli-output.log` : null],
  ];
  return facts.map(([id, label, value]) => ({ id, label, value: value || null }));
}

