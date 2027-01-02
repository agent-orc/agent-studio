import type { CardPicture, CardScene } from './card-picture';

/** A picture as the server names it, for the specs of the gallery. */
export function picture(path: string, change: Partial<CardPicture> = {}): CardPicture {
  const phone = path.includes('390');
  return {
    path: `results/${path}`, url: `/${path}`, stage: path.includes('before') ? 'before' : 'after', device: phone ? 'phone' : 'desktop',
    viewWidth: phone ? 390 : 1440, theme: path.includes('dark') ? 'dark' : 'light', width: phone ? 390 : 1440, height: 900, sizeBytes: 9,
    seen: 'yes', takenAt: '2026-12-28T04:33:00Z', attempt: 1, source: 'unlabeled', marks: [], ...change,
  };
}

export const scene = (id: string, ...pictures: CardPicture[]): CardScene => ({ id, title: id, description: null, pictures });
