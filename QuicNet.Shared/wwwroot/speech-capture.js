/* AudioWorklet: entrega bloques de 100 ms y conserva el último fragmento al terminar. */
registerProcessor('speech-capture', class extends AudioWorkletProcessor {
  block = new Float32Array(Math.round(sampleRate / 10));
  filled = 0;
  finished = false;
  constructor() {
    super();
    this.port.onmessage = ({data}) => {
      if (data !== 'flush' || this.finished) return;
      this.finished = true;
      const tail = this.block.slice(0, this.filled);
      this.port.postMessage({type:'flushed', tail}, [tail.buffer]);
    };
  }
  process([input]) {
    if (this.finished) return false;
    const samples = input[0];
    if (!samples) return true;
    for (let from = 0; from < samples.length;) {
      const count = Math.min(samples.length - from, this.block.length - this.filled);
      this.block.set(samples.subarray(from, from + count), this.filled);
      this.filled += count; from += count;
      if (this.filled === this.block.length) { this.port.postMessage(this.block.slice()); this.filled = 0; }
    }
    return true;
  }
});
