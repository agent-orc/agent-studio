import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { root, scripts } from './common.mjs';

const runs = readdirSync(join(root, 'runs'), { withFileTypes: true })
  .filter(entry => entry.isDirectory() && existsSync(join(root, 'runs', entry.name, 'run.json')))
  .map(entry => ({ folder: entry.name, ...JSON.parse(readFileSync(join(root, 'runs', entry.name, 'run.json'), 'utf8')) }))
  .sort((a, b) => b.startedAt.localeCompare(a.startedAt));
const esc = value => String(value ?? '').replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[char]);
const metric = (value, target, reason, failed = false) => failed ? '<span class="fail">Turn failed</span>' : Number.isFinite(value)
  ? `<span class="${value < target ? 'pass' : 'fail'}">${value.toFixed(2)} s</span>`
  : `<span class="missing">${esc(reason ?? 'Not measured')}</span>`;
const status = scenario => scenario ? `<span class="${scenario.status === 'passed' ? 'pass' : ['failed', 'error'].includes(scenario.status) ? 'fail' : 'missing'}">${esc(scenario.status)}</span>` : 'Not run';
const checkResults = scenario => Object.entries(scenario?.checks ?? {})
  .map(([name, value]) => `<small>${esc(name)}: ${esc(typeof value === 'boolean' ? value ? 'pass' : 'fail' : value.status)}</small>`).join('');
const scenarioCell = scenario => `<td>${status(scenario)}${checkResults(scenario)}${scenario?.fixOutcome ? `<small>${esc(scenario.fixOutcome)}</small>` : ''}${scenario?.reason ? `<small>${esc(scenario.reason)}</small>` : ''}</td>`;
const rows = runs.map(run => {
  const scenarios = new Map(run.scenarios.map(scenario => [scenario.id, scenario]));
  const prototype = scenarios.get('CB1')?.turns[0] ?? {};
  const stop = scenarios.get('CB1s')?.turns[0] ?? {};
  const follow = scenarios.get('CB2');
  const model = prototype.metadata?.model ?? prototype.configuredModel ?? run.model ?? 'Unknown';
  const tokens = [prototype.metadata?.inputTokens, prototype.metadata?.outputTokens].map(value => value ?? 'Unknown').join(' / ');
  return `<tr><th scope="row"><a href="runs/${esc(encodeURIComponent(run.folder))}/run.json">${esc(run.variant)}</a><small>${esc(run.startedAt)} · ${esc(model)}</small></th>
    <td>${metric(prototype.firstOutputSeconds, 2, null, prototype.status === 'failed')}</td><td>${metric(prototype.firstTextSeconds, 3, null, prototype.status === 'failed')}</td>
    <td>${metric(prototype.firstArtifactSeconds, 60, prototype.artifactSupport?.status)}</td>
    <td>${metric(stop.stopSeconds, 1, stop.stopSupport?.status, stop.status === 'failed')}</td>${scenarioCell(scenarios.get('CB1'))}
    <td>${status(follow)}${checkResults(follow)}<small>${esc(follow?.followUp?.delivery ?? '')} ${Number.isFinite(follow?.totalSeconds) ? follow.totalSeconds.toFixed(2) + ' s' : ''}</small></td>
    ${scenarioCell(scenarios.get('CB3'))}${scenarioCell(scenarios.get('CB4'))}${scenarioCell(scenarios.get('CB1s'))}${scripts.filter(script => script.fixture !== 'X1').map(script => scenarioCell(scenarios.get(script.id))).join('')}<td>${esc(tokens)}</td></tr>`;
}).join('\n');
writeFileSync(join(root, 'board.html'), `<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Chat benchmark | X1–X3</title>
<style>
:root { color-scheme: light dark; font-family: system-ui, sans-serif; }
body { margin: 2rem auto; padding: 0 1.5rem; max-width: 90rem; }
h1 { margin-bottom: .3rem; } p { max-width: 85ch; line-height: 1.5; }
.table { overflow-x: auto; } table { width: 100%; border-collapse: collapse; text-align: left; font-variant-numeric: tabular-nums; }
th, td { padding: .8rem; border-bottom: 1px solid GrayText; vertical-align: top; }
thead { background: color-mix(in srgb, CanvasText 6%, Canvas); } small { display: block; font-weight: normal; color: GrayText; }
.pass, .fail, .missing { display: inline-block; padding: .2rem .4rem; border-radius: .2rem; white-space: nowrap; }
.pass { background: #d7f5e1; color: #14532d; } .fail { background: #ffe0e0; color: #8a1c1c; }
.missing { background: #e6e8ed; color: #384150; }
</style>
<main><h1>Chat benchmark</h1><p>X1 · Prototypes / X2 · Watering plan / X3 · Demo App · ${runs.length} run(s)</p>
<p>Timings in seconds from send, except Stop which is from the stop request to confirmed stopped status. CB1 supplies the first three timings and token counts. CB1s supplies Stop. Green meets the target, red misses it or indicates a failed check, grey is unavailable.</p>
<div class="table"><table><thead><tr><th>Variant / run</th><th>Output &lt; 2 s</th><th>Text &lt; 3 s</th><th>Artifact &lt; 60 s</th><th>Stop &lt; 1 s</th><th>CB1 prototype</th><th>CB2 follow-up</th><th>CB3 comment</th><th>CB4 report</th><th>CB1s stop checks</th>${scripts.filter(script => script.fixture !== 'X1').map(script => `<th>${esc(script.id)} · ${esc(script.fixture)}</th>`).join('')}<th>Input / output tokens</th></tr></thead><tbody>${rows}</tbody></table></div></main></html>
`);
console.log(join(root, 'board.html'));
