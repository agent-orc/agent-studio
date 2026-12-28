/**
 * What a page reads from the board feed (AGT-5641). A page that shows no card
 * faces gets the slim board: identity, lane and run facts, enough for the
 * sidebar and footer counts and for the rows of Decisions. Every other page,
 * and one this list does not know, gets the board cards.
 */
interface PageAddress { kind: string; section?: string; page?: string | null }

const PAGES_WITHOUT_CARDS: ReadonlySet<string> = new Set([
  'team', 'decision-desk', 'decision-record', 'feed', 'magazine', 'workbenches', 'workbench',
  'structure', 'workspace-settings', 'url-preview', 'chat-history', 'progress',
]);
const WELCOME_PAGES_WITHOUT_CARDS: ReadonlySet<string> = new Set([
  'chats', 'chat', 'style-system', 'insights', 'benchmark', 'progress',
]);

/** Takes a parsed route or an open tab; both name the page by `kind`. */
export function pageShowsCards(page: PageAddress | null): boolean {
  if (!page) return true;
  if (page.kind === 'hub') return page.section !== 'git' && !/^settings(\/|$)/.test(page.section ?? '');
  if (page.kind === 'welcome') return !page.page || !WELCOME_PAGES_WITHOUT_CARDS.has(page.page);
  return !PAGES_WITHOUT_CARDS.has(page.kind);
}
