import type { Page } from '@playwright/test';
import type { CardPicture, CardPicturesView, CardScene, PictureDevice, PictureStage, PictureTheme } from '../../src/app/features/task-detail/components/card-pictures/card-picture';
import { json, resource, TASK_ID } from './delivery-tab-fixture';
import { mockOverviewTab, type OverviewFixture } from './overview-tab-fixture';

/** Pictures of a card for Overview and the gallery (AGT-5869). Each picture is a drawing of a small board in the state its name says. */
const STATUS = ['# Status', '', '- Result: Success', '', '## Overview', '- Problem: The board hid its filter.', '- Solution: The filter stands in the header.', '',
  '## What Was Done', '- The filter of the board stands in the header and keeps its choice.', '- Each lane shows how many cards it holds.',
  '- `BoardFilter` reads the address, so a link opens the same cards.', '- The phone shows one lane at a time.', '', '## Open Items', '- None.'].join('\n');

const SIZES: Record<PictureDevice, [number, number]> = { desktop: [1440, 900], phone: [390, 844] };
const marks = (device: PictureDevice): CardPicture['marks'] => [
  { number: 1, rect: device === 'phone' ? { x: 50, y: 1.5, width: 48, height: 7 } : { x: 72, y: 1.5, width: 27, height: 6.5 }, before: 'The filter was hidden in a menu.', after: 'The filter stands in the header.' },
  { number: 2, rect: device === 'phone' ? { x: 3, y: 14, width: 94, height: 4.5 } : { x: 0.7, y: 12, width: 98.6, height: 5.5 }, before: 'A lane had no count.', after: 'Each lane shows its count.' },
];

function picture(view: string, stage: PictureStage, device: PictureDevice, theme: PictureTheme, change: Partial<CardPicture> = {}): CardPicture {
  const [width, height] = SIZES[device];
  const path = `results/${view}/${stage}-${width}-${theme}.png`;
  return { path, url: `/api/tasks/${TASK_ID}/screenshot?path=${encodeURIComponent(path.slice(8))}`, stage, device, viewWidth: width, theme, width, height,
    sizeBytes: 90_000, seen: 'yes', takenAt: '2026-12-28T04:33:00Z', attempt: 2, source: 'unlabeled', marks: [], ...change };
}

const complete = (view: string) => (['after', 'before'] as const).flatMap(stage => (['desktop', 'phone'] as const)
  .flatMap(device => (['light', 'dark'] as const).map(theme => picture(view, stage, device, theme, { marks: marks(device) }))));

const scene = (id: string, title: string, description: string | null, pictures: CardPicture[]): CardScene => ({ id, title, description, pictures });

/** Four scenes: a complete one, one that is new, one without a dark theme and one whose name tells no view. */
export function cardPictures(): CardPicturesView {
  return { scenes: [
    scene('board', 'Board with its filter', 'The filter stands in the header. Each lane shows its count.', complete('board')),
    scene('card-head', 'Card head', null, (['desktop', 'phone'] as const).flatMap(device => (['light', 'dark'] as const)
      .map(theme => picture('card-head', 'after', device, theme, { seen: 'no', source: 'mocked' })))),
    scene('deploy-list', 'Deploy list', null, [picture('deploy-list', 'after', 'desktop', 'light', { seen: 'not-recorded' }),
      picture('deploy-list', 'after', 'desktop', 'light', { path: 'results/deploy-list/1440-light.png', takenAt: '2026-12-27T21:10:00Z', attempt: 1, seen: 'yes',
        url: `/api/tasks/${TASK_ID}/screenshot?path=deploy-list%2F1440-light.png` }),
      picture('deploy-list', 'before', 'desktop', 'light', { seen: 'not-recorded' })]),
    scene('empty-list', 'Empty list', null, [picture('empty-list', 'after', 'phone', 'dark', { path: 'results/empty-list.png', theme: null })]),
  ] };
}

