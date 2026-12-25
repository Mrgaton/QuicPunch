// Continuous 48 kHz PCM playout of one or more interleaved channels. Packet boundaries never restart the
// waveform; a short jitter buffer absorbs network/main-thread scheduling bursts.
export class ScreenAudioBuffer {
  constructor(outputSampleRate = 48000, bufferMs = 80, channels = 1) {
    this.channels = channels;
    this.step = 48000 / outputSampleRate;
    this.fadeFrames = Math.max(1, Math.round(outputSampleRate * .005));
    this.read = 0; this.write = 0; this.playing = false;
    this.last = new Float32Array(channels); this.tail = new Float32Array(channels); this.tailRemaining = 0;
    this.transitionFrom = new Float32Array(channels); this.transitionRemaining = 0; this.drift = 0;
    this.configure(bufferMs);
  }

  configure(bufferMs) {
    const target = Math.round(Math.min(5000, Math.max(40, bufferMs)) * 48);
    if (!Number.isFinite(target) || target === this.targetFrames) return;
    this.targetFrames = target;
    this.syncFrames = target;
    this.maximumFrames = target + 7680;
    this.capacity = this.maximumFrames * 2;
    this.samples = new Float32Array(this.capacity * this.channels);
    this.reset();
  }

  get bufferedFrames() { return Math.max(0, this.write - this.read); }

  push(samples) {
    // Even an oversized packet cannot overwrite audio that is still in use.
    const frames = Math.floor(samples.length / this.channels), offset = Math.max(0, frames - this.maximumFrames);
    for (let i = offset; i < frames; i++) {
      const to = this.write++ % this.capacity * this.channels;
      for (let c = 0; c < this.channels; c++) this.samples[to + c] = samples[i * this.channels + c];
    }
    if (offset > 0 || this.bufferedFrames > this.maximumFrames) {
      this.read = this.write - this.targetFrames;
      this.transitionFrom.set(this.last); this.transitionRemaining = this.fadeFrames;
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
    this.tail.set(this.last); this.tailRemaining = this.fadeFrames;
    this.transitionRemaining = 0;
  }

  // One output per channel.
  render(...outputs) {
    if (!this.playing && this.bufferedFrames >= this.targetFrames) {
      this.playing = true;
      this.transitionFrom.set(this.last); this.transitionRemaining = this.fadeFrames;
      this.tailRemaining = 0;
    }
    // Correct small clock differences gradually, rather than dropping/overlapping
    // whole packets. Keep the correction below 0.2% so pitch stays stable.
    const correction = Math.max(-.002, Math.min(.002, (this.bufferedFrames - this.syncFrames) / 48000 * .02));
    this.drift += (correction - this.drift) * .005;
    const step = this.step * (1 + this.drift);
    const {channels, capacity, samples, last} = this;
    for (let i = 0; i < outputs[0].length; i++) {
      if (this.playing && this.bufferedFrames < Math.max(2, step)) {
        this.playing = false; this.read = this.write;
        this.tail.set(last); this.tailRemaining = this.fadeFrames;
      }
      if (this.playing) {
        const index = Math.floor(this.read), fraction = this.read - index;
        const from = index % capacity * channels, to = (index + 1) % capacity * channels;
        const mix = this.transitionRemaining > 0 ? 1 - this.transitionRemaining-- / this.fadeFrames : 1;
        for (let c = 0; c < channels; c++) {
          const value = samples[from + c] + (samples[to + c] - samples[from + c]) * fraction;
          last[c] = mix < 1 ? this.transitionFrom[c] * (1 - mix) + value * mix : value;
        }
        this.read += step;
      } else {
        const level = this.tailRemaining > 0 ? --this.tailRemaining / this.fadeFrames : 0;
        for (let c = 0; c < channels; c++) last[c] = this.tail[c] * level;
      }
      for (let c = 0; c < outputs.length; c++) outputs[c][i] = last[Math.min(c, channels - 1)];
    }
  }
}
