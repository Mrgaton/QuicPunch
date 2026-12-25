/* Reconocimiento de voz en segundo plano. Recibe audio mono a 16 kHz y devuelve texto; nada sale del equipo.
   Usa la GPU con WebGPU y, si no hay o falla, el procesador. Lo controla speech.js.
   Parakeet no permite elegir idioma: lo detecta solo. Para que no se equivoque en frases cortas, cada frase se
   lee detrás de un poco de voz anterior (el contexto) y se descarta el texto de ese contexto; además, con un
   idioma elegido no se escriben letras que ese idioma no usa. */
import {melSpectrogram} from '/speech-mel.js';
import * as ort from '/vendor/onnx/ort.webgpu.min.mjs';

const ASSETS = '/api/speech/assets/', RATE = 16000, BLANK = 8192, DURATIONS = 5, LONGEST = 30 * RATE;
// Cada instante del modelo son 80 ms de audio.
const FRAME = 1280, CONTEXT = 2 * RATE, GAP = .3 * RATE, SHORTEST = RATE / 2;
const {Tensor} = ort;
ort.env.logLevel = 'error';
ort.env.webgpu.powerPreference = 'high-performance';
ort.env.wasm.wasmPaths = {mjs:'/vendor/onnx/ort-wasm-simd-threaded.asyncify.mjs', wasm:ASSETS + 'runtime.wasm'};
ort.env.wasm.numThreads = self.crossOriginIsolated ? Math.max(1, Math.min(8, Math.floor((navigator.hardwareConcurrency || 2) / 2))) : 1;

let encoder, decoder, vocabulary, engine = '', problem = '';
const banned = new Map();

const ALPHABETS = {es:'a-záéíóúüñç', en:'a-z', fr:'a-zàâæçéèêëîïôœùûüÿ', de:'a-zäöüß', it:'a-zàèéìíòóù', pt:'a-záâãàçéêíóôõúü'};
function allowedLetters(language) {
  if (ALPHABETS[language]) return new RegExp(`[${ALPHABETS[language]}]`, 'iu');
  if (['ru', 'uk', 'bg'].includes(language)) return /[\p{Script=Cyrillic}\p{Script=Latin}]/u;
  return language === 'el' ? /[\p{Script=Greek}\p{Script=Latin}]/u : /\p{Script=Latin}/u;
}
/** Fragmentos del vocabulario que el idioma elegido no puede escribir. */
function foreign(language) {
  if (!language || language === 'auto') return [];
  if (!banned.has(language)) {
    const allowed = allowedLetters(language);
    banned.set(language, vocabulary.flatMap((piece, id) =>
      id < BLANK && [...piece.replace(/<[^<>]*>/g, '')].some(letter => /\p{L}/u.test(letter) && !allowed.test(letter)) ? [id] : []));
  }
  return banned.get(language);
}

async function gpuProblem() {
  if (!navigator.gpu) return 'Este navegador no ofrece WebGPU.';
  try {
    const adapter = await navigator.gpu.requestAdapter({powerPreference:'high-performance'}) ?? await navigator.gpu.requestAdapter();
    return adapter ? '' : 'No hay ninguna tarjeta gráfica compatible con WebGPU.';
  } catch (error) { return error?.message || String(error); }
}
async function loadEncoder(provider) {
  encoder = await ort.InferenceSession.create(ASSETS + 'encoder.onnx', {executionProviders:[provider], graphOptimizationLevel:'all'});
  engine = provider;
}
async function load(preferred) {
  const response = await fetch(ASSETS + 'vocab.txt');
  if (!response.ok) throw new Error('El reconocimiento de voz no está descargado.');
  vocabulary = (await response.text()).split('\n').map(line => line.slice(0, line.lastIndexOf(' ')));
  problem = preferred === 'cpu' ? '' : await gpuProblem();
  if (preferred !== 'cpu' && !problem) {
    try { await loadEncoder('webgpu'); await encode(new Float32Array(RATE)); }
    catch (error) {
      console.warn('El reconocimiento de voz no puede usar la GPU:', error);
      problem = error?.message || String(error);
      await toProcessor();
    }
  } else await loadEncoder('wasm');
  decoder = await ort.InferenceSession.create(ASSETS + 'decoder.onnx', {executionProviders:['wasm']});
}
async function toProcessor() {
  const old = encoder;
  encoder = null; engine = '';
  try { await old?.release(); } catch { /* A lost GPU device cannot be released. */ }
  await loadEncoder('wasm');
}

async function encode(pcm) {
  const mel = melSpectrogram(pcm);
  const result = await encoder.run({
    audio_signal:new Tensor('float32', mel.data, [1, 128, mel.frames]),
    length:new Tensor('int64', BigInt64Array.of(BigInt(mel.frames)), [1])
  });
  const {outputs} = result, data = await outputs.getData();
  // Some phone GPUs return garbage instead of failing.
  for (let at = 0; at < data.length; at += 997) if (!Number.isFinite(data[at])) throw new Error('La GPU devolvió un resultado no válido.');
  const encoded = {data, size:outputs.dims[1], stride:outputs.dims[2], frames:Number(result.encoded_lengths.data[0])};
  outputs.dispose();
  return encoded;
}

