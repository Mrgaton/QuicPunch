/* Voz a texto en el propio equipo: descarga del modelo, trabajador, transcripción de notas y sección de Ajustes.
   El reconocimiento está en speech-worker.js; el dictado, en chat-dictation.js. */
globalThis.SpeechText = (() => {
  const $ = id => document.getElementById(id);
  const engineKey = 'qp_speech_engine', idleTime = 120000;
  const megabytes = bytes => `${Math.round(bytes / 1e6)} MB`;
  const listeners = new Set(), jobs = new Map(), transcripts = new Map();
  let status = null, poll = null, worker = null, loading = null, engine = '', idle = null, nextJob = 0, fetching = null;

  const preference = () => { try { return localStorage.getItem(engineKey) === 'cpu' ? 'cpu' : 'auto'; } catch { return 'auto'; } };
  function apply(value) {
    const previous = status;
    status = value;
    clearTimeout(poll);
    if (status.downloading) poll = setTimeout(() => void refresh(), 500);
    if (previous?.downloading && status.installed) QP.toast('Voz a texto lista para usar.');
    if (!status.installed) stopWorker();
    for (const listener of listeners) listener(status);
    return status;
  }
  async function refresh() {
    return fetching ??= QP.api('/api/speech').then(apply, error => {
      if (status?.downloading) poll = setTimeout(() => void refresh(), 2000);
      throw error;
    }).finally(() => { fetching = null; });
  }
  const post = action => QP.api('/api/speech/' + action, {method:'POST'}).then(apply);
  const attempt = action => post(action).catch(error => QP.toast(error.message, 'warn'));

  // ---- Modelo en memoria ----
  function stopWorker(message = 'El reconocimiento de voz se detuvo.') {
    clearTimeout(idle);
    worker?.terminate();
    worker = null; loading = null; engine = '';
    for (const job of jobs.values()) job.reject(new Error(message));
    jobs.clear();
  }
  function rest() {
    clearTimeout(idle);
    // The model takes hundreds of MB: free it when nobody is using it.
    if (!jobs.size) idle = setTimeout(() => stopWorker(), idleTime);
  }
  function prepare() {
    clearTimeout(idle);
    if (loading) { rest(); return loading; }
    const created = worker = new Worker('/speech-worker.js', {type:'module'});
    loading = new Promise((resolve, reject) => {
      const fail = message => { reject(new Error(message)); if (worker === created) stopWorker(message); };
      created.onerror = event => { event.preventDefault(); fail('No se pudo iniciar el reconocimiento de voz en este equipo.'); };
      created.onmessage = ({data}) => {
        const job = jobs.get(data.id);
        if (data.type === 'ready') { engine = data.engine; showEngine(); rest(); resolve(engine); }
        else if (data.type === 'engine') { engine = data.engine; showEngine(); }
        else if (data.type === 'part') job?.onPart?.(data.text, data.progress);
        else if (data.type === 'result') { jobs.delete(data.id); job?.resolve(data.text); rest(); }
        else if (data.type === 'error') {
          console.warn('Voz a texto:', data.message);
          if (data.id === undefined) fail('No se pudo cargar el modelo de voz. Puede que falte memoria: cierra otras aplicaciones y vuelve a intentarlo.');
          else { jobs.delete(data.id); job?.reject(new Error('No se pudo transcribir el audio.')); rest(); }
        }
      };
    });
    created.postMessage({type:'load', engine:preference()});
    return loading;
  }
  async function transcribe(pcm, onPart) {
    await prepare();
    clearTimeout(idle);
    const id = ++nextJob;
    return new Promise((resolve, reject) => {
      jobs.set(id, {resolve, reject, onPart});
      worker.postMessage({type:'transcribe', id, pcm}, [pcm.buffer]);
    });
  }

  // ---- Primera descarga ----
  /** Devuelve si ya se puede usar. Si no, ofrece descargarlo y espera a que termine o se cierre el aviso. */
  async function ensureReady() {
    try { await refresh(); } catch (error) { QP.toast(error.message, 'warn'); return false; }
    if (status.installed) return true;
    return new Promise(resolve => {
      const dialog = QP.el('dialog', 'speech-dialog'), opener = document.activeElement;
      dialog.setAttribute('aria-labelledby', 'speechDialogTitle');
      const title = QP.el('h2', '', 'Voz a texto en tu equipo'); title.id = 'speechDialogTitle';
      const head = QP.el('header', 'dialog-head'); head.append(title, QP.closeButton(() => dialog.close()));
      const text = QP.el('p', '', 'QuicNet convierte la voz en texto aquí mismo, con la tarjeta gráfica si es compatible. El audio no se envía a ningún servidor.');
      const detail = QP.el('p', 'speech-dialog-detail'), bar = QP.el('progress'), actions = QP.el('div', 'dialog-actions');
      bar.max = 1; bar.setAttribute('aria-label', 'Descarga del modelo de voz');
      const later = QP.button('Ahora no', '', () => dialog.close());
      const main = QP.button('Descargar', 'primary', () => attempt('install'));
      const stop = QP.button('Cancelar descarga', '', () => attempt('cancel'));
      actions.append(later, stop, main);
      dialog.append(head, text, detail, bar, actions);
      const show = () => {
        if (status.installed) { dialog.close(); return; }
        bar.hidden = stop.hidden = !status.downloading;
        main.hidden = status.downloading;
        bar.value = status.received / status.total;
        later.textContent = status.downloading ? 'Seguir en segundo plano' : 'Ahora no';
        main.textContent = status.error ? 'Reintentar' : `Descargar ${megabytes(status.total)}`;
        detail.classList.toggle('is-error', !!status.error);
        detail.textContent = status.error || (status.downloading ? `Descargando ${megabytes(status.received)} de ${megabytes(status.total)}`
          : `Es una descarga única de ${megabytes(status.total)} desde Hugging Face y jsDelivr. Reconoce español y otros 24 idiomas europeos, y funciona sin conexión. Puedes borrarla en Ajustes.`);
      };
      listeners.add(show);
      dialog.addEventListener('close', () => {
        listeners.delete(show); dialog.remove();
        if (opener?.isConnected) opener.focus({preventScroll:true});
        resolve(!!status?.installed);
      }, {once:true});
      show();
      document.body.append(dialog);
      dialog.showModal();
      (main.hidden ? later : main).focus();
    });
  }

  // ---- Notas de voz ----
  async function readAudio(src) {
    const response = await fetch(src);
    if (!response.ok) throw new Error('No se pudo leer el audio completo.');
    const buffer = await new OfflineAudioContext(1, 1, 16000).decodeAudioData(await response.arrayBuffer());
    const pcm = buffer.getChannelData(0).slice();
    for (let channel = 1; channel < buffer.numberOfChannels; channel++) {
      const other = buffer.getChannelData(channel);
      for (let at = 0; at < pcm.length; at++) pcm[at] += other[at];
    }
    if (buffer.numberOfChannels > 1) for (let at = 0; at < pcm.length; at++) pcm[at] /= buffer.numberOfChannels;
    return pcm;
  }
  const notes = new WeakMap();
  /** Añade a un reproductor el botón «Transcribir». El texto se guarda en memoria, no en el historial. */
  function addToPlayer(card, src) {
    if (typeof AudioContext !== 'function') return;
    const button = QP.button('', 'chat-transcribe', () => void run());
    button.type = 'button';
    button.append(chatSymbol('chat-icon-transcribe'), QP.el('span', '', 'Transcribir'));
    const result = QP.el('div', 'chat-transcript');
    result.setAttribute('role', 'status'); result.hidden = true;
    const show = entry => {
      if (entry !== transcripts.get(src)) return;
      button.hidden = !!entry && !entry.error;
      button.lastChild.textContent = entry?.error ? 'Reintentar transcripción' : 'Transcribir';
      result.hidden = !entry;
      result.setAttribute('aria-busy', String(!!entry?.busy));
      result.classList.toggle('is-error', !!entry?.error);
      result.textContent = !entry ? '' : entry.error || entry.text || (entry.busy ? entry.note || 'Transcribiendo…' : 'No se reconocieron palabras.');
    };
    async function run() {
      if (transcripts.get(src)?.busy) return;
      if (!await ensureReady()) return;
      const entry = {busy:true, text:'', note:worker ? 'Transcribiendo…' : 'Preparando el modelo…', views:new Set()};
      const update = () => { for (const view of entry.views) view(entry); };
      transcripts.set(src, entry);
      for (const view of views) entry.views.add(view);
      update();
      try {
        const pcm = await readAudio(src);
        await prepare(); entry.note = 'Transcribiendo…'; update();
        entry.text = await transcribe(pcm, text => { entry.text = text; update(); });
      } catch (error) { entry.error = error.message || 'No se pudo transcribir el audio.'; }
      entry.busy = false; update();
      while (transcripts.size > 60) transcripts.delete(transcripts.keys().next().value);
    }
    const views = new Set([show]), current = transcripts.get(src);
    current?.views.add(show);
    card.append(button, result);
    show(current);
    notes.set(card, {src, run, clear() { transcripts.delete(src); show(undefined); }});
  }
  function messageAction(card) {
    const note = card && notes.get(card);
    if (!note) return null;
    const entry = transcripts.get(note.src);
    if (entry?.busy) return {label:'Transcribiendo…', icon:'chat-icon-transcribe', disabled:true};
    if (entry?.text) return {label:'Copiar transcripción', icon:'ui-icon-copy', action:() => QP.copy(entry.text)};
    return {label:'Transcribir', icon:'chat-icon-transcribe', restoreFocus:false, action:() => void note.run()};
  }

  // ---- Ajustes ----
  function showEngine() {
    const help = $('speechEngineHelp');
    if (help) help.textContent = engine === 'webgpu' ? 'Ahora usa la tarjeta gráfica.' : engine ? 'Ahora usa el procesador.' : 'La tarjeta gráfica es mucho más rápida.';
  }
  function showSettings() {
    if (!$('speechSettings') || !status) return;
    $('speechState').textContent = status.error || (status.downloading ? `Descargando ${megabytes(status.received)} de ${megabytes(status.total)}`
      : status.installed ? `Listo para usar sin conexión. Ocupa ${megabytes(status.total)}.` : `Dicta mensajes y transcribe notas de voz sin enviar el audio a ningún servidor. Descarga única de ${megabytes(status.total)}.`);
    $('speechState').classList.toggle('is-error', !!status.error);
    $('speechDownload').hidden = status.installed || status.downloading;
    $('speechDownload').textContent = status.error ? 'Reintentar' : 'Descargar';
    $('speechCancel').hidden = $('speechProgress').hidden = !status.downloading;
    $('speechProgress').value = status.received / status.total;
    $('speechRemove').hidden = !status.installed;
    $('speechEngineRow').hidden = !status.installed;
  }
  document.addEventListener('DOMContentLoaded', () => {
    if (!$('speechSettings')) return;
    listeners.add(showSettings);
    $('speechEngine').value = preference();
    $('speechEngine').addEventListener('change', event => {
      try { localStorage.setItem(engineKey, event.target.value); } catch { /* The choice then lasts until closing. */ }
      stopWorker(); showEngine();
    });
    $('speechDownload').addEventListener('click', () => attempt('install'));
    $('speechCancel').addEventListener('click', () => attempt('cancel'));
    $('speechRemove').addEventListener('click', async () => {
      if (!await QP.confirmAction({title:'¿Borrar el reconocimiento de voz?', message:'Dejarás de poder dictar y transcribir notas de voz en este equipo hasta que lo descargues otra vez.', confirmLabel:'Borrar', danger:true})) return;
      stopWorker();
      await attempt('remove');
    });
    showEngine();
    const load = () => { if (QP.currentPage === 'settings') void refresh().catch(() => { $('speechState').textContent = 'No se pudo consultar el estado.'; }); };
    QP.on('view_changed', load);
    load();
  });

  return {ensureReady, prepare, transcribe, addToPlayer, messageAction, get engine() { return engine; }, get loaded() { return !!engine; }};
})();
