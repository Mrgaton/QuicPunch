/* Dictado en la barra de escritura: el micrófono se convierte en texto editable, sin guardar ni enviar el audio.
   Cada pausa vuelve a leer la frase en curso; al cabo de una pausa larga (o de 22 s) esa frase queda fija.
   El silencio no se recorta: sin él, el modelo reconoce bastante peor las frases cortas. */
globalThis.ChatDictation = (() => {
  const $ = id => document.getElementById(id);
  const RATE = 16000, BLOCK = RATE / 10, PAUSE = 6, LONGEST = 220, KEPT_SILENCE = 6;
  let session = null, starting = false, finishing = null;

  function bar(message, {busy = false, level = true} = {}) {
    $('dictationBar').hidden = false;
    $('dictationStatus').textContent = message;
    $('dictationLevel').hidden = !level;
    $('dictationDone').disabled = $('dictationCancel').disabled = busy;
  }
  function hide() {
    $('dictationBar').hidden = true;
    $('dictateBtn').classList.remove('is-active');
    $('dictateBtn').setAttribute('aria-pressed', 'false');
  }

  /** Escribe la parte fija y la provisional en el punto donde estaba el cursor. */
  function write(current) {
    const input = $('messageInput'), said = [current.fixed, current.draft].filter(Boolean).join(' ');
    const space = said && current.before && !/\s$/.test(current.before) ? ' ' : '', after = said && current.after && !/^[\s.,;:!?)]/.test(current.after) ? ' ' : '';
    current.writing = true;
    input.value = current.before + space + said + after + current.after;
    const caret = current.before.length + space.length + said.length;
    input.setSelectionRange(caret, caret);
    input.dispatchEvent(new Event('input', {bubbles:true}));
    current.writing = false;
    input.scrollTop = input.scrollHeight;
  }
  /** Si la persona escribe o borra mientras dicta, lo suyo manda y el dictado sigue desde el cursor. */
  function anchor(current) {
    const input = $('messageInput'), caret = input.selectionStart ?? input.value.length;
    current.before = input.value.slice(0, caret); current.after = input.value.slice(caret);
    current.fixed = ''; current.draft = '';
  }

  function joined(blocks) {
    const pcm = new Float32Array(blocks.length * BLOCK);
    blocks.forEach((block, index) => pcm.set(block, index * BLOCK));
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
      if (settle && text) SpeechText.remember(joined(blocks.slice(0, blocks.length - Math.max(0, silence - KEPT_SILENCE))));
      // Typing in the meantime moved the insertion point; provisional text is read again anyway.
      if (current.dropped || revision !== current.revision && !settle) return;
      if (settle) { current.fixed = [current.fixed, text].filter(Boolean).join(' '); current.draft = ''; } else current.draft = text;
      write(current);
    }).catch(error => { if (!current.dropped) { current.failed = true; QP.toast(error.message, 'warn'); stop(); } }).finally(() => {
      current.reading--;
      if (session === current && !finishing && !current.reading) bar('Escuchando…');
    });
    return current.work;
  }

  async function start() {
    if (starting || session || !selectedPeerId) return;
    if (!navigator.mediaDevices?.getUserMedia || typeof AudioWorkletNode !== 'function') { QP.toast('Este equipo no permite usar el micrófono aquí.', 'warn'); return; }
    starting = true;
    const peer = selectedPeerId;
    let stream, context;
    try {
      if (!await SpeechText.ensureReady()) return;
      if (peer !== selectedPeerId || QP.currentPage !== 'chat') return;
      globalThis.VoiceNote?.stop(true);
      const preparing = SpeechText.prepare();
      preparing.catch(() => {});
      stream = await navigator.mediaDevices.getUserMedia({audio:{channelCount:1, echoCancellation:true, noiseSuppression:SpeechText.options().denoise, autoGainControl:true}});
      context = new AudioContext({sampleRate:RATE});
      await context.audioWorklet.addModule('/speech-capture.js');
      if (peer !== selectedPeerId || QP.currentPage !== 'chat') throw new DOMException('', 'AbortError');
      const current = session = {stream, context, blocks:[], floor:.02, silence:0, speech:false, readAt:0, reading:0, revision:0, work:preparing.then(() => {}),
        fixed:'', draft:'', before:'', after:'', original:$('messageInput').value};
      anchor(current);
      const capture = new AudioWorkletNode(context, 'speech-capture', {numberOfOutputs:0, channelCount:1, channelCountMode:'explicit'});
      capture.port.onmessage = ({data}) => { if (session === current) heard(current, data); };
      context.createMediaStreamSource(stream).connect(capture);
      stream.getAudioTracks()[0].addEventListener('ended', () => { if (session === current) void finish(); });
      $('dictateBtn').classList.add('is-active');
      $('dictateBtn').setAttribute('aria-pressed', 'true');
      bar(SpeechText.loaded ? 'Escuchando…' : 'Escuchando… El texto aparecerá al cargar el modelo.');
      current.stopLevel = drawMicrophoneLevel(stream, $('dictationLevel'));
      preparing.then(() => { if (session === current) bar('Escuchando…'); }, error => { if (session === current) { QP.toast(error.message, 'warn'); stop(); } });
      $('messageInput').focus({preventScroll:true});
    } catch (error) {
      stream?.getTracks().forEach(track => track.stop());
      void context?.close();
      if (error.name !== 'AbortError') QP.toast(microphoneProblem(error), 'warn');
    } finally { starting = false; }
  }
  function release(current) {
    current.stopLevel?.(); current.stopLevel = null;
    current.stream.getTracks().forEach(track => track.stop());
    if (current.context.state !== 'closed') void current.context.close();
  }
  /** Apaga el micrófono y conserva lo que ya está escrito. */
  function stop() {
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
    $('messageInput').focus();
  }
  /** Apaga el micrófono y espera a que se escriba lo último que se dijo. */
  function finish() {
    const current = session;
    if (!current) return Promise.resolve();
    if (finishing) return finishing;
    release(current);
    bar('Terminando de escribir…', {busy:true, level:false});
    return finishing = Promise.resolve(read(current, true)).then(() => current.work).finally(() => {
      finishing = null;
      if (session === current) { session = null; hide(); }
      current.dropped = true;
    });
  }

  document.addEventListener('DOMContentLoaded', () => {
    $('dictateBtn').addEventListener('click', () => session ? void finish().then(() => $('messageInput').focus()) : void start());
    $('dictationDone').addEventListener('click', () => void finish().then(() => $('messageInput').focus()));
    $('dictationCancel').addEventListener('click', discard);
    $('messageInput').addEventListener('input', () => { if (session && !session.writing) { session.revision++; anchor(session); } });
    // Sending in mid-sentence waits for the last words.
    const send = event => {
      if (!session) return;
      event.preventDefault(); event.stopImmediatePropagation();
      void finish().then(() => $('sendBtn').click());
    };
    document.addEventListener('click', event => { if (event.target.closest?.('#sendBtn')) send(event); }, true);
    document.addEventListener('keydown', event => {
      if (!session || event.target !== $('messageInput')) return;
      if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) send(event);
      else if (event.key === 'Escape') { event.preventDefault(); event.stopImmediatePropagation(); void finish(); }
    }, true);
  });
  return {start, stop, finish, get active() { return !!session; }};
})();
