import { productStateLiveEnvironment, productStateVersion, type ProductStateValue } from '@studio/ui';

/**
 * How the Instructions view reads an AGT-4785 product state entry (AGT-4817):
 * filter values in delivery order and the detail sentence "revision live on
 * PROD since …; changed on develop since …". The state itself comes from the
 * product state service; nothing here derives one.
 */
export type InstructionStateFilter =
  | 'live'
  | 'released'
  | 'changed-after-release'
  | 'on-develop'
  | 'planned'
  | 'no-delivery'
  | 'unknown'
  | 'none';

export const INSTRUCTION_STATE_FILTERS: readonly { value: InstructionStateFilter; label: string }[] = [
  { value: 'live', label: 'Live' },
  { value: 'released', label: 'Released, not live' },
  { value: 'changed-after-release', label: 'Changed on develop, not released' },
  { value: 'on-develop', label: 'On develop, never released' },
  { value: 'planned', label: 'Planned' },
  { value: 'no-delivery', label: 'No delivery' },
  { value: 'unknown', label: 'State unknown' },
  { value: 'none', label: 'No product state' },
];

export function instructionStateFilter(value: ProductStateValue | null): InstructionStateFilter {
  if (!value) return 'none';
  return value.changedAfterRelease ? 'changed-after-release' : value.state;
}

/** One line of the detail: lead text, an optional timestamp, then the tail. */
export interface InstructionStateLine {
  lead: string;
  at: string | null;
  tail: string;
}

export function instructionStateLines(value: ProductStateValue): InstructionStateLine[] {
  const lines: InstructionStateLine[] = [];
  const live = productStateLiveEnvironment(value);
  if (live) {
    lines.push(since(`Revision live on ${live.name}`, live.sinceUtc, versionTail(productStateVersion(live.release))));
  } else if (value.changedAfterRelease) {
    const older = value.environments.filter(environment => environment.state === 'older');
    const where = older.find(environment => environment.kind === 'production') ?? older[older.length - 1];
    if (where) {
      lines.push(since(`Previous revision live on ${where.name}`, where.sinceUtc, versionTail(productStateVersion(where.release))));
    } else {
      lines.push({ lead: `Previous revision released in ${productStateVersion(value.release) ?? 'an earlier release'}`, at: null, tail: '' });
    }
  } else if (value.state === 'released') {
    lines.push({ lead: `Released in ${productStateVersion(value.release) ?? 'a release'}`, at: null, tail: ', runs in no environment' });
  }
  if (value.changedAfterRelease) {
    lines.push(since('Changed on develop', value.lastChange?.atUtc ?? null, ', not released'));
  } else if (value.state === 'on-develop') {
    lines.push(since('On develop', value.lastChange?.atUtc ?? null, ', in no release yet'));
  }
  return lines;
}

function since(lead: string, at: string | null | undefined, tail: string): InstructionStateLine {
  return at ? { lead: `${lead} since`, at, tail } : { lead, at: null, tail };
}

function versionTail(version: string | null): string {
  return version ? ` · ${version}` : '';
}
