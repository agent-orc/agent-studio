import type { WorkbenchDocument, WorkbenchPreviewFile } from '../../../models/project-docs.model';

/**
 * AGT-5027: the HTML previews of a concept card. The Concept tab frames every
 * HTML file below the card's Dossier folder and every `https:` link of the
 * delivered document; the owner can add an HTML file or a URL for the browser
 * session. Agent-made HTML is untrusted: every frame is sandboxed without
 * `allow-same-origin`, so it never runs with the Studio's origin. Pure state,
 * so the frames and their tests share one source.
 */

/** The only sandbox capability a preview frame gets. Never add `allow-same-origin`. */
export const PREVIEW_SANDBOX = 'allow-scripts';

export interface PreviewViewport {
  id: 'fit' | '1440' | '768' | '390';
  label: string;
  /** Frame width in CSS pixels; null fills the stage. */
  width: number | null;
}

export const PREVIEW_VIEWPORTS: readonly PreviewViewport[] = [
  { id: 'fit', label: 'Fit', width: null },
  { id: '1440', label: '1440', width: 1440 },
  { id: '768', label: '768', width: 768 },
  { id: '390', label: '390', width: 390 },
];

export const PREVIEW_HEIGHT = { min: 320, max: 1200, step: 40, initial: 720 } as const;

/**
 * The scale that fits a fixed viewport width into the stage (UI-1): a 1440 px
 * page in a narrower stage is shown smaller instead of behind a horizontal
 * scrollbar. The framed page still lays out at its full viewport width.
 */
export function fitScale(viewportWidth: number | null, stageWidth: number): number {
  if (!viewportWidth || !(stageWidth > 0)) return 1;
  return Math.min(1, stageWidth / viewportWidth);
}

const MAX_DOCUMENT_LINKS = 20;
const MAX_TITLE = 120;
/** A session HTML file larger than this is refused; it lives in browser memory only. */
export const MAX_SESSION_HTML_BYTES = 5 * 1024 * 1024;

/** `file`: a delivered file served by the sandboxed route; `url`: a framed address; `html`: session HTML as srcdoc. */
type ConceptPreviewKind = 'file' | 'url' | 'html';

export interface ConceptPreview {
  /** Stable identity: `file:<path>`, `url:<href>` or `session:<n>`. */
  id: string;
  kind: ConceptPreviewKind;
  title: string;
  /** Delivered with the concept, or added for this browser session. */
  origin: 'delivered' | 'session';
  /** Folder-relative path of a delivered file. */
  path?: string;
  /** Repository path of a delivered file, for the address bar. */
  repoPath?: string;
  /** Address of a URL preview: an `https:` URL or a Studio-relative path. */
  url?: string;
  /** Markup of a session HTML file. */
  html?: string;
}

/** The sandboxed route that serves one file below the Dossier folder. */
export function previewFileUrl(projectName: string, workbenchId: string, path: string): string {
  const encodedPath = path.split('/').map(segment => encodeURIComponent(segment)).join('/');
  return `/api/projects/${encodeURIComponent(projectName)}/workbenches/${encodeURIComponent(workbenchId)}/previews/${encodedPath}`;
}

/**
 * A URL a frame may load: an absolute `https:` URL or a Studio-relative path
 * (`/...`, never `//host`). Anything else (http, javascript, data, blob,
 * relative paths) is refused with null.
 */
export function safePreviewUrl(raw: string | null | undefined): string | null {
  const value = raw?.trim() ?? '';
  // eslint-disable-next-line no-control-regex
  if (!value || /[\s\u0000-\u001f\\]/.test(value)) return null;
  if (value.startsWith('/')) {
    if (value.startsWith('//')) return null;
    try {
      const url = new URL(value, 'https://studio.invalid');
      return url.origin === 'https://studio.invalid' ? `${url.pathname}${url.search}${url.hash}` : null;
    } catch {
      return null;
    }
  }
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && url.hostname ? url.href : null;
  } catch {
    return null;
  }
}

