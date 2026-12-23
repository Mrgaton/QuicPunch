/* Barra de escritura: menú para adjuntar y grabación de notas de voz.
   Los envíos y la cola de archivos siguen en chat.js; el dictado, en chat-dictation.js. */

/** Dibuja el volumen del micrófono en un lienzo. Devuelve cómo detenerlo. */
function drawMicrophoneLevel(stream, canvas, history = true) {
  const context = new AudioContext(), analyser = context.createAnalyser(), source = context.createMediaStreamSource(stream);
  analyser.fftSize = 512;
  source.connect(analyser);
  const samples = new Float32Array(analyser.fftSize), levels = [];
  const paint = canvas.getContext('2d'), step = 5;
  let frame = 0, last = 0;
  function draw(now) {
    frame = requestAnimationFrame(draw);
    if (now - last < 50) return;
    last = now;
    analyser.getFloatTimeDomainData(samples);
    let energy = 0;
    for (const sample of samples) energy += sample * sample;
    levels.push(Math.min(1, Math.sqrt(energy / samples.length) * 7));
    const ratio = devicePixelRatio || 1, width = canvas.clientWidth, height = canvas.clientHeight;
    if (!width) return;
    if (canvas.width !== Math.round(width * ratio)) { canvas.width = Math.round(width * ratio); canvas.height = Math.round(height * ratio); }
    const count = Math.floor(width / step);
    while (levels.length > count) levels.shift();
    paint.setTransform(ratio, 0, 0, ratio, 0, 0);
    paint.clearRect(0, 0, width, height);
    paint.fillStyle = getComputedStyle(canvas).color;
    for (let bar = 0; bar < count; bar++) {
      const level = levels[bar - (count - levels.length)] ?? 0, size = Math.max(3, level * height);
      paint.globalAlpha = level ? 1 : .3;
      paint.beginPath();
      paint.roundRect(bar * step, (height - size) / 2, 3, size, 1.5);
      paint.fill();
    }
  }
  frame = requestAnimationFrame(draw);
  return () => { cancelAnimationFrame(frame); source.disconnect(); void context.close(); paint.clearRect(0, 0, canvas.width, canvas.height); };
}

globalThis.VoiceNote = (() => {
  const $ = id => document.getElementById(id);
  let recording = null, pending = false, generation = 0;

  function show(visible) { $('voiceRecordingBar')?.classList.toggle('hidden', !visible); }

  async function start() {
    const peerId = selectedPeerId;
    if (!peerId || pending || recording) return;
    if (!navigator.mediaDevices?.getUserMedia) { QP.toast('El acceso al micrófono no está disponible en este entorno.', 'warn'); return; }
    globalThis.ChatDictation?.finish();
    const token = ++generation;
    pending = true;
    show(true);
    $('voiceRecordingTimer').textContent = '0:00';
    $('voiceSendBtn').disabled = true;
    const name = chatTrustedPeers(chatStatus).find(peer => peer.id === peerId)?.name || 'este contacto';
    document.querySelector('.voice-recording-label').textContent = `Nota para ${name}`;
    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({audio:true});
      if (token !== generation) { stream.getTracks().forEach(track => track.stop()); return; }
      const recorder = new MediaRecorder(stream);
      const session = {recorder, stream, peerId, chunks:[], discard:true, timer:null, startedAt:Date.now(), stopLevel:null};
      recording = session;
      recorder.ondataavailable = event => { if (event.data?.size > 0) session.chunks.push(event.data); };
      recorder.onstop = async () => {
        session.endedAt ??= Date.now();
        release(session);
        if (recording === session) { recording = null; show(false); renderChat(); }
        try {
          if (!session.discard && session.chunks.length) {
            const mime = recorder.mimeType || 'audio/webm', blob = new Blob(session.chunks, {type:mime});
            if (blob.size) await sendChatMessage(JSON.stringify({type:'audio', name:'Voice note', mime, size:blob.size,
              durationSeconds:Math.max(0, (session.endedAt - session.startedAt) / 1000), data:await readDataUrl(blob)}), peerId);
          }
        } catch (error) { QP.toast(error.message, 'warn'); }
        finally { session.chunks.length = 0; }
      };
      recorder.onerror = event => { if (recording === session) stop(true); QP.toast(event.error?.message || 'No se pudo grabar la nota.', 'warn'); };
      recorder.start(200);
      try { session.stopLevel = drawMicrophoneLevel(stream, $('voiceRecordingLevel')); } catch { /* The level is only a visual aid. */ }
      $('voiceSendBtn').disabled = false;
      $('voiceSendBtn').focus({preventScroll:true});
      session.timer = setInterval(() => { $('voiceRecordingTimer').textContent = formatAudioDuration((Date.now() - session.startedAt) / 1000); }, 250);
    } catch (error) {
      stream?.getTracks().forEach(track => track.stop());
      if (token === generation) { recording = null; show(false); }
      QP.toast(microphoneProblem(error), 'warn');
    } finally { if (token === generation) pending = false; renderChat(); }
  }
  function release(session) {
    clearInterval(session.timer);
    session.stopLevel?.(); session.stopLevel = null;
    session.stream.getTracks().forEach(track => track.stop());
  }
  function stop(discard = false) {
    ++generation;
    pending = false;
    show(false);
    const session = recording;
    recording = null;
    if (!session) return;
    session.discard = discard; session.endedAt = Date.now();
    try { if (session.recorder.state !== 'inactive') session.recorder.stop(); }
    finally { release(session); }
    renderChat();
  }
  return {start, stop, get active() { return pending || !!recording; }};
})();

function microphoneProblem(error) {
  if (error?.name === 'NotAllowedError') return 'QuicNet no tiene permiso para usar el micrófono.';
  if (error?.name === 'NotFoundError') return 'No se encontró ningún micrófono.';
  if (error?.name === 'NotReadableError') return 'Otra aplicación está usando el micrófono.';
  return `No se pudo usar el micrófono: ${error?.message || 'error desconocido'}`;
}

/** Abre el selector de archivos del sistema ya filtrado por el tipo elegido. */
function pickChatFiles({accept = '', capture = ''} = {}) {
  const input = document.getElementById('fileInput');
  input.accept = accept;
  input.multiple = !capture;
  if (capture) input.setAttribute('capture', capture); else input.removeAttribute('capture');
  input.click();
}

function attachmentActions() {
  const phone = QP.capabilities?.platform === 'android' || /Android/i.test(navigator.userAgent);
  return [
    {label:'Fotos y vídeos', icon:'chat-icon-image', tone:'media', action:() => pickChatFiles({accept:'image/*,video/*'})},
    phone && {label:'Hacer una foto', icon:'chat-icon-photo', tone:'camera', action:() => pickChatFiles({accept:'image/*', capture:'environment'})},
    {label:'Audio', icon:'chat-icon-music', tone:'audio', action:() => pickChatFiles({accept:'audio/*'})},
    {label:'Archivo', icon:'chat-icon-document', tone:'file', action:() => pickChatFiles()},
    '-',
    {label:'Nota de voz', detail:'Graba y envía tu voz', icon:'chat-icon-waveform', tone:'voice', restoreFocus:false, action:() => VoiceNote.start()}
  ];
}

document.addEventListener('DOMContentLoaded', () => {
  QuicMenu.attach(document.getElementById('attachBtn'), () => ({items:attachmentActions(), side:'top', label:'Adjuntar'}));
  document.getElementById('voiceCancelBtn').addEventListener('click', () => VoiceNote.stop(true));
  document.getElementById('voiceSendBtn').addEventListener('click', () => VoiceNote.stop(false));
});
