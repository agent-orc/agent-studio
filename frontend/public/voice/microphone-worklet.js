// Collects the microphone's samples and hands them to the page in small blocks.
// A file of its own, because the shell's CSP allows no inline or blob script.
class MicrophoneWorklet extends AudioWorkletProcessor {
  constructor() {
    super();
    this.block = new Float32Array(1024);
    this.length = 0;
  }

  process([input]) {
    const samples = input && input[0];
    if (!samples) return true;
    for (const sample of samples) {
      this.block[this.length++] = sample;
      if (this.length === this.block.length) {
        this.port.postMessage(this.block.slice());
        this.length = 0;
      }
    }
    return true;
  }
}

registerProcessor('microphone', MicrophoneWorklet);