/** The `https:` links of the delivered document, in order, once each. */
export function documentPreviewLinks(document: WorkbenchDocument): ConceptPreview[] {
  const links = document.workbench.entryFormat === 'markdown'
    ? markdownLinks(document.html) : htmlLinks(document.html);
  const seen = new Set<string>();
  const previews: ConceptPreview[] = [];
  for (const link of links) {
    const url = safePreviewUrl(link.href);
    if (!url || !url.startsWith('https:') || seen.has(url)) continue;
    seen.add(url);
    previews.push({ id: `url:${url}`, kind: 'url', origin: 'delivered', url, title: titleOf(link.text, url) });
    if (previews.length >= MAX_DOCUMENT_LINKS) break;
  }
  return previews;
}

function htmlLinks(html: string): { href: string; text: string }[] {
  if (!html) return [];
  const parsed = new DOMParser().parseFromString(html, 'text/html');
  return Array.from(parsed.querySelectorAll<HTMLAnchorElement>('a[href]'))
    .map(anchor => ({ href: anchor.getAttribute('href') ?? '', text: anchor.textContent ?? '' }));
}

function markdownLinks(markdown: string): { href: string; text: string }[] {
  const links: { href: string; text: string }[] = [];
  for (const match of markdown.matchAll(/\[([^\]]*)\]\((https:[^)\s]+)\)|<(https:[^>\s]+)>/g))
    links.push(match[2] ? { href: match[2], text: match[1] } : { href: match[3], text: '' });
  return links;
}

function titleOf(text: string, url: string): string {
  const clean = text.replace(/\s+/g, ' ').trim();
  if (clean) return clean.slice(0, MAX_TITLE);
  try {
    const parsed = new URL(url);
    return `${parsed.host}${parsed.pathname === '/' ? '' : parsed.pathname}`.slice(0, MAX_TITLE);
  } catch {
    return url.slice(0, MAX_TITLE);
  }
}

/**
 * The delivered HTML files of the Dossier folder as previews, named by their
 * path. The Dossier entry itself is read in the report (UI-1), never a second
 * time in a preview frame.
 */
function filePreviews(files: readonly WorkbenchPreviewFile[], entryPath: string | null): ConceptPreview[] {
  const entry = entryPath?.toLowerCase() ?? null;
  return files.filter(file => file.repoPath?.toLowerCase() !== entry).map(file => ({
    id: `file:${file.path}`, kind: 'file' as const, origin: 'delivered' as const,
    title: file.path, path: file.path, repoPath: file.repoPath,
  }));
}

/** The preview list: delivered files but the entry, then document links, then the session entries; once per id. */
export function conceptPreviews(files: readonly WorkbenchPreviewFile[], document: WorkbenchDocument | null,
  session: readonly ConceptPreview[]): ConceptPreview[] {
  const all = [...filePreviews(files, document?.workbench.entryPath ?? null), ...(document ? documentPreviewLinks(document) : []), ...session];
  const seen = new Set<string>();
  return all.filter(preview => !seen.has(preview.id) && !!seen.add(preview.id));
}

/** A session entry for a URL, or null when the address is not allowed. */
export function sessionUrlPreview(sequence: number, title: string, raw: string): ConceptPreview | null {
  const url = safePreviewUrl(raw);
  if (!url) return null;
  return { id: `session:${sequence}`, kind: 'url', origin: 'session', url, title: titleOf(title, url) };
}

/** A session entry for an HTML file, shown as srcdoc. */
export function sessionHtmlPreview(sequence: number, title: string, fileName: string, html: string): ConceptPreview {
  const name = title.replace(/\s+/g, ' ').trim() || fileName.trim() || 'Session HTML';
  return { id: `session:${sequence}`, kind: 'html', origin: 'session', html, title: name.slice(0, MAX_TITLE) };
}

/** What the address bar shows for a preview. */
export function previewAddress(preview: ConceptPreview): string {
  if (preview.kind === 'file') return preview.repoPath ?? preview.path ?? preview.title;
  if (preview.kind === 'url') return preview.url ?? '';
  return `session://${preview.title}`;
}

/** The preview a selector shows: the chosen id while it is listed, else the fallback position. */
export function pickPreview(previews: readonly ConceptPreview[], id: string | null, fallback: number): ConceptPreview | null {
  return previews.find(preview => preview.id === id)
    ?? previews[Math.min(fallback, previews.length - 1)]
    ?? null;
}
