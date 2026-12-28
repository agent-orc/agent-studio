import { Injectable } from '@angular/core';
import { SPOKEN_RATE, speechEncoder, speechSamples } from '../models/voice-pcm';

/** Open microphone and loudspeaker of one conversation. */
export interface VoiceAudioLine {
  mute(muted: boolean): void;
  /** Plays a spoken part after the parts before it. */
  play(base64: string): void;
  /** Drops what was not played yet. */
  clear(): void;
  playing(): boolean;
  close(): void;
}

function refusal(error: unknown): string {
  const name = error instanceof DOMException ? error.name : '';
  if (name === 'NotAllowedError' || name === 'SecurityError') return 'The microphone is not allowed. Allow it for this page in the browser, then talk again.';
  if (name === 'NotFoundError') return 'No microphone was found.';
  return 'The microphone could not be opened.';
}

/** The browser's audio. Every failure is an `Error` with a message for the person. */
@Injectable()
export class VoiceAudio {
  /** Call it from a click: browsers start a sound output only for a gesture. */
  async open(speech: (base64: string) => void, lost: () => void): Promise<VoiceAudioLine> {
    if (!navigator.mediaDevices?.getUserMedia) throw new Error('The microphone needs an HTTPS address.');
    const context = new AudioContext();
    let microphone: MediaStream | null = null;
    try {
      microphone = await navigator.mediaDevices.getUserMedia({
        audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true },
      });
      await context.audioWorklet.addModule('voice/microphone-worklet.js');
      await context.resume();
      return this.line(context, microphone, speech, lost);
    } catch (error) {
      microphone?.getTracks().forEach(track => track.stop());
      void context.close();
      throw new Error(refusal(error), { cause: error });
    }
  }

  private line(context: AudioContext, microphone: MediaStream, speech: (base64: string) => void, lost: () => void): VoiceAudioLine {
    const encode = speechEncoder(context.sampleRate);
    const worklet = new AudioWorkletNode(context, 'microphone');
    worklet.port.onmessage = (event: MessageEvent<Float32Array>) => speech(encode(event.data));
    // The worklet writes no output; the connection only makes the browser run it.
    context.createMediaStreamSource(microphone).connect(worklet).connect(context.destination);
    const [track] = microphone.getAudioTracks();
    track.onended = lost;
    const queue = new Set<AudioBufferSourceNode>();
    let end = 0;
    return {
      // A muted track goes on as silence, which keeps the connection open.
      mute: muted => { track.enabled = !muted; },
      play: base64 => {
        const samples = speechSamples(base64);
        if (!samples.length) return;
        const buffer = context.createBuffer(1, samples.length, SPOKEN_RATE);
        buffer.copyToChannel(samples, 0);
        const part = context.createBufferSource();
        part.buffer = buffer;
        part.connect(context.destination);
        part.onended = () => queue.delete(part);
        end = Math.max(end, context.currentTime + 0.05);
        part.start(end);
        end += buffer.duration;
        queue.add(part);
      },
      clear: () => {
        for (const part of queue) part.stop();
        queue.clear();
        end = 0;
      },
      playing: () => queue.size > 0,
      close: () => {
        track.onended = null;
        worklet.port.onmessage = null;
        track.stop();
        void context.close();
      },
    };
  }
}
