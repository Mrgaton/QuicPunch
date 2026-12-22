// Continuous 48 kHz mono PCM playout. Packet boundaries never restart the
// waveform; a short jitter buffer absorbs network/main-thread scheduling bursts.
export class ScreenAudioBuffer {
  constructor(outputSampleRate = 48000, bufferMs = 80) {
    this.step = 48000 / outputSampleRate;
    this.fadeFrames = Math.max(1, Math.round(outputSampleRate * .005));
    this.read = 0; this.write = 0; this.playing = false;
    this.last = 0; this.tail = 0; this.tailRemaining = 0;
    this.transitionFrom = 0; this.transitionRemaining = 0; this.drift = 0;
    this.configure(bufferMs);
  }

  configure(bufferMs) {
    const target = Math.round(Math.min(5000, Math.max(40, bufferMs)) * 48);
    if (!Number.isFinite(target) || target === this.targetFrames) return;
    this.targetFrames = target;
    this.syncFrames = target;
    this.maximumFrames = target + 7680;
    this.samples = new Float32Array(this.maximumFrames * 2);
    this.reset();
  }

  get bufferedFrames() { return Math.max(0, this.write - this.read); }

  push(samples) {
    // Even an oversized packet cannot overwrite audio that is still in use.
    const offset = Math.max(0, samples.length - this.maximumFrames);
    for (let i = offset; i < samples.length; i++) this.samples[this.write++ % this.samples.length] = samples[i];
    if (offset > 0 || this.bufferedFrames > this.maximumFrames) {
      this.read = this.write - this.targetFrames;
      this.transitionFrom = this.last; this.transitionRemaining = this.fadeFrames;
    }
  }

  // Follow the receiver's measured video delay in film mode. Filter jitter
  // and bound corrections to avoid audible jumps on a single late packet.
  sync(delayMs) {
    if (this.targetFrames !== 240000 || !Number.isFinite(delayMs)) return;
    const goal = Math.max(4800,Math.min(5100,delayMs)) * 48;
    this.syncFrames += (goal - this.syncFrames) * .25;
  }

  reset() {
    this.syncFrames = this.targetFrames;
    this.read = this.write = 0; this.playing = false; this.drift = 0;
    this.tail = this.last; this.tailRemaining = this.fadeFrames;
    this.transitionRemaining = 0;
  }

  render(output) {
    if (!this.playing && this.bufferedFrames >= this.targetFrames) {
      this.playing = true;
      this.transitionFrom = this.last; this.transitionRemaining = this.fadeFrames;
      this.tailRemaining = 0;
    }
    // Correct small clock differences gradually, rather than dropping/overlapping
    // whole packets. Keep the correction below 0.2% so pitch stays stable.
    const correction = Math.max(-.002, Math.min(.002, (this.bufferedFrames - this.syncFrames) / 48000 * .02));
    this.drift += (correction - this.drift) * .005;
    const step = this.step * (1 + this.drift);
    for (let i = 0; i < output.length; i++) {
      let value = 0;
      if (this.playing && this.bufferedFrames < Math.max(2, step)) {
        this.playing = false; this.read = this.write;
        this.tail = this.last; this.tailRemaining = this.fadeFrames;
      }
      if (this.playing) {
        const index = Math.floor(this.read), fraction = this.read - index;
        const first = this.samples[index % this.samples.length];
        value = first + (this.samples[(index + 1) % this.samples.length] - first) * fraction;
        this.read += step;
        if (this.transitionRemaining > 0) {
          const mix = 1 - this.transitionRemaining-- / this.fadeFrames;
          value = this.transitionFrom * (1 - mix) + value * mix;
        }
      } else if (this.tailRemaining > 0) value = this.tail * --this.tailRemaining / this.fadeFrames;
      output[i] = this.last = value;
    }
  }
}
