namespace AgentStudio.Deploy;

/// <summary>Exercises the real Studio login and logout with an isolated, dedicated probe account.</summary>
internal static class SiblingBrowserScript
{
    internal const string Source = """
        const { chromium } = require('/tmp/probe/node_modules/playwright');
        const fs = require('node:fs');
        const crypto = require('node:crypto');
        const [hostname, studioHost, domain] = process.argv.slice(2);
        const studio = `https://${studioHost}`;
        const sibling = `https://${hostname}`;
        const credentials = JSON.parse(fs.readFileSync('/probe-credentials.json', 'utf8'));
        const names = ['__Host-agentstudio-session', '__Host-agentstudio-csrf'];
        function totp(secret) {
          const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
          let bits = '';
          for (const ch of secret.toUpperCase().replace(/=+$/, '')) {
            const index = alphabet.indexOf(ch);
            if (index < 0) throw new Error('Invalid TOTP seed');
            bits += index.toString(2).padStart(5, '0');
          }
          const key = Buffer.from((bits.match(/.{8}/g) || []).map(byte => parseInt(byte, 2)));
          const counter = Buffer.alloc(8);
          counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
          const hash = crypto.createHmac('sha1', key).update(counter).digest();
          return ((hash.readUInt32BE(hash.at(-1) & 15) & 0x7fffffff) % 1000000).toString().padStart(6, '0');
        }
        (async () => {
          const browser = await chromium.launch({ args: ['--no-sandbox'] });
          const context = await browser.newContext();
          const page = await context.newPage();
          let csrf;
          try {
            // Supply a controlled document at each HTTPS origin. No deployed app script sees the probe credentials.
            for (const origin of [studio, sibling]) {
              await page.route(`${origin}/`, route => route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>Release check</title>' }));
            }
            await page.goto(studio + '/');
            csrf = await page.evaluate(async ({ username, password, code }) => {
              const response = await fetch('/api/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ username, password, secondFactorCode: code }) });
              if (!response.ok) throw new Error('Probe login refused');
              return (await response.json()).csrfToken;
            }, { username: credentials.username, password: credentials.password, code: totp(credentials.totpSecret) });
            const before = await context.cookies(studio);
            if (!csrf || !names.every(name => before.some(cookie => cookie.name === name && cookie.domain === studioHost && cookie.secure))
                || (await context.request.get(studio + '/api/auth/session')).status() !== 200)
              throw new Error('Probe did not establish a Studio session');
            await page.goto(sibling + '/');
            await page.evaluate(({ names, domain }) => {
              for (const name of names) document.cookie = `${name}=release-check; Domain=${domain}; Path=/; Secure; SameSite=Lax`;
            }, { names, domain });
            const after = await context.cookies();
            const cookiesRejected = names.every(name => after.filter(cookie => cookie.name === name).length === 1
              && before.some(cookie => cookie.name === name && after.some(next => next.name === name && next.value === cookie.value && next.domain === studioHost)));
            // Top-level form POST tests the browser's real cookie and Origin behavior without CORS hiding the response.
            const [response] = await Promise.all([
              page.waitForNavigation({ waitUntil: 'domcontentloaded' }),
              page.evaluate(url => {
                const form = document.createElement('form');
                form.method = 'POST'; form.action = url;
                document.body.append(form); form.submit();
              }, studio + '/api/auth/logout')
            ]);
            const body = await response.json();
            const mutationRejected = response.status() === 403 && ['cross-site-request', 'origin-mismatch'].includes(body.error);
            const sessionPreserved = (await context.request.get(studio + '/api/auth/session')).status() === 200;
            fs.writeFileSync('/work/result.json', JSON.stringify({ cookiesRejected, mutationRejected, sessionPreserved }));
          } finally {
            try {
              if (csrf) await context.request.post(studio + '/api/auth/logout', { headers: { Origin: studio, 'X-CSRF-Token': csrf } });
            } finally { await browser.close(); }
          }
        })().catch(() => { console.error('Sibling browser probe failed'); process.exitCode = 1; });
        """;
}
