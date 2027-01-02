import { layout } from './layout';
import { file } from './fixture';

describe('City layout', () => {
  it('keeps 6300 lots inside disjoint districts and proportional before gaps', () => {
    const files = Array.from({ length: 6300 }, (_, i) =>
      file({
        part: 'p' + (i % 4),
        feature: 'f' + (i % 151),
        lines: (i * 197) % 820,
        path: i + '.cs',
      }),
    );
    const result = layout(files);
    expect(result.lots.filter(Boolean)).toHaveLength(6300);
    for (const d of result.districts) {
      const scale = result.lots[d.indices[0]].area / Math.max(6, files[d.indices[0]].lines);
      for (const index of d.indices) {
        const f = result.lots[index];
        expect(Math.abs(f.area / Math.max(6, files[index].lines) / scale - 1)).toBeLessThan(0.01);
        expect(
          Math.min(
            f.x - f.w / 2 - d.x,
            f.z - f.d / 2 - d.z,
            d.x + d.w - f.x - f.w / 2,
            d.z + d.d - f.z - f.d / 2,
          ),
        ).toBeGreaterThanOrEqual(0);
      }
    }
    const sorted = [...result.lots].sort((a, b) => a.x - a.w / 2 - (b.x - b.w / 2));
    let overlaps = 0;
    sorted.forEach((a, i) => {
      for (let j = i + 1; j < sorted.length; j++) {
        const b = sorted[j];
        if (b.x - b.w / 2 >= a.x + a.w / 2) break;
        if (Math.abs(b.z - a.z) < (a.d + b.d) / 2) overlaps++;
      }
    });
    expect(overlaps).toBe(0);
  });
});
