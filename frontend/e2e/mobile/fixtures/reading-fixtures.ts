/** Documents, a release page and a report for the phone reader (AGT-5396). */

export const PROJECT = { id: 'PROJ-001', name: 'Agent Studio' };
export const SERVERS_ID = 'two-servers';
export const NOTES_ID = 'release-notes-guide';
export const SERVERS_TITLE = 'Two servers and one Studio';
export const NOTES_TITLE = 'How we write release notes';

export function daysAgo(days: number): string {
  return new Date(Date.now() - days * 86_400_000).toISOString();
}

function brief(id: string, title: string, change: Record<string, unknown>) {
  return {
    id, key: null, title, kind: 'concept', updatedAt: daysAgo(30), sentence: '', minutes: 4, questions: 0, current: true, ...change,
  };
}

const SERVERS_CHANGED = daysAgo(0.4);
export const BRIEF = {
  count: 9,
  projects: [{
    ...PROJECT,
    documents: [
      brief(SERVERS_ID, SERVERS_TITLE, {
        key: 'AGT-W12', updatedAt: SERVERS_CHANGED, minutes: 8, questions: 2,
        sentence: 'The Studio runs on two servers, so an update of one server never stops the work on the other.',
      }),
      brief(NOTES_ID, NOTES_TITLE, {
        key: 'AGT-W13', kind: 'guide', updatedAt: daysAgo(2), minutes: 3,
        sentence: 'A release note says in one sentence what is better for the person who uses the product.',
      }),
      brief('quota-reading', 'Reading the quota early enough', {
        updatedAt: daysAgo(0.6), minutes: 5, sentence: 'The Studio reads the quota before it starts new work, not after it ran out.',
      }),
      brief('goal-days', 'A goal for every day of the week', { sentence: 'Each day has one goal that the team can reach.', minutes: 8 }),
      brief('landing-lane', 'The landing lane', { sentence: 'Finished work waits in one place until it is delivered.', minutes: 6 }),
      brief('phone-plan', 'Plan for the phone view', { kind: 'plan', sentence: 'Four pages replace the board on a small screen.', minutes: 4 }),
      brief('design-rules', 'Design rules of the Studio', { kind: 'guide', sentence: 'One look for every page.', minutes: 12 }),
      brief('old-hosting', 'Hosting before the move', {
        sentence: 'The first hosting setup used a single rented server.', minutes: 7, current: false, updatedAt: daysAgo(200),
      }),
      brief('gone-away', 'A document that moved', { sentence: 'This entry points to a document that is not there any more.' }),
    ],
  }],
};

const PARAGRAPH = 'The second server takes over when the first one is being updated. People who work in the Studio notice nothing, because '
  + 'every request goes to the server that is ready. The change of the active server takes a few seconds and needs no one at a keyboard.';
/** 1600 x 500, drawn with lines so a shrunken picture is easy to see. */
const WIDE_PICTURE = 'data:image/svg+xml;base64,' + Buffer.from(
  '<svg xmlns="http://www.w3.org/2000/svg" width="1600" height="500" viewBox="0 0 1600 500"><rect width="1600" height="500" fill="#dbe7f5"/>'
  + '<g fill="#fff" stroke="#35618f" stroke-width="4"><rect x="60" y="150" width="380" height="200"/><rect x="610" y="150" width="380" height="200"/>'
  + '<rect x="1160" y="150" width="380" height="200"/><path d="M440 250h170M990 250h170"/></g><g font-family="sans-serif" font-size="44" fill="#1d3b5a">'
  + '<text x="150" y="265">Browser</text><text x="700" y="265">Switch</text><text x="1240" y="265">Servers</text></g></svg>').toString('base64');

/** Written for the desktop: a fixed 1180 px column, two columns, a wide table and a wide picture. */
const SERVERS_HTML = `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>${SERVERS_TITLE}</title><style>
body { margin: 0; font: 13px/1.4 sans-serif; } main { width: 1180px; margin: 0 auto; padding: 48px 64px; }
.columns { display: grid; grid-template-columns: 540px 540px; gap: 24px; } table { width: 1100px; border-collapse: collapse; }
td, th { border: 1px solid #b8c4d0; padding: 8px; text-align: left; white-space: nowrap; } img { width: 100%; }
</style></head><body><main>
<h1>${SERVERS_TITLE}</h1><p>${PARAGRAPH}</p><p>${PARAGRAPH}</p>
<h2>What runs where</h2><p>${PARAGRAPH}</p>
<table><thead><tr><th>Part of the Studio</th><th>First server</th><th>Second server</th><th>What happens during an update</th><th>Time without service</th></tr></thead>
<tbody><tr><td>Pages in the browser</td><td>Active</td><td>Ready to take over</td><td>The second server answers the next request</td><td>None</td></tr>
<tr><td>Running work</td><td>Active</td><td>Waits</td><td>Work finishes on the server where it started</td><td>None</td></tr></tbody></table>
<h2>How a request finds its server</h2><p>${PARAGRAPH}</p><img src="${WIDE_PICTURE}" alt="The browser, the switch and the two servers"><p>${PARAGRAPH}</p>
<div class="columns"><p>${PARAGRAPH}</p><p>${PARAGRAPH}</p></div>
<h2>Decisions</h2>
<section data-decision-id="switch" data-decision-kind="single"><h3>Who changes the active server?</h3>
<ul><li data-option-id="auto">The Studio does it on its own</li><li data-option-id="person">A person presses a button</li></ul></section>
<section data-decision-id="night" data-decision-kind="single"><h3>When are the servers updated?</h3>
<ul><li data-option-id="night">Every night</li><li data-option-id="ready">As soon as an update is ready</li></ul></section>
<h2>Next steps</h2>${`<p>${PARAGRAPH}</p>`.repeat(6)}
</main></body></html>`;

