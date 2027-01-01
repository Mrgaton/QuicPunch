/* Animations for engines without ImageDecoder (WebKitGTK): GIF and animated WebP are composed here,
   and an AVIF sequence is relabelled as a movie so that <video> decodes it. */
const ascii = (bytes, at, length = 4) => String.fromCharCode(...bytes.subarray(at, at + length));
const u16 = (bytes, at) => bytes[at] | bytes[at + 1] << 8;
const u24 = (bytes, at) => bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16;
const u32 = (bytes, at) => (u24(bytes, at) | bytes[at + 3] << 24) >>> 0;
const damaged = () => new Error('El archivo animado está dañado o incompleto.');

/* ---- AVIF sequence ---- */
export function isAvifSequence(bytes) {
  if (bytes.length < 16 || ascii(bytes, 4) !== 'ftyp') return false;
  const length = Math.min(bytes.length, new DataView(bytes.buffer, bytes.byteOffset).getUint32(0));
  for (let at = 8; at + 4 <= length; at += 4) if (at !== 12 && ascii(bytes, at) === 'avis') return true;
  return false;
}
/** Changes, in place, the brand and the picture track handler and hides the still poster, which some demuxers
    would play instead of the track. Transparency (a second track) is not kept. */
export function avifAsMovie(bytes) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  for (let at = 0, size; at + 8 <= bytes.length; at += size) {
    size = view.getUint32(at);
    if (size === 1 && at + 16 <= bytes.length) size = Number(view.getBigUint64(at + 8));
    if (size === 0) size = bytes.length - at;
    if (size < 8 || at + size > bytes.length) break;
    if (ascii(bytes, at + 4) === 'meta') bytes.set([102, 114, 101, 101], at + 4); // free
    if (ascii(bytes, at + 4) !== 'moov') continue;
    for (let inner = at + 8; inner + 20 <= at + size; inner++) {
      if (ascii(bytes, inner) !== 'hdlr' || ascii(bytes, inner + 12) !== 'pict') continue;
      bytes.set([118, 105, 100, 101], inner + 12); // vide
      bytes.set([105, 115, 111, 109], 8); // isom
      return new Blob([bytes], { type: 'video/mp4' });
    }
  }
  throw damaged();
}

/* ---- GIF ---- */
function lzw(minimum, data, count) {
  if (minimum < 2 || minimum > 11) throw damaged();
  const clear = 1 << minimum, end = clear + 1, output = new Uint8Array(count);
  const prefix = new Uint16Array(4096), suffix = new Uint8Array(4096), stack = new Uint8Array(4097);
  for (let code = 0; code < clear; code++) suffix[code] = code;
  let width = minimum + 1, next = end + 1, previous = -1, first = 0, bits = 0, held = 0, at = 0, written = 0;
  while (written < count) {
    while (held < width) { if (at >= data.length) return output; bits |= data[at++] << held; held += 8; }
    let code = bits & (1 << width) - 1; bits >>= width; held -= width;
    if (code === clear) { width = minimum + 1; next = end + 1; previous = -1; continue; }
    if (code === end) break;
    const read = code; let depth = 0;
    if (code > next || (previous < 0 && code >= clear)) throw damaged();
    if (code === next && previous >= 0) { stack[depth++] = first; code = previous; }
    while (code >= clear) { stack[depth++] = suffix[code]; code = prefix[code]; }
    first = code; stack[depth++] = first;
    while (depth && written < count) output[written++] = stack[--depth];
    if (previous >= 0 && next < 4096) { prefix[next] = previous; suffix[next] = first; next++; if (next === 1 << width && width < 12) width++; }
    previous = read;
  }
  return output;
}
export function parseGif(bytes) {
  if (bytes.length < 13 || !/^GIF8[79]a$/.test(ascii(bytes, 0, 6))) throw damaged();
  let at = 13, control = {};
  const take = length => { if (at + length > bytes.length) throw damaged(); const part = bytes.subarray(at, at + length); at += length; return part; };
  const blocks = () => {
    const parts = [];
    for (let size = take(1)[0]; size; size = take(1)[0]) parts.push(take(size));
    const joined = new Uint8Array(parts.reduce((total, part) => total + part.length, 0));
    let offset = 0; for (const part of parts) { joined.set(part, offset); offset += part.length; }
    return joined;
  };
  const table = packed => packed & 0x80 ? take(3 * (2 << (packed & 7))) : null;
  const width = u16(bytes, 6), height = u16(bytes, 8), global = table(bytes[10]), frames = [];
  while (at < bytes.length) {
    const marker = take(1)[0];
    if (marker === 0x3b) break;
    if (marker === 0x21) {
      const label = take(1)[0], data = blocks();
      if (label === 0xf9 && data.length >= 4) control = { disposal: data[0] >> 2 & 7, transparent: data[0] & 1 ? data[3] : -1, delay: u16(data, 1) };
      continue;
    }
    if (marker !== 0x2c) throw damaged();
    const head = take(9), packed = head[8], palette = table(packed) || global, minimum = take(1)[0];
    if (!palette) throw damaged();
    frames.push({ x: u16(head, 0), y: u16(head, 2), width: u16(head, 4), height: u16(head, 6), interlaced: !!(packed & 0x40),
      palette, minimum, data: blocks(), disposal: control.disposal || 0, transparent: control.transparent ?? -1,
      // Same rule as the browsers: delays of 0 or 10 ms play at 100 ms.
      duration: control.delay > 1 ? control.delay / 100 : 0.1 });
    control = {};
    if (frames.length > 600) break;
  }
  return { width, height, frames };
}
/** RGBA pixels of one GIF frame, in display order. */
export function gifPixels(frame) {
  const { width, height, palette, transparent } = frame;
  const indexes = lzw(frame.minimum, frame.data, width * height), pixels = new Uint8ClampedArray(width * height * 4);
  const rows = [];
  if (frame.interlaced) for (const [start, step] of [[0, 8], [4, 8], [2, 4], [1, 2]]) for (let y = start; y < height; y += step) rows.push(y);
  for (let line = 0; line < height; line++) {
    const y = frame.interlaced ? rows[line] : line;
    for (let x = 0; x < width; x++) {
      const index = indexes[line * width + x];
      if (index === transparent || index * 3 + 2 >= palette.length) continue;
      const out = (y * width + x) * 4;
      pixels[out] = palette[index * 3]; pixels[out + 1] = palette[index * 3 + 1]; pixels[out + 2] = palette[index * 3 + 2]; pixels[out + 3] = 255;
    }
  }
  return pixels;
}

