import type { Page } from '@playwright/test';

/** Stored member pictures (AGT-5549) as `GET /api/workspaces/{id}/portraits/{sha256}` serves them, for specs with a mocked backend. */
const picture = (parts: string) => `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200">${parts}</svg>`;
const petals = (fill: string) => [0, 60, 120, 180, 240, 300].map(turn =>
  `<path transform="rotate(${turn} 100 92)" fill="${fill}" d="M100 88C78 66 82 30 100 24C118 30 122 66 100 88Z"/>`).join('');

const PICTURES: Readonly<Record<string, string>> = {
  ['1a'.repeat(32)]: picture('<rect width="200" height="200" fill="#dfe9df"/>'
    + '<path d="M97 100H103V200H97Z" fill="#4d7a58"/><path d="M103 164C124 140 146 142 156 150C146 168 124 174 103 172Z" fill="#6a9a72"/>'
    + petals('#d9694f') + '<rect x="86" y="78" width="28" height="28" rx="14" fill="#f3c969"/>'),
  ['2b'.repeat(32)]: picture('<rect width="200" height="200" fill="#d8dff0"/>'
    + '<path d="M97 100H103V200H97Z" fill="#3f6d6b"/><path d="M97 158C76 134 54 138 44 146C54 164 76 168 97 166Z" fill="#5d918c"/>'
    + petals('#5a63b5') + '<rect x="84" y="76" width="32" height="32" rx="16" fill="#f1e3b4"/>'),
};
const [FIRST, SECOND] = Object.keys(PICTURES);

const urlOf = (workspace: string, sha256: string) => `/api/workspaces/${workspace}/portraits/${sha256}`;

/** Two stored pictures of a workspace. Every other address answers 404 and the page falls back. */
export async function mockPortraits(page: Page, workspace: string): Promise<{ first: string; second: string; missing: string }> {
  await page.route('**/api/workspaces/*/portraits/*', route => {
    const body = PICTURES[new URL(route.request().url()).pathname.split('/').at(-1)!];
    return body ? route.fulfill({ contentType: 'image/svg+xml', body,
      headers: { 'Content-Security-Policy': "default-src 'none'", 'X-Content-Type-Options': 'nosniff' } })
      : route.fulfill({ status: 404, json: { error: 'portrait-not-found' } });
  });
  return { first: urlOf(workspace, FIRST), second: urlOf(workspace, SECOND), missing: urlOf(workspace, '3c'.repeat(32)) };
}