const NOTES_MARKDOWN = `# ${NOTES_TITLE}

A release note says in **one sentence** what is better for the person who uses the product.

## Before you write

- Read the card once more.
- Name the person who gains something.

| Word to avoid | Better word | Why the better word helps the reader | Example from a real release |
| --- | --- | --- | --- |
| refactored | simpler | It names the result and not the work | The list opens faster |

## While you write

${`Write the way you would tell a colleague about the change. ${PARAGRAPH}\n\n`.repeat(6)}
## Afterwards

Read the note aloud. ${PARAGRAPH}
`;

const entry = (id: string, decisionId: string, question: string, options: Record<string, string>, recommended: string | null,
  rationale: string | null) => ({ id, decisionId, title: question, question, options, recommended, recommendation: null, rationale, status: 'open' });

export function serversDocument(recordedResponses: readonly unknown[], changedAt = SERVERS_CHANGED) {
  return {
    workbench: {
      id: SERVERS_ID, key: 'AGT-W12', title: SERVERS_TITLE,
      summary: 'The Studio runs on **two servers**, so an update of one server never stops the work on the other. '
        + 'Both servers use the same data. A small switch in front of them sends every request to the server that is ready.\n\n'
        + 'Until now each update stopped the Studio for about a minute. With this change nobody has to wait.',
      status: 'decision-pending', entryFormat: 'html', phase: 'decision-ready', updatedAtUtc: changedAt,
      entryPath: `docs/concepts/${SERVERS_ID}/index.html`, valid: true, error: null, sourceTaskKeys: [], openDecisionCount: 2,
      recordedResponses,
      decisionEntries: [
        entry('D1', 'switch', 'Who changes the active server?',
          { auto: 'The Studio does it on its own', person: 'A person presses a button' }, 'auto', 'Nobody has to be awake for it.'),
        entry('D2', 'night', 'When are the servers updated?', { night: 'Every night', ready: 'As soon as an update is ready' }, null, null),
      ],
    },
    html: SERVERS_HTML, branch: 'main', revision: 'revision-1', workingTreeModified: false, fingerprint: 'fingerprint-1',
  };
}

export const NOTES_DOCUMENT = {
  workbench: {
    id: NOTES_ID, key: 'AGT-W13', title: NOTES_TITLE,
    summary: 'A release note says in one sentence what is better for the person who uses the product.',
    status: 'documented', entryFormat: 'markdown', phase: null, updatedAtUtc: daysAgo(2), entryPath: `docs/guides/${NOTES_ID}/index.md`,
    valid: true, error: null, sourceTaskKeys: [], openDecisionCount: 0,
  },
  html: NOTES_MARKDOWN, branch: 'main', revision: 'revision-1', workingTreeModified: false, fingerprint: 'fingerprint-2',
};

const RELEASE = {
  release: { releaseId: 'release-1', version: 'v2.4.0', commitSha: '', channel: 'stable', createdAtUtc: daysAgo(1.5) },
  liveIn: [{ environmentId: 'env-1', name: 'Production', kind: 'production', sinceUtc: daysAgo(1.4) }],
};
export const RELEASE_LIST = [{ ...RELEASE, cardCount: 3 }];
export const RELEASE_PAGE = {
  ...RELEASE, previous: null, compareUrl: null, changelog: null, changes: null,
  plans: [{ dossierPath: null, dossierId: null, title: 'Phone view', cards: [
    { key: 'AGT-1', title: 'Pages', note: 'The Studio has four pages for the phone.', maintenance: false, edited: false },
    { key: 'AGT-2', title: 'Menu', note: 'The menu changes the theme.', maintenance: false, edited: false },
    { key: 'AGT-3', title: 'Cleanup', note: 'Cleanup', maintenance: true, edited: false },
  ] }],
};
export const REPORTS = [{
  id: 'report-1', teamMemberId: 'qa', instanceId: 'qa-1', publishedAtUtc: daysAgo(0.8), state: 'published',
  statusReason: 'All checks passed. Two pages load slowly.',
  figures: [{ name: 'Checked pages', value: 14, unit: 'pages' }],
  openItems: [{ itemId: 'item-1', title: 'The team page loads slowly', body: 'It needs about four seconds on a phone.' }],
}];
export const TEAM = { instances: [{ instanceId: 'qa-1', teamMemberId: 'qa', displayName: 'Quality' }], teamMembers: [{ id: 'qa', title: 'Quality' }] };
