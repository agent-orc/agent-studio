/** Rate of the speech Google hears. */
const HEARD_RATE = 16_000;
/** Rate of the speech Google answers with. */
export const SPOKEN_RATE = 24_000;

/**
 * Turns microphone samples of one stream into the 16-bit PCM Google hears. Each sample sent is the mean of the
 * samples it stands for, and what is left of a block goes into the next one, so no block edge clicks.
 */
export function speechEncoder(rate: number): (samples: Float32Array) => string {
  const ratio = rate / HEARD_RATE;
  let rest = new Float32Array(0);
  let offset = 0;
  return samples => {
    const input = new Float32Array(rest.length + samples.length);
    input.set(rest);
    input.set(samples, rest.length);
    const pcm = new Int16Array(Math.max(0, Math.floor((input.length - offset) / ratio)));
    for (let index = 0; index < pcm.length; index++) {
      const start = offset + index * ratio;
      const first = Math.floor(start);
      const end = Math.max(first + 1, Math.floor(start + ratio));
      let sum = 0;
      for (let at = first; at < end; at++) sum += input[at];
      const level = Math.max(-1, Math.min(1, sum / (end - first)));
      pcm[index] = Math.round(level * (level < 0 ? 0x8000 : 0x7fff));
    }
    const used = offset + pcm.length * ratio;
    rest = input.slice(Math.floor(used));
    offset = used - Math.floor(used);
    return btoa(String.fromCharCode(...new Uint8Array(pcm.buffer)));
  };
}

/** The samples of a spoken part. */
export function speechSamples(base64: string): Float32Array<ArrayBuffer> {
  const bytes = Uint8Array.from(atob(base64), character => character.charCodeAt(0));
  const view = new DataView(bytes.buffer);
  return Float32Array.from({ length: bytes.length >> 1 }, (_, index) => view.getInt16(index * 2, true) / 0x8000);
}
