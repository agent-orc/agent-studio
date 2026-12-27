import { describe, expect, it } from 'vitest';
import type { WorkbenchDocument } from '../../../../../models/project-docs.model';
import type { ReleasePageView } from '../../../../release-pages';
import { documentContent, releaseContent, reportContent } from './reading-content';

const WORKBENCH = { id: 'doc', title: '**Two** servers', summary: 'One.\n\nTwo.', entryFormat: 'html', updatedAtUtc: '2026-12-01T10:00:00Z' };

describe('reading content', () => {
  it('lists the headings of an HTML and a Markdown document and counts only visible words', () => {
    const words = 'word '.repeat(400);
    const html = documentContent({ workbench: WORKBENCH, html: `<h1>Start</h1><script>${words}</script><p>${words}</p><h3 id="own">End</h3>` } as
      unknown as WorkbenchDocument, null, 'Demo App');
    expect(html).toMatchObject({ title: 'Two servers', minutes: 2, projectName: 'Demo App', short: [{ text: 'One.' }, { text: 'Two.' }] });
    expect(html.headings).toEqual([{ id: 'studio-heading-0', index: 0, level: 1, text: 'Start' }, { id: 'own', index: 1, level: 3, text: 'End' }]);
    const markdown = documentContent({ workbench: { ...WORKBENCH, entryFormat: 'markdown' }, html: '# Start\n\nText\n\n## `Next`' } as
      unknown as WorkbenchDocument, null, 'Demo App');
    expect(markdown.headings.map(heading => [heading.level, heading.text])).toEqual([[1, 'Start'], [2, 'Next']]);
  });

  it('writes a release page as notes without card keys', () => {
    const card = (note: string, maintenance = false) => ({ key: 'DEMO-1', title: note, note, maintenance, edited: false });
    const content = releaseContent({
      release: { releaseId: 'r', version: 'v2.0.0', commitSha: '0a1b2c3', channel: 'stable', createdAtUtc: '2026-12-09T12:00:00Z' },
      liveIn: [], plans: [{ dossierPath: null, dossierId: null, title: 'Phone', cards: [card('Four pages.'), card('Cleanup', true)] }],
    } as unknown as ReleasePageView, 'PROJ-1');
    expect(content.document.html).toBe('# What changed in version 2.0.0\n\nThis version has 2 changes. It is not live yet.'
      + '\n\n## Phone\n\n- Four pages.\n\n1 small maintenance change came with it.');
    expect(content.headings.map(heading => heading.text)).toEqual(['What changed in version 2.0.0', 'Phone']);
    expect(content.document.workbench.openDecisionCount).toBeUndefined();
  });

  it('writes a report with its figures and open points', () => {
    const content = reportContent('ws', { id: 'r', teamMemberId: 'qa', publishedAtUtc: '2026-12-09T12:00:00Z', state: 'published',
      statusReason: 'All passed.', figures: [{ name: 'Pages', value: 14, unit: 'pages' }],
      openItems: [{ itemId: 'i', title: 'Slow page', body: 'Four seconds.' }] }, 'Quality');
    expect(content.document.html).toBe('# Report from Quality\n\nAll passed.\n\n## Figures\n\n- Pages: 14 pages\n\n## Slow page\n\nFour seconds.');
    expect(content.projectName).toBeNull();
  });
});
