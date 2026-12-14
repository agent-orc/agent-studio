import { describe, expect, it } from 'vitest';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import {
  PREVIEW_SANDBOX, conceptPreviews, documentPreviewLinks, pickPreview, previewAddress, previewFileUrl,
  safePreviewUrl, sessionHtmlPreview, sessionUrlPreview,
} from './concept-preview.model';

function document(html: string, entryFormat: 'html' | 'markdown' = 'html'): WorkbenchDocument {
  return {
    workbench: { id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat },
    html, branch: 'main', revision: null, workingTreeModified: false, fingerprint: null,
  } as unknown as WorkbenchDocument;
}

const FILES = [
  { path: 'index.html', repoPath: 'docs/export-retention/index.html', bytes: 10 },
  { path: 'mockups/list.html', repoPath: 'docs/export-retention/mockups/list.html', bytes: 20 },
];

describe('concept previews', () => {
  it('never grants the Studio origin to a preview frame', () => {
    expect(PREVIEW_SANDBOX).toBe('allow-scripts');
    expect(PREVIEW_SANDBOX).not.toContain('allow-same-origin');
  });

  it('lists the delivered files, then the https links of the document, then the session entries', () => {
    const delivered = document(`<p><a href="https://example.com/mockup">Live mockup</a>
      <a href="http://example.com/plain">plain http</a> <a href="javascript:alert(1)">script</a>
      <a href="../other/index.html">relative</a> <a href="https://example.com/mockup">again</a>
      <a href="https://example.org/a/b"></a></p>`);
    const session = [sessionUrlPreview(1, 'Draft', '/api/health')!];

    const previews = conceptPreviews(FILES, delivered, session);

    expect(previews.map(preview => preview.id)).toEqual([
      'file:index.html', 'file:mockups/list.html',
      'url:https://example.com/mockup', 'url:https://example.org/a/b', 'session:1',
    ]);
    expect(previews.map(preview => preview.title)).toEqual([
      'index.html', 'mockups/list.html', 'Live mockup', 'example.org/a/b', 'Draft',
    ]);
    expect(previews[1].origin).toBe('delivered');
    expect(previews[4].origin).toBe('session');
  });

  it('reads https links from a markdown delivery', () => {
    const links = documentPreviewLinks(document('See [the mockup](https://example.com/m) and <https://example.com/n>.\n[local](./x.html)', 'markdown'));

    expect(links.map(link => link.url)).toEqual(['https://example.com/m', 'https://example.com/n']);
  });

  it('accepts only https URLs and Studio-relative paths', () => {
    expect(safePreviewUrl(' https://example.com/a?b=1#c ')).toBe('https://example.com/a?b=1#c');
    expect(safePreviewUrl('/api/projects/demo/workbenches/x/previews/index.html')).toBe('/api/projects/demo/workbenches/x/previews/index.html');
    for (const refused of ['http://example.com', '//evil.example/x', 'javascript:alert(1)', 'data:text/html,<p>',
      'blob:https://example.com/1', 'mockup.html', '../index.html', '/\\evil.example', '', 'https://exa mple.com'])
      expect(safePreviewUrl(refused), refused).toBeNull();
    expect(sessionUrlPreview(2, '', 'http://example.com')).toBeNull();
  });

  it('serves a delivered file through the sandboxed route with every segment encoded', () => {
    expect(previewFileUrl('Demo App', 'export-retention', 'mock ups/list #1.html'))
      .toBe('/api/projects/Demo%20App/workbenches/export-retention/previews/mock%20ups/list%20%231.html');
  });

  it('names a session HTML file and shows its address', () => {
    const preview = sessionHtmlPreview(3, '  ', 'draft.html', '<h1>Draft</h1>');

    expect(preview).toMatchObject({ id: 'session:3', kind: 'html', origin: 'session', title: 'draft.html' });
    expect(previewAddress(preview)).toBe('session://draft.html');
    expect(previewAddress({ id: 'file:index.html', kind: 'file', origin: 'delivered', title: 'index.html',
      path: 'index.html', repoPath: 'docs/export-retention/index.html' })).toBe('docs/export-retention/index.html');
  });

  it('keeps a selector on its preview and falls back by position', () => {
    const previews = conceptPreviews(FILES, null, []);

    expect(pickPreview(previews, 'file:mockups/list.html', 0)?.id).toBe('file:mockups/list.html');
    expect(pickPreview(previews, 'session:9', 1)?.id).toBe('file:mockups/list.html');
    expect(pickPreview(previews.slice(0, 1), null, 1)?.id).toBe('file:index.html');
    expect(pickPreview([], null, 0)).toBeNull();
  });
});
