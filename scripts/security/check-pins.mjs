import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const { load } = createRequire(new URL('../../frontend/package.json', import.meta.url))('js-yaml');
const digest = /^[^@\s$`]+@sha256:[a-f0-9]{64}$/;
const actionSha = /^[^@\s]+@[a-f0-9]{40}$/;
const localAction = /^\.\/[^@\s]+$/;

function checkWorkflow(source) {
  const findings = [];
  const checkAction = (action, location) => {
    if (action.startsWith('docker://')) {
      if (!digest.test(action.slice(9))) findings.push(`${location}: Docker action image must use a SHA-256 digest`);
    } else if (!localAction.test(action) && !actionSha.test(action)) {
      findings.push(`${location}: action must use a 40-character commit SHA`);
    }
  };
  const checkImage = (image, location, matrix = {}) => {
    const key = typeof image === 'string' && image.match(/^\$\{\{\s*matrix\.([\w-]+)\s*\}\}$/)?.[1];
    if (key) {
      const values = [...(Array.isArray(matrix[key]) ? matrix[key] : []),
        ...(matrix.include ?? []).filter(entry => key in entry).map(entry => entry[key])];
      if (!values.length || values.some(value => !digest.test(value))) {
        findings.push(`${location}: matrix image values must all use SHA-256 digests`);
      }
    } else if (!digest.test(image)) {
      findings.push(`${location}: image must use a SHA-256 digest`);
    }
  };
  const steps = (items, location) => {
    for (const [index, step] of (items ?? []).entries()) {
      if (step.uses !== undefined) checkAction(step.uses, `${location}.steps[${index}]`);
    }
  };
  for (const [id, job] of Object.entries(source.jobs ?? {})) {
    const matrix = job.strategy?.matrix;
    if (job.uses !== undefined) checkAction(job.uses, id);
    if (job.container !== undefined) checkImage(job.container?.image ?? job.container, `${id}.container`, matrix);
    for (const [name, service] of Object.entries(job.services ?? {})) {
      checkImage(service.image, `${id}.services.${name}`, matrix);
    }
    steps(job.steps, id);
  }
  if (source.runs?.using === 'composite') steps(source.runs.steps, 'runs');
  if (source.runs?.using === 'docker' && source.runs.image !== 'Dockerfile') {
    checkImage(source.runs.image?.replace(/^docker:\/\//, ''), 'runs.image');
  }
  return findings;
}

function checkDockerfile(content) {
  const findings = [];
  const stages = new Set(['scratch']);
  const named = new Set();
  for (const [index, line] of content.replace(/\\\r?\n/g, '').split(/\r?\n/).entries()) {
    const from = line.match(/^\s*FROM\s+(?:--\S+\s+)*(\S+)(?:\s+AS\s+(\S+))?/i);
    if (from) {
      const [, image, alias] = from;
      if (!stages.has(image.toLowerCase()) && !digest.test(image)) {
        findings.push(`line ${index + 1}: FROM must use a SHA-256 digest`);
      }
      if (alias) {
        stages.add(alias.toLowerCase());
        named.add(alias.toLowerCase());
      }
      continue;
    }
    const external = line.match(/^\s*COPY\s+.*?--from=(\S+)/i)?.[1]
      ?? line.match(/^\s*RUN\s+.*?--mount=[^\s]*?\bfrom=([^,\s]+)/i)?.[1]
      ?? line.match(/^\s*#\s*syntax\s*=\s*(\S+)/i)?.[1];
    if (external && !named.has(external.toLowerCase()) && !/^\d+$/.test(external) && !digest.test(external)) {
      findings.push(`line ${index + 1}: external image must use a SHA-256 digest`);
    }
  }
  return findings;
}

export function scanPins(root, paths) {
  const findings = [];
  for (const path of paths) {
    const workflow = /^\.github\/workflows\/[^/]+\.ya?ml$/.test(path) || /(^|\/)action\.ya?ml$/.test(path);
    const dockerfile = /(^|\/)(?:Dockerfile(?:\.[^/]+)?|[^/]+\.Dockerfile)$/.test(path);
    if (!workflow && !dockerfile) continue;
    try {
      const contents = readFileSync(resolve(root, path), 'utf8');
      const issues = workflow ? checkWorkflow(load(contents)) : checkDockerfile(contents);
      findings.push(...issues.map(issue => `${path}: ${issue}`));
    } catch (error) {
      findings.push(`${path}: could not inspect source (${error.name})`);
    }
  }
  return findings;
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const root = resolve(process.argv[2] ?? '.');
  const files = execFileSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard'], { cwd: root, encoding: 'utf8', windowsHide: true });
  const findings = scanPins(root, new Set(files.split('\0')));
  const report = { sensor: 'repository-pins', status: findings.length ? 'fail' : 'pass', findings };
  console.log(JSON.stringify(report, null, 2));
  process.exitCode = findings.length ? 1 : 0;
}
