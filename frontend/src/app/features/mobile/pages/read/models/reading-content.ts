import { markdownToHtml } from 'coding-agent-chat/markdown';
import type { WorkbenchDocument, WorkbenchListItem } from '../../../../../models/project-docs.model';
import { identifyHeadings, type DocumentHeading } from '../../../../../services/sandboxed-html-reading';
import type { ReleasePageView } from '../../../../release-pages';
import { count, dayLabel, minutesOf, releaseTitle, reportItem, type PublishedReport, type ReadingItem } from './reading-item';
import { escapeMarkdown, plainText, shortBlocks, type ShortBlock } from './reading-text';

/** What the reader shows, whatever the source. */
export interface ReadingContent {
  readonly title: string;
  readonly short: readonly ShortBlock[];
  /** The full text for the report frame. A release page or a report is a Markdown document without questions. */
  readonly document: WorkbenchDocument;
  readonly headings: readonly DocumentHeading[];
  readonly minutes: number;
  /** The change date a read mark names. */
  readonly version: string;
  /** The project that owns the document; null when the text belongs to none. */
  readonly projectName: string | null;
}

export function documentContent(document: WorkbenchDocument, item: ReadingItem | null, projectName: string): ReadingContent {
  const { workbench } = document;
  const page = parsePage(document);
  return {
    title: plainText(workbench.title), short: shortBlocks(workbench.summary), document, headings: identifyHeadings(page.body),
    minutes: item?.minutes ?? minutesOf(visibleText(page)), version: item?.updatedAt ?? workbench.updatedAtUtc, projectName,
  };
}

export function releaseContent(page: ReleasePageView, project: string): ReadingContent {
  const cards = page.plans.flatMap(plan => plan.cards);
  const maintenance = cards.filter(card => card.maintenance).length;
  const live = page.liveIn.map(environment =>
    environment.sinceUtc ? `${environment.name} since ${dayLabel(environment.sinceUtc)}` : environment.name).join(' and ');
  const plans = page.plans.map(plan => ({ title: plan.title, notes: plan.cards.filter(card => !card.maintenance).map(card => card.note) }))
    .filter(plan => plan.notes.length > 0);
  const intro = `This version has ${count(cards.length, 'change')}.${live ? ` It is live in ${live}.` : ' It is not live yet.'}`;
  const markdown = [
    intro,
    ...plans.map(plan => `## ${escapeMarkdown(plan.title)}\n\n${plan.notes.map(note => `- ${escapeMarkdown(note)}`).join('\n')}`),
    ...(maintenance ? [`${count(maintenance, 'small maintenance change')} came with it.`] : []),
  ].join('\n\n');
  return textContent(releaseTitle(page.release), page.release.createdAtUtc, markdown, [
    { kind: 'paragraph', text: intro },
    ...plans.map<ShortBlock>(plan => ({ kind: 'paragraph', text: `${plainText(plan.title)}: ${count(plan.notes.length, 'change')}.` })),
  ], project);
}

export function reportContent(workspaceId: string, report: PublishedReport, member: string | null): ReadingContent {
  const summary = report.statusReason?.trim() || `${count(report.openItems.length, 'open point')} on ${dayLabel(report.publishedAtUtc)}.`;
  const figures = (report.figures ?? []).map(figure => `- ${escapeMarkdown(figure.name)}: ${figure.value} ${escapeMarkdown(figure.unit)}`);
  const markdown = [
    escapeMarkdown(summary),
    ...(figures.length ? [`## Figures\n\n${figures.join('\n')}`] : []),
    ...report.openItems.map(item => `## ${escapeMarkdown(item.title)}${item.body ? `\n\n${item.body}` : ''}`),
  ].join('\n\n');
  return textContent(reportItem(workspaceId, report, member).title, report.publishedAtUtc, markdown, [
    ...shortBlocks(summary),
    ...report.openItems.map<ShortBlock>(item => ({ kind: 'paragraph', text: plainText(item.title) })),
  ], null);
}

function textContent(title: string, version: string, text: string, short: readonly ShortBlock[],
  projectName: string | null): ReadingContent {
  const workbench: WorkbenchListItem = {
    id: '', title, summary: '', status: 'documented', entryFormat: 'markdown', phase: null, updatedAtUtc: version,
    entryPath: '', valid: true, error: null, sourceTaskKeys: [],
  };
  const markdown = `# ${escapeMarkdown(title)}\n\n${text}`;
  const document: WorkbenchDocument = { workbench, html: markdown, branch: null, revision: null, workingTreeModified: false, fingerprint: null };
  return {
    title, short, document, headings: identifyHeadings(parsePage(document).body), minutes: minutesOf(text), version, projectName,
  };
}

/** Inert parse for the list of headings; the reader renders Markdown with `cac-markdown` and HTML in its frame. */
function parsePage(document: WorkbenchDocument): Document {
  const html = document.workbench.entryFormat === 'markdown' ? markdownToHtml(document.html) : document.html;
  return new DOMParser().parseFromString(html, 'text/html');
}

function visibleText(page: Document): string {
  const body = page.body.cloneNode(true) as HTMLElement;
  body.querySelectorAll('script, style, svg').forEach(element => element.remove());
  return body.textContent ?? '';
}