/* ---- Animated WebP ---- */
function chunk(name, data) {
  const out = new Uint8Array(8 + data.length + (data.length & 1));
  out.set([...name].map(letter => letter.charCodeAt(0))); new DataView(out.buffer).setUint32(4, data.length, true); out.set(data, 8);
  return out;
}
function* chunks(bytes, at) {
  while (at + 8 <= bytes.length) {
    const size = u32(bytes, at + 4);
    if (at + 8 + size > bytes.length) throw damaged();
    yield [ascii(bytes, at), bytes.subarray(at + 8, at + 8 + size)];
    at += 8 + size + (size & 1);
  }
}
/** Each animation frame rebuilt as a still WebP that createImageBitmap can read. */
export function parseWebp(bytes) {
  if (bytes.length < 30 || ascii(bytes, 0) !== 'RIFF' || ascii(bytes, 8) !== 'WEBP') throw damaged();
  let width = 0, height = 0; const frames = [];
  for (const [name, data] of chunks(bytes, 12)) {
    if (name === 'VP8X' && data.length >= 10) { width = u24(data, 4) + 1; height = u24(data, 7) + 1; }
    if (name !== 'ANMF' || data.length < 16) continue;
    const w = u24(data, 6) + 1, h = u24(data, 9) + 1, parts = [...chunks(data, 16)];
    const alpha = parts.find(part => part[0] === 'ALPH'), image = parts.find(part => part[0] === 'VP8 ' || part[0] === 'VP8L');
    if (!image) throw damaged();
    const body = [];
    if (alpha) body.push(chunk('VP8X', new Uint8Array([16, 0, 0, 0, w - 1 & 255, w - 1 >> 8 & 255, w - 1 >> 16, h - 1 & 255, h - 1 >> 8 & 255, h - 1 >> 16])), chunk('ALPH', alpha[1]));
    body.push(chunk(image[0], image[1]));
    const size = new Uint8Array(4); new DataView(size.buffer).setUint32(0, 4 + body.reduce((total, part) => total + part.length, 0), true);
    frames.push({ x: u24(data, 0) * 2, y: u24(data, 3) * 2, width: w, height: h, disposal: data[15] & 1 ? 2 : 0, replace: !!(data[15] & 2),
      duration: u24(data, 12) > 10 ? u24(data, 12) / 1000 : 0.1, file: new Blob([ascii(bytes, 0), size, 'WEBP', ...body], { type: 'image/webp' }) });
    if (frames.length > 600) break;
  }
  return { width, height, frames };
}

/* ---- Composition ---- */
const surface = (width, height) => Object.assign(document.createElement('canvas'), { width, height });
/** Draws frames in order over one canvas, starting again when an earlier frame is requested. */
export function composer({ width, height, frames }) {
  const canvas = surface(width, height), context = canvas.getContext('2d');
  let shown = -1, saved = null;
  async function draw(index) {
    const frame = frames[index], before = frames[index - 1];
    if (before?.disposal === 2) context.clearRect(before.x, before.y, before.width, before.height);
    else if (before?.disposal === 3 && saved) context.putImageData(saved, 0, 0);
    saved = frame.disposal === 3 ? context.getImageData(0, 0, width, height) : null;
    if (frame.file) {
      const bitmap = await createImageBitmap(frame.file);
      if (frame.replace) context.clearRect(frame.x, frame.y, frame.width, frame.height);
      context.drawImage(bitmap, frame.x, frame.y); bitmap.close();
    } else {
      const part = surface(frame.width, frame.height);
      part.getContext('2d').putImageData(new ImageData(gifPixels(frame), frame.width, frame.height), 0, 0);
      context.drawImage(part, frame.x, frame.y);
    }
  }
  return {
    async render(index) {
      if (index < shown) { context.clearRect(0, 0, width, height); shown = -1; saved = null; }
      while (shown < index) { await draw(shown + 1); shown++; }
      return canvas;
    }
  };
}
