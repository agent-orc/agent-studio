import type { Standard, Value } from './catalogue';

export interface Project {
  id: string;
  name: string;
  workspace: string;
  values: Map<string, Value>;
}

export interface Suggestion {
  id: string;
  title: string;
  hint: string;
  names: string[];
  action: string;
  facts: string;
  changes: Record<string, Value>;
}

export function projectIndex(settings: Standard[]) {
  const values = new Map<string, Map<string, Value>>();
  for (const setting of settings) {
    for (const entry of setting.own) {
      const key = entry.project.toLowerCase();
      if (!values.has(key)) values.set(key, new Map());
      values.get(key)!.set(setting.id, entry.value);
    }
  }
  return values;
}

export function suggestions(projects: Project[], settings: Map<string, Standard>): Suggestion[] {
  const results: Suggestion[] = [];
  const own = (id: string, value: Value) => settings.get(id)?.own.filter(entry => entry.value === value).map(entry => entry.project) ?? [];
  const add = (id: string, names: string[], title: string, hint: string, changes: Record<string, Value>, action = 'Follow the standard') => {
    if (!names.length) return;
    const subjects = names.slice(0, 3).join(', ') + (names.length > 3 ? ' and ' + (names.length - 3) + ' more' : '');
    const standard = settings.get(id)!;
    const facts = JSON.stringify([id, standard.standard, standard.own, names, projects.length,
      id === 'batchGate' && settings.get('testing')]);
    results.push({ id, names, title, action, facts, changes, hint: subjects + '. ' + hint });
  };
  const accepted = own('acceptanceRailMayAccept', true);
  if (settings.get('acceptanceRailMayAccept')?.standard === false) {
    add('acceptanceRailMayAccept', accepted, 'Automatic acceptance is on in ' + accepted.length + ' of ' + projects.length + ' projects',
      'Turning it on in the standards reaches ' + settings.get('acceptanceRailMayAccept')!.following + ' more projects.', { acceptanceRailMayAccept: true }, 'Preview automatic acceptance');
  }
  const batches = projects.filter(project => {
    const gate = project.values.get('batchGate') ?? settings.get('batchGate')?.standard;
    const strategy = project.values.get('testing') ?? settings.get('testing')?.standard;
    return gate && typeof gate === 'object' && gate['enabled'] && strategy && strategy !== 'strict';
  });
  if (batches.length) {
    const standardGate = settings.get('batchGate')!.standard;
    const enabled = standardGate && typeof standardGate === 'object' && standardGate['enabled'];
    const strict = settings.get('testing')?.standard === 'strict';
    const changes: Record<string, Value> = {};
    if (!enabled) changes['batchGate'] = null;
    if (strict) changes['testing'] = null;
    // If both standards conflict, switching off batches removes the ineffective rule.
    if (!strict && enabled) changes['batchGate'] = { ...standardGate as object, enabled: false };
    const count = batches.length + (batches.length === 1 ? ' project' : ' projects');
    add('batchGate', batches.map(project => project.name), 'Batches are on in ' + count + ' but never run',
      'Batches need Strict testing.', changes);
  }
  const local = own('executionLocation', 'local');
  add('executionLocation', local, local.length + (local.length === 1 ? ' project uses' : ' projects use') + ' the Studio computer',
    'These projects have their own choice of host.', { executionLocation: null });
  return results;
}
