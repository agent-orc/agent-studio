#!/usr/bin/env node
// Prints the table of caller-measurement.sh (AGT-5681) from its four readings
// of /api/diagnostics/api-memory in <dir>: before-start.json, before-end.json,
// after-start.json and after-end.json.
//
// Usage: node scripts/api-stall-load/caller-table.mjs <dir> <minutes> <shape json>

import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const [dir, minutes, shapeText] = process.argv.slice(2);
if (!shapeText) {
  console.error('usage: caller-table.mjs <dir> <minutes> <shape json>');
  process.exit(2);
}
const shape = JSON.parse(shapeText);
const reading = (side, when, cache) => JSON.parse(readFileSync(join(dir, `${side}-${when}.json`), 'utf8'))
  .boundedCaches.find((entry) => entry.cache === cache && entry.callers);

/** Requests and misses of one cache during the window, in total and per caller. */
function during(side, cache) {
  const start = reading(side, 'start', cache);
  const end = reading(side, 'end', cache);
  const earlier = new Map((start?.callers ?? []).map((caller) => [caller.caller, caller]));
  // The reading names ten callers. A caller that was not among them at the
  // start has few misses then, and they count as part of the window.
  const callers = new Map(end.callers.map((caller) => [caller.caller, {
    requests: caller.requests - (earlier.get(caller.caller)?.requests ?? 0),
    misses: caller.misses - (earlier.get(caller.caller)?.misses ?? 0),
  }]));
  const misses = end.misses - (start?.misses ?? 0);
  return { callers, misses, requests: end.hits + end.misses - (start ? start.hits + start.misses : 0) };
}

// The readers AGT-5681 changed, by the type name in `callers`. The token
// readers of the bus are named by the type that asks.
const CHANGED = new Set(['DispatchLeaseScheduler', 'DispatchReviewService', 'PipelineHealthService', 'ProjectThroughputService',
  'GuardianReviewService', 'GuardianIntegrationWaitJournal', 'BusTokenEntryConverter', 'WorkspaceBusUsage', 'TokenAnalysisService',
  'TeamMemberOccurrence']);
const isChanged = (caller) => CHANGED.has(caller.split('.')[0]);
const percent = (part, whole) => (whole === 0 ? '0 %' : `${((100 * part) / whole).toFixed(1)} %`);
const lines = [
  `Generated project: ${shape.cards} cards (${Object.entries(shape.lanes).map(([lane, count]) => `${count} ${lane}`).join(', ')}), `
    + `${(shape.timelineBytes / 1e6).toFixed(1)} MB of timelines over a week, ${shape.busDays} bus days with ${(shape.busBytes / 1e6).toFixed(1)} MB.`,
  `Window: ${minutes} minutes after the warm-up, hosted services only. A read is a miss: the log was parsed from its file.`,
  '',
];
for (const [cache, title] of [['logs', 'Card timelines (`AppendOnlyLogCache.logs`)'], ['older-days', 'Older message days (`AgentMessageBusStore.older-days`)']]) {
  const before = during('before', cache);
  const after = during('after', cache);
  lines.push(`### ${title}`, '', '| Caller | Changed by the card | Reads before | Share before | Reads after | Share after |', '|---|---|---:|---:|---:|---:|');
  const names = [...new Set([...before.callers.keys(), ...after.callers.keys()])]
    .map((name) => [name, before.callers.get(name)?.misses ?? 0, after.callers.get(name)?.misses ?? 0])
    .filter(([, was, is]) => was + is > 0)
    .sort((a, b) => b[1] - a[1] || b[2] - a[2]);
  for (const [name, was, is] of names)
    lines.push(`| \`${name}\` | ${isChanged(name) ? 'yes' : 'no'} | ${was} | ${percent(was, before.misses)} | ${is} | ${percent(is, after.misses)} |`);
  const changed = (column) => names.filter(([name]) => isChanged(name)).reduce((sum, row) => sum + row[column], 0);
  const [otherWas, otherIs] = [before.misses, after.misses].map((all, side) => all - names.reduce((sum, row) => sum + row[side + 1], 0));
  if (otherWas + otherIs > 0)
    lines.push(`| callers outside the ten in the reading | no | ${otherWas} | ${percent(otherWas, before.misses)} | ${otherIs} | ${percent(otherIs, after.misses)} |`);
  lines.push(`| **All** | | **${before.misses}** | | **${after.misses}** | |`, '',
    `**Changed callers: ${percent(changed(1), before.misses)} of the reads before (${changed(1)} of ${before.misses}), `
      + `${changed(2)} reads after.**`, '',
    `Requests to the cache: ${before.requests} before, ${after.requests} after.`, '');
}
console.log(lines.join('\n'));