const strongest = (values, start, end) => { let best = start; for (let at = start + 1; at < end; at++) if (values[at] > values[best]) best = at; return best - start; };

/** Decodificación voraz TDT: cada paso da un fragmento de palabra (o nada) y cuántos instantes avanzar. */
async function decode({data, size, stride, frames}, language) {
  const zeros = () => new Tensor('float32', new Float32Array(2 * 640), [2, 1, 640]);
  const excluded = foreign(language), words = [];
  let first = zeros(), second = zeros(), last = BLANK, at = 0, emitted = 0;
  const frame = new Float32Array(size);
  while (at < frames) {
    for (let index = 0; index < size; index++) frame[index] = data[index * stride + at];
    const step = await decoder.run({
      encoder_outputs:new Tensor('float32', frame, [1, size, 1]), targets:new Tensor('int32', Int32Array.of(last), [1, 1]),
      target_length:new Tensor('int32', Int32Array.of(1), [1]), input_states_1:first, input_states_2:second
    });
    const logits = step.outputs.data;
    for (const id of excluded) logits[id] = -Infinity;
    const token = strongest(logits, 0, BLANK + 1), advance = strongest(logits, BLANK + 1, BLANK + 1 + DURATIONS);
    if (token === BLANK) { at += Math.max(1, advance); emitted = 0; continue; }
    words.push({piece:vocabulary[token], at});
    last = token; first = step.output_states_1; second = step.output_states_2;
    if (advance > 0) { at += advance; emitted = 0; }
    else if (++emitted >= 10) { at++; emitted = 0; }
  }
  return words;
}
const join = words => words.map(word => word.piece).join('').replaceAll('▁', ' ').replace(/<[^<>]*>/g, '').replace(/\s+/g, ' ').trim();

/** Divide los audios largos por el punto más silencioso de los últimos diez segundos de cada tramo. */
function* segments(pcm) {
  const block = RATE / 10;
  let start = 0;
  while (pcm.length - start > LONGEST) {
    let cut = start + LONGEST, quietest = Infinity;
    for (let from = start + LONGEST - 10 * RATE; from < start + LONGEST; from += block) {
      let energy = 0;
      for (let at = from; at < from + 3 * block && at < pcm.length; at++) energy += pcm[at] ** 2;
      if (energy < quietest) { quietest = energy; cut = from + block; }
    }
    yield pcm.subarray(start, cut);
    start = cut;
  }
  yield pcm.subarray(start);
}

/** Codifica y decodifica; si la GPU falla a mitad, sigue en el procesador. */
async function recognize(audio, language) {
  let encoded;
  try { encoded = await encode(audio); }
  catch (error) {
    if (engine !== 'webgpu') throw error;
    console.warn('El reconocimiento de voz pasa al procesador:', error);
    problem = error?.message || String(error);
    await toProcessor();
    postMessage({type:'engine', engine, problem});
    encoded = await encode(audio);
  }
  return decode(encoded, language);
}

/** Texto de `segment`, oído a continuación de `previous`. */
async function read(segment, previous, language) {
  if (previous?.length >= SHORTEST) {
    const before = previous.subarray(Math.max(0, previous.length - CONTEXT));
    const audio = new Float32Array(before.length + GAP + segment.length);
    audio.set(before); audio.set(segment, before.length + GAP);
    const from = Math.floor((before.length + RATE / 20) / FRAME);
    const text = join((await recognize(audio, language)).filter(word => word.at >= from)).replace(/^[\s.,;:!?]+/, '');
    // A veces un sonido muy corto se pierde detrás del contexto: entonces se lee solo.
    if (text) return text;
  }
  let audio = segment;
  if (audio.length < SHORTEST) { audio = new Float32Array(SHORTEST); audio.set(segment); }
  return join(await recognize(audio, language));
}

async function transcribe({id, pcm, context, language}) {
  const parts = [];
  let done = 0, previous = context;
  for (const segment of segments(pcm)) {
    const text = await read(segment, previous, language);
    if (text) { parts.push(text); previous = segment; }
    done += segment.length;
    postMessage({type:'part', id, text:parts.join(' '), progress:done / pcm.length});
  }
  return parts.join(' ');
}

let queue = Promise.resolve();
onmessage = ({data}) => {
  queue = queue.then(async () => {
    try {
      if (data.type === 'load') { await load(data.engine); postMessage({type:'ready', engine, problem}); }
      else if (data.type === 'transcribe') postMessage({type:'result', id:data.id, text:await transcribe(data)});
    } catch (error) { postMessage({type:'error', id:data.id, message:error?.message || String(error)}); }
  });
};
