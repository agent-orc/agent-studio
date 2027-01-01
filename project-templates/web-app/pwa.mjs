import { readFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';

export async function loadPwa(version) {
  const files = new Map([
    ['/', ['index.html', 'text/html; charset=utf-8']],
    ['/app.js', ['app.js', 'text/javascript; charset=utf-8']],
    ['/style.css', ['style.css', 'text/css; charset=utf-8']],
    ['/icon-192.png', ['icon-192.base64', 'image/png']],
    ['/icon-512.png', ['icon-512.base64', 'image/png']],
  ]);
  const assets = new Map();
  for (const [path, [filename, type]] of files) {
    const bytes = await readFile(new URL('public/' + filename, import.meta.url));
    assets.set(path, { type, body: filename.endsWith('.base64') ? Buffer.from(bytes.toString(), 'base64') : bytes });
  }
  const worker = await readFile(new URL('./public/sw.js', import.meta.url), 'utf8');
  const hash = createHash('sha256').update(version).update(worker);
  for (const { body } of assets.values()) hash.update(body);
  const release = version + '-' + hash.digest('hex').slice(0, 16);
  assets.set('/sw.js', {
    type: 'text/javascript; charset=utf-8',
    body: worker.replace("/* RELEASE */ 'development'", JSON.stringify(release))
      .replace('/* OFFLINE_FILES */ []', JSON.stringify([...files.keys()])),
  });

  return {
    assets,
    manifest(origin) {
      return {
        id: origin + '/',
        scope: origin + '/',
        start_url: origin + '/',
        name: `Web app ${version}`,
        short_name: `Web app ${version}`,
        display: 'standalone',
        background_color: '#f5f7fa',
        theme_color: '#182b42',
        icons: [192, 512].map(size => ({ src: `/icon-${size}.png`, sizes: `${size}x${size}`, type: 'image/png' })),
      };
    },
  };
}
