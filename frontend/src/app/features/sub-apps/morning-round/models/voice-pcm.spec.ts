import { describe, expect, it } from 'vitest';
import { speechEncoder, speechSamples } from './voice-pcm';

describe('voice PCM', () => {
  it('reduces 48 kHz to 16 kHz by the mean of three samples', () => {
    const encode = speechEncoder(48_000);
    const samples = speechSamples(encode(Float32Array.from([0.3, 0.6, 0.9, -0.5, -0.5, -0.5])));
    expect(samples).toHaveLength(2);
    expect(samples[0]).toBeCloseTo(0.6, 3);
    expect(samples[1]).toBeCloseTo(-0.5, 3);
  });

  it('loses no sample between blocks at a rate that does not divide', () => {
    const encode = speechEncoder(44_100);
    let sent = 0;
    for (let block = 0; block < 441; block++) sent += speechSamples(encode(new Float32Array(100).fill(0.25))).length;
    // One second at 44.1 kHz is one second at 16 kHz; the last sample may still wait for its neighbours.
    expect(sent).toBeGreaterThanOrEqual(15_999);
    expect(sent).toBeLessThanOrEqual(16_000);
  });

  it('keeps a loud sample inside 16 bits', () => {
    const [high, low] = speechSamples(speechEncoder(16_000)(Float32Array.from([2, -2])));
    expect(high).toBeCloseTo(1, 3);
    expect(low).toBe(-1);
  });
});