/** The drawing behind a picture path: a board with lanes, before or after the change, in the theme and size of its name. */
function drawing(path: string): string {
  const phone = /390|empty-list/.test(path);
  const [width, height] = SIZES[phone ? 'phone' : 'desktop'];
  const [back, panel, text, line, accent] = /dark|empty/.test(path)
    ? ['#14161f', '#1f2230', '#d5d9e6', '#3a3f55', '#6fa3ef'] : ['#f4f5f8', '#ffffff', '#2c3444', '#d1d5df', '#2f6fd0'];
  const after = !path.includes('before');
  const lanes = phone ? ['Ready'] : ['Ready', 'In work', 'Review', 'Done'];
  const laneWidth = (width - 32 - (lanes.length - 1) * 16) / lanes.length;
  const label = (x: number, y: number, size: number, content: string, fill = text) => `<text x="${x}" y="${y}" font-size="${size}" fill="${fill}">${content}</text>`;
  const box = (x: number, y: number, w: number, h: number, fill = panel) => `<rect x="${x}" y="${y}" width="${w}" height="${h}" rx="8" fill="${fill}" stroke="${line}"/>`;
  const title = path.split('/')[0].replace(/\.png$/, '').replace(/-/g, ' ');
  const columns = lanes.map((lane, index) => {
    const x = 16 + index * (laneWidth + 16);
    const cards = Array.from({ length: 5 - index }, (_, row) => box(x + 12, 164 + row * 92, laneWidth - 24, 80, back) + label(x + 28, 196 + row * 92, 16, `Card ${index * 5 + row + 1}`)
      + label(x + 28, 222 + row * 92, 14, 'Waits for a free place')).join('');
    return box(x, 112, laneWidth, height - 136) + label(x + 16, 144, 18, lane) + (after ? label(x + laneWidth - 32, 144, 18, String(5 - index), accent) : '') + cards;
  }).join('');
  const filter = after ? box(width - (phone ? 190 : 390), 18, phone ? 174 : 374, 46, back) + label(width - (phone ? 176 : 374), 47, 16, 'Filter: all cards') : label(width - 44, 47, 24, '…');
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}" font-family="sans-serif">`
    + `<rect width="${width}" height="${height}" fill="${back}"/><rect width="${width}" height="80" fill="${panel}"/>${label(24, 50, 24, title)}${filter}${columns}</svg>`;
}

export interface PicturesFixture extends OverviewFixture {
  pictures?: CardPicturesView;
  status?: string;
  /** The read of the pictures fails while this is true. */
  broken?: () => boolean;
  /** Holds every picture back until it resolves. */
  hold?: Promise<void>;
}

/** @returns The paths of the pictures the page asked for, in order. */
export async function mockPictures(page: Page, fixture: PicturesFixture = {}): Promise<string[]> {
  await mockOverviewTab(page, fixture);
  const asked: string[] = [];
  const pictures = fixture.pictures ?? cardPictures();
  const at = `**/api/tasks/${TASK_ID}`;
  await page.route(`${at}/details/documents**`, route => json(route, resource('documents', { name: 'status', markdown: fixture.status ?? STATUS, summaryState: null })));
  await page.route(`${at}/pictures?**`, route => fixture.broken?.()
    ? route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"fixture"}' }) : json(route, pictures));
  await page.route(`${at}/screenshot?**`, async route => {
    const path = new URL(route.request().url()).searchParams.get('path')!;
    asked.push(path);
    await fixture.hold;
    await route.fulfill({ contentType: 'image/svg+xml', body: drawing(path) });
  });
  // What the page read before the gallery. The pictures of the state before this card need it.
  const all = pictures.scenes.flatMap(item => item.pictures.map(entry => ({ ...entry, title: item.title })));
  await page.route(`${at}/screenshots**`, route => json(route, { jobId: TASK_ID, screenshots: all.map(entry => ({ jobId: TASK_ID, jobTitle: '', projectName: 'fixture',
    watchPath: '', fileName: entry.path, relativePath: entry.path, url: entry.url, sizeBytes: entry.sizeBytes, width: entry.width, height: entry.height,
    caption: entry.title, status: null, source: entry.source, compositeParts: [], localPath: '', timestampUtc: entry.takenAt })) }));
  await page.route(`${at}/picture-pairs**`, route => json(route, { jobId: TASK_ID, pairs: all.filter(entry => entry.stage === 'after').flatMap(after => {
    const before = all.find(entry => entry.stage === 'before' && entry.title === after.title && entry.device === after.device && entry.theme === after.theme);
    return before ? [{ view: after.title, width: after.viewWidth, theme: after.theme, before, after, marks: after.marks }] : [];
  }) }));
  return asked;
}
