import type { CardPart, CardPartFile, CardStructureView } from '../../src/app/models/card-structure.model';

/** The structure of a mocked card for the Structure view of the Code tab (AGT-5862), and the files it is about. */
export interface StructureFixture {
  files: { status: string; path: string; added: number; removed: number }[];
  structure: CardStructureView;
}

type Area = CardPart['area'];
const PARTS: readonly [area: Area, name: string, files: number, added: number, removed: number, covered: number, lines: number][] = [
  ['interface', 'Task detail', 14, 620, 25, 1260, 1500],
  ['server', 'Review', 11, 540, 61, 1812, 1968],
  ['interface', 'Board', 5, 148, 40, 402, 618],
  ['server', 'Git', 6, 212, 18, 2204, 2344],
  ['interface', 'Shared navigation and addresses', 3, 41, 9, 0, 0],
  ['server', 'Runner', 2, 36, 4, 611, 1018],
  ['server', 'Code quality', 4, 96, 12, 822, 850],
  ['server', 'Tasks', 9, 11302, 2140, 3104, 3990],
  ['interface', 'Project detail', 3, 30, 22, 120, 410],
  ['server', 'Registry', 1, 8, 1, 77, 80],
  ['server', 'Integration', 2, 18, 2, 340, 400],
  ['server', 'Pipeline', 2, 12, 2, 290, 420],
];
const LINKS: readonly [from: string, to: string, uses: number][] = [
  ['Task detail', 'Board', 4], ['Task detail', 'Shared navigation and addresses', 31], ['Board', 'Shared navigation and addresses', 6],
  ['Project detail', 'Task detail', 2], ['Board', 'Task detail', 1], ['Project detail', 'Board', 3],
  ['Review', 'Git', 18], ['Git', 'Review', 2], ['Review', 'Runner', 9], ['Runner', 'Review', 27], ['Runner', 'Git', 41],
  ['Code quality', 'Git', 3], ['Code quality', 'Tasks', 5], ['Tasks', 'Git', 64], ['Tasks', 'Runner', 1204], ['Git', 'Tasks', 12],
  ['Review', 'Tasks', 88], ['Tasks', 'Review', 7], ['Integration', 'Git', 22], ['Tasks', 'Registry', 14], ['Pipeline', 'Runner', 9],
];
const NAMES = ['card', 'list', 'reader', 'rules', 'store', 'view', 'state', 'text', 'model', 'query', 'notes', 'chart', 'steps', 'head'];

export function structureFixture(parts: number): StructureFixture {
  const chosen = PARTS.slice(0, parts);
  const id = (name: string): string => {
    const area = PARTS.find(part => part[1] === name)![0];
    return `${area}/${area === 'server' ? 'backend' : 'frontend'}/${slug(name, area)}`;
  };
  const files: StructureFixture['files'] = [];
  const measured: CardPartFile[] = [];
  for (const [area, name, count, added, removed, covered, lines] of chosen) {
    for (let at = 0; at < count; at++) {
      const share = (sum: number): number => at ? Math.floor(sum / count) : sum - Math.floor(sum / count) * (count - 1);
      const path = area === 'server' ? `backend/Features/${slug(name, area)}/${slug(name, area)}${capital(NAMES[at])}.cs`
        : `frontend/src/app/features/${slug(name, area)}/${slug(name, area)}-${NAMES[at]}.ts`;
      const isNew = at === 0;
      files.push({ status: isNew ? 'A' : 'M', path, added: share(added), removed: isNew ? 0 : share(removed) });
      measured.push({ path, part: id(name), deleted: false, isCode: true, coveredLines: lines ? share(covered) : null, lines: lines ? share(lines) : null,
        branches: isNew ? null : 12 + 7 * at, changes: isNew ? null : 3 + at, usedBy: isNew ? null : 2 * at });
    }
  }
  files.push({ status: 'A', path: 'backend.Tests/CardStructureReadTests.cs', added: 210, removed: 0 },
    { status: 'M', path: 'docs/system/domains/code-quality.md', added: 32, removed: 1 });
  const page = files[0].path;
  const server = files.find(file => file.path.endsWith('.cs'))?.path ?? page;
  const open = (file: CardPartFile): number => file.lines === null ? -1 : file.lines - file.coveredLines!;
  const names = new Set<string>(chosen.map(part => part[1]));
  const at = (kind: CardStructureView['created'][number]['kind'], name: string, line: number, path = server) => ({ kind, name, path, line });
  return {
    files,
    structure: {
      delivery: 'ready', headSha: 'c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f6',
      measurement: { commit: '9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c', at: '2026-12-28T04:33:00Z', olderThanChange: true },
      coverage: { commit: '9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c', at: '2026-12-28T05:10:00Z', olderThanChange: true },
      parts: chosen.map(([area, name, count, added, , covered, lines]) => ({ id: id(name), name, area, files: count, added,
        removed: files.filter(file => measured.some(entry => entry.part === id(name) && entry.path === file.path)).reduce((sum, file) => sum + file.removed, 0),
        coveredLines: lines ? covered : null, lines: lines || null })).sort((a, b) => a.area.localeCompare(b.area)),
      links: LINKS.filter(([from, to]) => names.has(from) && names.has(to)).map(([from, to, uses]) => ({ from: id(from), to: id(to), uses })),
      files: measured.sort((a, b) => open(b) - open(a)),
      otherFiles: 2, unreadFiles: 0,
      created: [
        at('address', 'GET /api/tasks/{jobId}/code-structure', 12), at('address', 'GET /api/tasks/{jobId}/tests', 14), at('address', 'POST …/{jobId}/recheck', 18),
        at('selector', 'app-code-structure', 21, page), at('selector', 'app-code-parts', 24, page), at('selector', 'app-code-part-list', 26, page),
        at('setting', 'CodeQuality:CacheBytes', 30),
        ...Array.from({ length: 14 }, (_, index) => at('type', `CardStructure${capital(NAMES[index])}`, 31 + index)),
      ],
    },
  };
}

const capital = (text: string): string => text[0].toUpperCase() + text.slice(1);
const slug = (name: string, area: Area): string => area === 'server' ? name.split(' ').map(capital).join('') : name.toLowerCase().replaceAll(' ', '-');
