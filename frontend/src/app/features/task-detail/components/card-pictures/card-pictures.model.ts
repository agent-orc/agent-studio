import type { CardFiguresView } from '../../../../models/card-figures.model';
import type { CardPicture, CardScene, PictureDevice, PictureStage, PictureTheme } from './card-picture';
import type { SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';

/** What the person wants to see of each scene. */
export interface PictureWish {
  stage: PictureStage;
  device: PictureDevice;
  theme: PictureTheme;
}

export type PictureSize = 'fit' | 'actual';
export type PictureSide = keyof PictureWish;

/** The state counts more than the width, and the width more than the theme. */
const WEIGHTS: Readonly<Record<PictureSide, number>> = { stage: 4, device: 2, theme: 1 };
const SIDES = Object.keys(WEIGHTS) as PictureSide[];

const CHOICES: { [S in PictureSide]: { name: string; options: { value: PictureWish[S]; label: string }[] } } = {
  stage: { name: 'State', options: [{ value: 'before', label: 'Before' }, { value: 'after', label: 'After' }] },
  device: { name: 'Width', options: [{ value: 'desktop', label: 'Desktop' }, { value: 'phone', label: 'Phone' }] },
  theme: { name: 'Theme', options: [{ value: 'light', label: 'Light' }, { value: 'dark', label: 'Dark' }] },
};

/** One switch of the gallery. An option without a picture stays visible and disabled. */
export interface PictureSwitch {
  side: PictureSide;
  name: string;
  /** What the shown picture is; empty when its name does not tell. */
  value: string;
  options: SegmentedOption[];
}

/** The picture that fits the wish best. Equal ones keep their order, so the latest attempt wins. */
export function pickPicture(pictures: readonly CardPicture[], wish: PictureWish): CardPicture | null {
  const fit = (picture: CardPicture) => SIDES.reduce((sum, side) => sum + (picture[side] === wish[side] ? WEIGHTS[side] : 0), 0);
  return pictures.reduce<CardPicture | null>((best, picture) => !best || fit(picture) > fit(best) ? picture : best, null);
}

/** The wish after a switch: the scene has a picture for the new value, and the other sides follow the best one. */
export function wishAfter(scene: CardScene, wish: PictureWish, side: PictureSide, value: string): PictureWish {
  const next = { ...wish, [side]: value } as PictureWish;
  const picture = pickPicture(scene.pictures.filter(item => item[side] === value), next);
  return picture ? { stage: picture.stage, device: picture.device, theme: picture.theme ?? next.theme } : wish;
}

export function pictureSwitches(scene: CardScene, shown: CardPicture): PictureSwitch[] {
  return SIDES.map(side => ({
    side, name: CHOICES[side].name, value: shown[side] ?? '',
    options: CHOICES[side].options.map(({ value, label }) => ({
      value, label, testid: `picture-${side}-${value}`, disabled: !scene.pictures.some(picture => picture[side] === value),
    })),
  }));
}

/** All pictures of the same variant, the latest attempt first. */
export function versionsOf(scene: CardScene, shown: CardPicture): CardPicture[] {
  return scene.pictures.filter(picture => SIDES.every(side => picture[side] === shown[side]));
}

/** The name of a picture for a reader who does not see it. */
export function pictureLabel(scene: CardScene, picture: CardPicture): string {
  const sides = SIDES.map(side => CHOICES[side].options.find(option => option.value === picture[side])?.label.toLowerCase());
  return `${scene.title}, ${sides.filter(Boolean).join(', ')}`;
}

/** What the delivery says about the scene, else which variants there are. */
export function sceneText(scene: CardScene): string {
  if (scene.description) return scene.description;
  const has = (side: PictureSide, value: string) => scene.pictures.some(picture => picture[side] === value);
  const before = has('stage', 'before');
  const parts = [before && has('stage', 'after') ? 'Before and after' : before ? 'Before the change' : 'After the change'];
  const widths = [...new Set(scene.pictures.map(picture => picture.viewWidth).filter(width => width !== null))].sort((a, b) => b - a);
  if (widths.length) parts.push(`at ${listed(widths.map(String))} px`);
  const themes = (['light', 'dark'] as const).filter(theme => has('theme', theme));
  if (themes.length) parts.push(`in ${listed(themes)}`);
  return `${parts.join(', ')}.`;
}

const listed = (items: string[]) => items.length < 2 ? items.join('') : `${items.slice(0, -1).join(', ')} and ${items.at(-1)}`;

/** Why a card has no pictures, from what its delivery changed. Null while that is still read. */
export function noPicturesReason(figures: CardFiguresView | null, figuresFailed: boolean): string | null {
  if (!figures) return figuresFailed ? 'No pictures are recorded for this card.' : null;
  if (!figures.code) return figures.state === 'warming' ? null : 'This card has changed no files yet, so it has no pictures.';
  const files = figures.code.kinds.find(kind => kind.kind === 'interface')?.files ?? 0;
  return files === 0 ? 'This card changes no interface, so it has no pictures.'
    : `This card changes ${files === 1 ? '1 file' : `${files} files`} of the interface, but its delivery has no pictures.`;
}
