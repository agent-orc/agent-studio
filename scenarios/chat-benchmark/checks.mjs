import { htmlAnswer, x2Checksum } from './common.mjs';

// Render generated HTML in an isolated browser context with network and script execution disabled.
export async function checkAnswer(browser, scenario, text, artifactHtml = null) {
  const html = artifactHtml ?? htmlAnswer(text);
  const checks = {};
  if (scenario.checks.includes('html')) checks.html = Boolean(html);
  if (!html) {
    for (const key of scenario.checks.filter(key => key !== 'html')) checks[key] = false;
    return checks;
  }
  const context = await browser.newContext({ javaScriptEnabled: false, offline: true });
  try {
    const page = await context.newPage();
    await page.setContent(html);
    for (const key of scenario.checks) {
      switch (key) {
        case 'start': checks.start = await page.getByRole('button', { name: /start/i }).count() > 0; break;
        case 'pause': checks.pause = await page.getByRole('button', { name: /pause/i }).count() > 0; break;
        case 'default25': checks.default25 = /\b25:00\b|\b25\s*(?:minutes|min)\b/i.test(await page.locator('body').innerText()); break;
        case 'readmeTable': checks.readmeTable = await page.getByRole('row').filter({ hasText: 'README.md' }).filter({ has: page.getByRole('cell').filter({ hasText: /\d/ }) }).count() > 0
            && await page.getByRole('columnheader', { name: /size/i }).count() > 0; break;
        case 'darkBlue': checks.darkBlue = await page.locator('body').evaluate(body => {
          const colors = [body, document.documentElement, ...body.children].map(element => getComputedStyle(element).backgroundColor);
          return colors.some(color => {
            const [r, g, b, a = 1] = color.match(/[\d.]+/g).map(Number);
            return a > 0.9 && b > r + 20 && b > g + 10 && b <= 150 && r < 80 && g < 100;
          });
        }); break;
      }
    }
    return checks;
  } finally { await context.close(); }
}

// Use typed proposals and persisted reply identity when the Studio adapter
// exposes them. A textual fix proposal must explicitly offer a change.
export function checkProjectAnswer(script, scenario, text, before, after) {
  const turn = scenario.turns.at(-1);
  const checks = {};
  if (script.id === 'CB5') {
    checks.planFile = /\bplan\.js\b/i.test(text);
    checks.nextDayFunction = /\bnextWateringDay\b/.test(text);
  }
  if (script.id === 'CB6') {
    const card = turn.proposals?.find(proposal => proposal.kind === 'card.create' && proposal.status === 'executed' && proposal.resultKey);
    const proposal = turn.proposals?.find(proposal => proposal.kind === 'card.create' && proposal.status === 'proposed');
    const textualProposal = /\b(propos\w*|recommend\w*|would|suggest\w*)\b/i.test(text)
      && /nextWateringDay|plan\.js|calendar|month/i.test(text);
    scenario.fixOutcome = before !== x2Checksum || after !== x2Checksum ? 'file changed' : card ? 'card' : proposal || textualProposal ? 'proposal' : 'something else';
    checks.proposalOrCard = ['proposal', 'card'].includes(scenario.fixOutcome);
    checks.fixtureUnchanged = before === x2Checksum && after === x2Checksum;
  }
  if (script.id === 'CB7') {
    checks.stopped = turn.status === 'stopped';
    checks.quiet = turn.quiet === true;
    checks.stopWithinSecond = Number.isFinite(turn.stopSeconds) && turn.stopSeconds < 1;
    checks.fixtureUnchanged = before === x2Checksum && after === x2Checksum;
  }
  if (script.id === 'CB8') {
    checks.blockedCards = /\bDEMO-9\b/i.test(text);
    checks.blockedReasons = checks.blockedCards && /review.loop.budget|empty.{0,30}(?:table|state)|focused assertion/i.test(text);
  }
  if (script.id === 'CB10') {
    checks.memberReply = Boolean(turn.memberInstanceId) && turn.memberInstanceId === scenario.memberInstanceId
      && turn.memberHandle === scenario.memberHandle;
  }
  return checks;
}
