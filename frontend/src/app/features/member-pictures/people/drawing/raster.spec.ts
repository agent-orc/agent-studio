import { ellipse } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { block, FULL_AREA } from './path';
import { rasterise } from './raster';

/** The red values of a picture that is black on white, from 0 for ink to 255 for paper. */
const redValues = (shapes: readonly PictureShape[], size: number) =>
  [...rasterise(shapes, size)].filter((_, i) => i % 3 === 0);
const inkShare = (shapes: readonly PictureShape[], size: number) =>
  redValues(shapes, size).reduce((sum, red) => sum + 1 - red / 255, 0) / size ** 2;

describe('rasterise', () => {
  it('fills whole and half covered pixels', () => {
    expect([...rasterise([fill(FULL_AREA, '#102030')], 1)]).toEqual([16, 32, 48]);
    expect(redValues([fill(block(0, 0, 150, 100), '#000000')], 2)).toEqual([0, 128, 255, 255]);
  });

  it('blends with the opacity of the shape', () => {
    expect(redValues([fill(FULL_AREA, '#000000', 0.2)], 1)).toEqual([204]);
  });

  it('covers the area of curves and lines', () => {
    expect(inkShare([fill(ellipse(100, 100, 80, 40), '#000000')], 50)).toBeCloseTo(
      (Math.PI * 80 * 40) / 200 ** 2,
      2,
    );
    const stroke = line('M50 100L150 100', '#000000', 20);
    expect(inkShare([stroke], 50)).toBeCloseTo((100 * 20 + Math.PI * 10 ** 2) / 200 ** 2, 2);
  });

  it('keeps an area filled where two parts of a path overlap', () => {
    const twice = fill(block(0, 0, 200, 200) + block(50, 50, 100, 100), '#000000');
    expect(inkShare([twice], 8)).toBe(1);
  });

  it('refuses path commands that it cannot read', () => {
    expect(() => rasterise([fill('M0 0A5 5 0 0 1 10 10', '#000000')], 4)).toThrow('not supported');
  });
});
