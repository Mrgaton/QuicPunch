/* Espectrograma mel que espera Parakeet: 128 bandas, ventana de 25 ms y paso de 10 ms a 16 kHz. */
const SIZE = 512, HOP = 160, BANDS = 128, BINS = SIZE / 2 + 1;
const hz = mel => mel < 15 ? mel * 200 / 3 : 1000 * Math.exp((mel - 15) * Math.log(6.4) / 27);
const filters = (() => {
  const top = 15 + 27 * Math.log(8) / Math.log(6.4);
  const edges = Array.from({length: BANDS + 2}, (_, i) => hz(top * i / (BANDS + 1)));
  return Array.from({length: BANDS}, (_, band) => {
    const [low, centre, high] = edges.slice(band, band + 3), weights = [];
    for (let bin = 0; bin < BINS; bin++) {
      const f = bin * 16000 / SIZE, w = Math.min((f - low) / (centre - low), (high - f) / (high - centre));
      if (w > 0) weights.push([bin, w * 2 / (high - low)]);
    }
    return weights;
  });
})();
const windowed = Float64Array.from({length: SIZE}, (_, i) => i < 56 || i >= 456 ? 0 : 0.5 - 0.5 * Math.cos(2 * Math.PI * (i - 56) / 399));
const cos = Float64Array.from({length: SIZE / 2}, (_, i) => Math.cos(2 * Math.PI * i / SIZE));
const sin = Float64Array.from({length: SIZE / 2}, (_, i) => -Math.sin(2 * Math.PI * i / SIZE));
const reversed = Uint16Array.from({length: SIZE}, (_, i) => { let r = 0; for (let b = 0; b < 9; b++) r |= (i >> b & 1) << (8 - b); return r; });
function fft(re, im) {
  for (let i = 0; i < SIZE; i++) { const j = reversed[i]; if (j > i) { [re[i], re[j]] = [re[j], re[i]]; [im[i], im[j]] = [im[j], im[i]]; } }
  for (let size = 2; size <= SIZE; size *= 2) {
    const half = size / 2, step = SIZE / size;
    for (let start = 0; start < SIZE; start += size) for (let k = 0; k < half; k++) {
      const a = start + k, b = a + half, c = cos[k * step], s = sin[k * step];
      const x = re[b] * c - im[b] * s, y = re[b] * s + im[b] * c;
      re[b] = re[a] - x; im[b] = im[a] - y; re[a] += x; im[a] += y;
    }
  }
}
export function melSpectrogram(pcm) {
  const frames = Math.floor(pcm.length / HOP), out = new Float32Array(BANDS * frames);
  const re = new Float64Array(SIZE), im = new Float64Array(SIZE), power = new Float64Array(BINS);
  for (let t = 0; t < frames; t++) {
    for (let i = 0; i < SIZE; i++) {
      const at = t * HOP + i - SIZE / 2;
      re[i] = at < 0 || at >= pcm.length ? 0 : (pcm[at] - (at ? 0.97 * pcm[at - 1] : 0)) * windowed[i];
    }
    im.fill(0); fft(re, im);
    for (let i = 0; i < BINS; i++) power[i] = re[i] * re[i] + im[i] * im[i];
    for (let band = 0; band < BANDS; band++) { let sum = 0; for (const [bin, w] of filters[band]) sum += power[bin] * w; out[band * frames + t] = Math.log(sum + 2 ** -24); }
  }
  for (let band = 0; band < BANDS; band++) {
    const row = out.subarray(band * frames, (band + 1) * frames);
    let mean = 0, spread = 0; for (const v of row) mean += v; mean /= frames;
    for (const v of row) spread += (v - mean) ** 2; spread = Math.sqrt(spread / Math.max(1, frames - 1)) + 1e-5;
    for (let i = 0; i < frames; i++) row[i] = (row[i] - mean) / spread;
  }
  return {data: out, frames};
}
