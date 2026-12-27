import { describe, expect, it } from 'vitest';
import { ISOLATED_HTML_READING_READY_MESSAGE, identifyHeadings } from './sandboxed-html-reading';
import { buildIsolatedHtmlSrcdoc } from './sandboxed-html.util';

describe('reading mode of the isolated frame', () => {
  it('names headings the same way for the list and for the frame', () => {
    const html = '<h1>One</h1><h2 id="own">Two <b>words</b></h2><h2></h2><h4>Too deep</h4><h3>Three</h3>';
    const page = new DOMParser().parseFromString(html, 'text/html');
    const headings = identifyHeadings(page.body);
    expect(headings).toEqual([
      { id: 'studio-heading-0', index: 0, level: 1, text: 'One' }, { id: 'own', index: 1, level: 2, text: 'Two words' },
      { id: 'studio-heading-3', index: 3, level: 3, text: 'Three' },
    ]);
    const frame = new DOMParser().parseFromString(buildIsolatedHtmlSrcdoc(html, { reading: true }), 'text/html');
    for (const heading of headings) expect(frame.getElementById(heading.id)?.textContent).toBe(heading.text);
  });

  it('adds its script only when asked and keeps the frame policy', () => {
    const plain = buildIsolatedHtmlSrcdoc('<p>Text</p>');
    const reading = buildIsolatedHtmlSrcdoc('<p>Text</p>', { reading: true });
    expect(plain).not.toContain(ISOLATED_HTML_READING_READY_MESSAGE);
    expect(reading).toContain(ISOLATED_HTML_READING_READY_MESSAGE);
    const policy = (srcdoc: string) => new DOMParser().parseFromString(srcdoc, 'text/html')
      .querySelector('meta[http-equiv="Content-Security-Policy"]')?.getAttribute('content');
    expect(policy(plain)).toBeTruthy();
    expect(policy(reading)).toBe(policy(plain));
  });
});
