import { describe, expect, it } from 'vitest';
import type { CardFiguresView } from '../../../../models/card-figures.model';
import { noPicturesReason, pickPicture, pictureLabel, pictureSwitches, sceneText, versionsOf, wishAfter } from './card-pictures.model';
import { picture, scene } from './card-pictures.fixtures';

const WISH = { stage: 'after', device: 'desktop', theme: 'light' } as const;
const full = scene('Board', ...['after', 'before'].flatMap(stage => ['1440', '390'].flatMap(width => ['light', 'dark'].map(theme => picture(`${stage}-${width}-${theme}`)))));

describe('the pictures of a card', () => {
  it('shows exactly the wished variant when it exists', () => {
    expect(pickPicture(full.pictures, { stage: 'before', device: 'phone', theme: 'dark' })!.url).toBe('/before-390-dark');
    expect(pickPicture([], WISH)).toBeNull();
  });

  it('prefers the state over the width and the width over the theme', () => {
    const pictures = [picture('after-390-dark'), picture('before-1440-light'), picture('after-1440-dark'), picture('after-390-light')];
    expect(pickPicture(pictures, WISH)!.url).toBe('/after-1440-dark');
    expect(pickPicture(pictures.slice(0, 2), WISH)!.url).toBe('/after-390-dark');
  });

  it('shows the latest attempt first and offers the earlier one', () => {
    const attempts = scene('Board', picture('after-1440-light', { attempt: 2 }), picture('1440-light', { attempt: 1 }), picture('after-390-light'));
    const shown = pickPicture(attempts.pictures, WISH)!;
    expect(shown.attempt).toBe(2);
    expect(versionsOf(attempts, shown).map(item => item.attempt)).toEqual([2, 1]);
  });

  it('disables the variants a scene does not have and names none that is unknown', () => {
    const only = scene('One', picture('board', { theme: null }));
    const states = pictureSwitches(only, only.pictures[0]).map(item => [item.name, item.value, item.options.filter(option => !option.disabled).map(option => option.label)]);
    expect(states).toEqual([['State', 'after', ['After']], ['Width', 'desktop', ['Desktop']], ['Theme', '', []]]);
  });

  it('lets a switch win over the other sides, which follow the best picture', () => {
    const partial = scene('Board', picture('after-1440-light'), picture('before-1440-dark'));
    expect(wishAfter(partial, WISH, 'stage', 'before')).toEqual({ stage: 'before', device: 'desktop', theme: 'dark' });
    expect(wishAfter(partial, WISH, 'theme', 'dark')).toEqual({ stage: 'before', device: 'desktop', theme: 'dark' });
    expect(wishAfter(partial, WISH, 'device', 'phone')).toBe(WISH);
  });

  it('describes a scene by its variants when the delivery does not', () => {
    expect(sceneText(full)).toBe('Before and after, at 1440 and 390 px, in light and dark.');
    expect(sceneText(scene('One', picture('board', { theme: null, viewWidth: null })))).toBe('After the change.');
    expect(sceneText({ ...full, description: 'The filter stands in the header.' })).toBe('The filter stands in the header.');
    expect(pictureLabel(full, picture('before-390-dark'))).toBe('Board, before, phone, dark');
  });

  it('says why there is no picture', () => {
    const figures = (kinds: { kind: string; files: number }[] | null, state?: 'warming') =>
      ({ state, code: kinds && { files: 1, added: 1, removed: 1, kinds } }) as unknown as CardFiguresView;
    expect(noPicturesReason(null, false)).toBeNull();
    expect(noPicturesReason(figures(null, 'warming'), false)).toBeNull();
    expect(noPicturesReason(null, true)).toBe('No pictures are recorded for this card.');
    expect(noPicturesReason(figures(null), false)).toBe('This card has changed no files yet, so it has no pictures.');
    expect(noPicturesReason(figures([{ kind: 'server', files: 2 }]), false)).toBe('This card changes no interface, so it has no pictures.');
    expect(noPicturesReason(figures([{ kind: 'interface', files: 1 }]), false))
      .toBe('This card changes 1 file of the interface, but its delivery has no pictures.');
  });
});
