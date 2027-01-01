/* Dictado en campos de texto: el micrófono se convierte en texto editable, sin guardar ni enviar el audio.
   Cada pausa vuelve a leer la frase en curso; al cabo de una pausa larga (o de 22 s) esa frase queda fija.
   El silencio no se recorta: sin él, el modelo reconoce bastante peor las frases cortas. */
globalThis.createSpeechDictation = function ({input, button, area, status, meter, done, cancel, target, beforeCapture}) {
  const RATE = 16000, PAUSE = 6, LONGEST = 220, KEPT_SILENCE = 6;
  let session = null, starting = false, finishing = null, generation = 0;

  function bar(message, {busy = false, level = true} = {}) {
    area.hidden = false;
    status.textContent = message;
    meter.hidden = !level;
    done.disabled = cancel.disabled = busy;
  }
  function hide() {
    area.hidden = true;
    button.classList.remove('is-active');
    button.setAttribute('aria-pressed', 'false');
  }

  /** Escribe la parte fija y la provisional en el punto donde estaba el cursor. */
  function write(current) {
    let said = [current.fixed, current.draft].filter(Boolean).join(' ');
    const space = current.before && !/\s$/.test(current.before) ? ' ' : '';
    const after = current.after && !/^[\s.,;:!?)]/.test(current.after) ? ' ' : '';
    if (input.maxLength >= 0) {
      const available = input.maxLength - current.before.length - current.after.length - space.length - after.length;
      said = said.slice(0, Math.max(0, available)).replace(/[\uD800-\uDBFF]$/u, '').trimEnd();
    }
    current.writing = true;
    input.value = current.before + (said ? space + said + after : '') + current.after;
    const caret = current.before.length + (said ? space.length + said.length : 0);
    input.setSelectionRange(caret, caret);
    input.dispatchEvent(new Event('input', {bubbles:true}));
    current.writing = false;
    input.scrollTop = input.scrollHeight;
  }
  /** Si la persona escribe o borra mientras dicta, lo suyo manda y el dictado sigue desde el cursor. */
  function anchor(current) {
    const caret = input.selectionStart ?? input.value.length;
    current.before = input.value.slice(0, caret); current.after = input.value.slice(caret);
    current.fixed = ''; current.draft = '';
  }

  function joined(blocks) {
    const pcm = new Float32Array(blocks.reduce((length, block) => length + block.length, 0));
    let offset = 0;
    for (const block of blocks) {
      pcm.set(block, offset);
      offset += block.length;
    }
    return pcm;
  }
  function heard(current, block) {
    let energy = 0;
    for (const sample of block) energy += sample * sample;
    const level = Math.sqrt(energy / block.length);
    // The noise floor falls at once and rises slowly, so a fan does not count as speech.
    current.floor = Math.min(level, current.floor * 1.02 + 1e-5);
    const speaking = level > Math.max(.004, current.floor * 3);
    current.blocks.push(block);
    if (speaking) { current.speech = true; current.silence = 0; } else current.silence++;
    if (!current.speech) { while (current.blocks.length > KEPT_SILENCE) current.blocks.shift(); return; }
    if (finishing) return;
    if (current.silence >= SpeechText.options().pause || current.blocks.length >= LONGEST) void read(current, true);
    else if (current.silence === PAUSE || SpeechText.engine === 'webgpu' && current.silence < PAUSE && current.blocks.length - current.readAt >= 12) void read(current, false);
  }
  /** `settle` deja fija la frase; si no, su texto se podrá corregir con lo que venga después. */
  function read(current, settle) {
    if (!current.speech || !settle && current.reading) return current.work;
    const blocks = current.blocks, revision = current.revision, silence = current.silence;
    current.readAt = blocks.length;
    if (settle) { current.blocks = []; current.speech = false; current.silence = 0; current.readAt = 0; }
    current.reading++;
    current.work = current.work.then(async () => {
      if (current.dropped) return;
      if (session === current && !finishing && SpeechText.engine !== 'webgpu') bar('Escribiendo lo que has dicho…');
      const text = await SpeechText.transcribe(joined(blocks), {own:true});
      // La voz de esta frase, sin el silencio final, ayuda a entender la siguiente.
      if (!current.dropped && settle && text) SpeechText.remember(joined(blocks.slice(0, blocks.length - Math.max(0, silence - KEPT_SILENCE))));
      // Typing in the meantime moved the insertion point; provisional text is read again anyway.
      if (current.dropped || revision !== current.revision && !settle) return;
      if (settle) { current.fixed = [current.fixed, text].filter(Boolean).join(' '); current.draft = ''; } else current.draft = text;
      write(current);
    }).catch(error => { if (!current.dropped) { QP.toast(error.message, 'warn'); stop(); } }).finally(() => {
      current.reading--;
      if (session === current && !finishing && !current.reading) bar('Escuchando…');
    });
    return current.work;
  }

  async function start() {
    const destination = target();
    if (starting || session || finishing || !destination) return;
    if (!navigator.mediaDevices?.getUserMedia || typeof AudioWorkletNode !== 'function') { QP.toast('Este equipo no permite usar el micrófono aquí.', 'warn'); return; }
    starting = true;
    const token = ++generation;
    const isCurrent = () => token === generation && target() === destination;
    let stream, context;
    try {
      // La primera vez se configura antes de dictar (speech-setup.js).
      if (!await (globalThis.SpeechSetup?.ensure() ?? SpeechText.ensureReady())) return;
      if (!isCurrent()) return;
      await beforeCapture?.();
      if (!isCurrent()) return;
      const preparing = SpeechText.prepare();
      preparing.catch(() => {});
      const microphone = await SpeechText.openMicrophone();
      stream = microphone.stream;
      if (!isCurrent()) throw new DOMException('', 'AbortError');
      if (microphone.fallback) QP.toast('El micrófono elegido no está disponible. Se usa el predeterminado del sistema.');
      context = new AudioContext({sampleRate:RATE});
      if (context.state === 'suspended') void context.resume(); // Puede nacer en pausa si antes hubo un diálogo.
      await context.audioWorklet.addModule('/speech-capture.js');
      if (!isCurrent()) throw new DOMException('', 'AbortError');
      const capture = new AudioWorkletNode(context, 'speech-capture', {numberOfOutputs:0, channelCount:1, channelCountMode:'explicit'});
      const current = session = {stream, context, capture, blocks:[], floor:.02, silence:0, speech:false, readAt:0, reading:0, revision:0, work:preparing.then(() => {}),
        fixed:'', draft:'', before:'', after:''};
      current.work.catch(() => {});
      anchor(current);
      capture.port.onmessage = ({data}) => { if (session === current && data instanceof Float32Array) heard(current, data); };
      context.createMediaStreamSource(stream).connect(capture);
      stream.getAudioTracks()[0].addEventListener('ended', () => { if (session === current) void finish(); });
      button.classList.add('is-active');
      button.setAttribute('aria-pressed', 'true');
      bar(SpeechText.loaded ? 'Escuchando…' : 'Escuchando… El texto aparecerá al cargar el modelo.');
      current.stopLevel = drawMicrophoneLevel(stream, meter);
      preparing.then(() => { if (session === current) bar('Escuchando…'); }, error => { if (session === current) { QP.toast(error.message, 'warn'); stop(); } });
      input.focus({preventScroll:true});
    } catch (error) {
      const report = error.name !== 'AbortError' && isCurrent();
      if (session && session.context === context) stop();
      else {
        stream?.getTracks().forEach(track => track.stop());
        void context?.close();
      }
      if (report) QP.toast(microphoneProblem(error), 'warn');
    } finally { starting = false; }
  }
  function release(current) {
    if (current.released) return;
    current.released = true;
    current.stopLevel?.(); current.stopLevel = null;
    current.capture.port.close();
    current.stream.getTracks().forEach(track => track.stop());
    if (current.context.state !== 'closed') void current.context.close();
  }
  /** Apaga el micrófono y conserva lo que ya está escrito. */
  function stop() {
    generation++;
    const current = session;
    if (!current) return;
    session = null; current.dropped = true;
    release(current); hide();
  }
  function discard() {
    const current = session;
    if (!current) return;
    current.fixed = ''; current.draft = '';
    write(current); stop();
    input.focus();
  }
  function flushCapture(current) {
    const port = current.capture.port;
    return new Promise(resolve => {
      const complete = tail => {
        clearTimeout(timeout);
        port.removeEventListener('message', received);
        resolve(tail);
      };
      const received = ({data}) => { if (data.type === 'flushed') complete(data.tail); };
      // Si el sistema suspendió el audio, termina con los bloques ya recibidos.
      const timeout = setTimeout(complete, 300);
      port.addEventListener('message', received);
      port.postMessage('flush');
    });
  }
  /** Apaga el micrófono y espera a que se escriba lo último que se dijo. */
  function finish() {
    const current = session;
    if (!current) return Promise.resolve(true);
    if (finishing) return finishing;
    bar('Terminando de escribir…', {busy:true, level:false});
    return finishing = flushCapture(current).then(tail => {
      if (current.dropped) return false;
      release(current);
      if (tail?.length) heard(current, tail);
      return read(current, true).then(() => !current.dropped);
    }).finally(() => {
      finishing = null;
      if (session === current) { session = null; hide(); }
      current.dropped = true;
    });
  }

  const finishAndFocus = async () => {
    const destination = target();
    if (await finish() && destination && destination === target()) input.focus();
  };
  button.addEventListener('click', () => session ? void finishAndFocus() : void start());
  done.addEventListener('click', () => void finishAndFocus());
  cancel.addEventListener('click', discard);
  input.addEventListener('input', () => { if (session && !session.writing) { session.revision++; anchor(session); } });
  input.addEventListener('keydown', event => {
    if (session && event.key === 'Escape') { event.preventDefault(); event.stopImmediatePropagation(); void finish(); }
  });
  return {start, stop, finish, get active() { return !!session; }};
};
