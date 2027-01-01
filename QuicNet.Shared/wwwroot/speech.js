/* Voz a texto en el propio equipo: preferencias, descarga del modelo, trabajador, transcripción de notas y
   sección de Ajustes. El reconocimiento está en speech-worker.js; el dictado, en chat-dictation.js; el panel de
   opciones, en speech-options.js. */
globalThis.SpeechText = (() => {
  const $ = id => document.getElementById(id);
  const optionsKey = 'qp_speech_options', referenceKey = 'qp_speech_reference', setupKey = 'qp_speech_setup', idleTime = 120000;
  const megabytes = bytes => `${Math.round(bytes / 1e6)} MB`;
  const listeners = new Set(), jobs = new Map(), transcripts = new Map();
  const languages = [['auto', 'Detectar solo'], ['es', 'Español'], ['en', 'Inglés'], ['fr', 'Francés'], ['de', 'Alemán'], ['it', 'Italiano'],
    ['pt', 'Portugués'], ['nl', 'Neerlandés'], ['pl', 'Polaco'], ['ru', 'Ruso'], ['uk', 'Ucraniano'], ['ro', 'Rumano'], ['cs', 'Checo'],
    ['sk', 'Eslovaco'], ['sl', 'Esloveno'], ['hr', 'Croata'], ['bg', 'Búlgaro'], ['el', 'Griego'], ['hu', 'Húngaro'], ['da', 'Danés'],
    ['sv', 'Sueco'], ['fi', 'Finés'], ['et', 'Estonio'], ['lv', 'Letón'], ['lt', 'Lituano'], ['mt', 'Maltés']];
  const qualityNames = {full:'Completo (más preciso)', light:'Ligero'};
  let status = null, poll = null, worker = null, loading = null, engine = '', problem = '', idle = null, nextJob = 0, fetching = null;
  // La última frase dictada acompaña a la siguiente como contexto. Solo está en memoria.
  let recent = null, chosen = null;

  // ---- Preferencias ----
  function stored(key) { try { return localStorage.getItem(key); } catch { return null; } }
  function options() {
    if (chosen) return chosen;
    const own = (navigator.language || '').slice(0, 2).toLowerCase();
    let saved;
    try { saved = JSON.parse(stored(optionsKey)); } catch { /* Se vuelve a los valores iniciales. */ }
    return chosen = {language:languages.some(([code]) => code === own) ? own : 'auto', device:stored('qp_speech_engine') === 'cpu' ? 'cpu' : 'auto',
      pause:30, denoise:true, punctuation:true, ...saved};
  }
  function setOption(name, value) {
    if (name === 'language' && value !== options().language) recent = null;
    chosen = {...options(), [name]:value};
    store(optionsKey, JSON.stringify(chosen));
    if (name === 'device') stopWorker();
    notify();
  }
  function store(key, value) { try { localStorage.setItem(key, value); } catch { /* The choice then lasts until closing. */ } }

  // ---- Configuración inicial del dictado ----
  /** Se decide una vez, con la primera respuesta sobre el modelo: toda descarga va detrás de una consulta, así
      que quien ya lo tenía (o había elegido opciones) sigue como estaba y los demás verán el asistente. */
  function classifySetup(installed) {
    if (stored(setupKey) === null) store(setupKey, installed || stored(optionsKey) || stored(referenceKey) ? 'existing' : 'pending');
  }
  function completeSetup(choices) {
    for (const [name, value] of Object.entries(choices)) setOption(name, value);
    store(setupKey, 'done');
  }

  // ---- Micrófono ----
  /** Abre el micrófono elegido. Si ya no está, usa el predeterminado del sistema y lo indica con `fallback`. */
  async function openMicrophone(choice) {
    const id = choice ? choice.id : options().microphone, name = choice ? choice.name : options().microphoneName;
    const audio = {channelCount:1, echoCancellation:true, noiseSuppression:options().denoise, autoGainControl:true};
    const open = extra => navigator.mediaDevices.getUserMedia({audio:{...audio, ...extra}});
    if (!id) return {stream:await open(), fallback:false};
    try { return {stream:await open({deviceId:{exact:id}}), fallback:false}; }
    catch (error) { if (!['OverconstrainedError', 'NotFoundError'].includes(error.name)) throw error; }
    // El identificador puede haber cambiado desde que se eligió: se busca el mismo aparato por su nombre.
    const devices = await navigator.mediaDevices.enumerateDevices?.().catch(() => []) ?? [];
    const same = name && devices.find(device => device.kind === 'audioinput' && device.label === name && device.deviceId !== id);
    return {stream:await open(same ? {deviceId:{exact:same.deviceId}} : {}), fallback:!same};
  }
  /** La frase de ejemplo grabada por el usuario, como contexto cuando todavía no hay nada dictado. */
  function reference() {
    const text = stored(referenceKey);
    if (!text) return null;
    try {
      const bytes = Uint8Array.from(atob(text), letter => letter.charCodeAt(0));
      return Float32Array.from(new Int16Array(bytes.buffer), sample => sample / 32768);
    } catch { return null; }
  }
  function saveReference(pcm) {
    const bytes = new Uint8Array(Int16Array.from(pcm, sample => Math.max(-32768, Math.min(32767, sample * 32768))).buffer);
    let text = '';
    for (let at = 0; at < bytes.length; at += 8192) text += String.fromCharCode(...bytes.subarray(at, at + 8192));
    localStorage.setItem(referenceKey, btoa(text));
    recent = null;
    notify();
  }
  function clearReference() {
    try { localStorage.removeItem(referenceKey); } catch { /* Nothing was stored. */ }
    recent = null;
    notify();
  }
  /** Sin puntuación, el texto queda como al escribir deprisa; los decimales y las horas se respetan. */
  const tidy = text => options().punctuation ? text : text.replace(/(?<!\d)[.,;:!?¿¡…]|[.,;:!?¿¡…](?!\d)/g, '').replace(/\s+/g, ' ').trim();

  // ---- Modelo ----
  const notify = () => { for (const listener of listeners) listener(status); };
  const recommended = 'full';
  const sizeOf = quality => status?.qualities?.find(entry => entry.id === quality)?.size ?? status?.total ?? 0;
  function apply(value) {
    const previous = status;
    status = value;
    classifySetup(status.installed);
    clearTimeout(poll);
    if (status.downloading) poll = setTimeout(() => void refresh(), 500);
    if (previous?.downloading && !status.downloading && status.installed && status.quality === previous.target) QP.toast('Voz a texto lista para usar.');
    // Otra calidad es otro archivo: se vuelve a cargar al usarlo.
    if (!status.installed || previous?.installed && previous.quality !== status.quality) stopWorker();
    notify();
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
  const install = (quality = recommended) => attempt('install?quality=' + encodeURIComponent(quality));

  // ---- Modelo en memoria ----
  function stopWorker(message = 'El reconocimiento de voz se detuvo.') {
    clearTimeout(idle);
    worker?.terminate();
    worker = null; loading = null; engine = ''; problem = '';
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
        if (data.type === 'ready') { engine = data.engine; problem = data.problem || ''; notify(); rest(); resolve(engine); }
        else if (data.type === 'engine') { engine = data.engine; problem = data.problem || ''; notify(); }
        else if (data.type === 'part') job?.onPart?.(data.text, data.progress);
        else if (data.type === 'result') { jobs.delete(data.id); job?.resolve(data.text); rest(); }
        else if (data.type === 'error') {
          console.warn('Voz a texto:', data.message);
          if (data.id === undefined) fail(status?.quality === 'full'
            ? 'No se pudo cargar el modelo completo. Si falta memoria, elige Ligero en las opciones de Voz a texto.'
            : 'No se pudo cargar el modelo de voz. Puede que falte memoria: cierra otras aplicaciones y vuelve a intentarlo.');
          else { jobs.delete(data.id); job?.reject(new Error('No se pudo transcribir el audio.')); rest(); }
        }
      };
    });
    created.postMessage({type:'load', engine:options().device});
    return loading;
  }
  /** `own` indica que habla la misma persona que dicta: su última frase sirve de contexto. */
  async function transcribe(pcm, {onPart, own = false} = {}) {
    await prepare();
    clearTimeout(idle);
    const id = ++nextJob, context = own && recent || reference(), language = options().language;
    return new Promise((resolve, reject) => {
      jobs.set(id, {resolve:text => resolve(tidy(text)), reject, onPart:onPart && ((text, progress) => onPart(tidy(text), progress))});
      worker.postMessage({type:'transcribe', id, pcm, context, language}, [pcm.buffer]);
    });
  }
  function remember(pcm) { if (pcm.length >= 16000) recent = pcm.slice(-48000); }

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
      const main = QP.button('Descargar', 'primary', () => install(recommended));
      const more = QP.button('Opciones', 'ghost', () => { dialog.close(); globalThis.SpeechOptions?.open(); });
      const stop = QP.button('Cancelar descarga', '', () => attempt('cancel'));
      actions.append(more, later, stop, main);
      dialog.append(head, text, detail, bar, actions);
      const show = () => {
        if (status.installed) { dialog.close(); return; }
        bar.hidden = stop.hidden = !status.downloading;
        main.hidden = status.downloading;
        more.hidden = status.downloading;
        bar.value = status.received / status.total;
        later.textContent = status.downloading ? 'Seguir en segundo plano' : 'Ahora no';
        const size = sizeOf(recommended);
        main.textContent = status.error ? 'Reintentar' : `Descargar ${megabytes(size)}`;
        detail.classList.toggle('is-error', !!status.error);
        detail.textContent = status.error || (status.downloading ? `Descargando ${megabytes(status.received)} de ${megabytes(status.total)}`
          : `Es una descarga única de ${megabytes(size)} desde Hugging Face y jsDelivr. Reconoce español y otros 24 idiomas europeos, y funciona sin conexión. Puedes borrarla en Ajustes.`);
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
        entry.text = await transcribe(pcm, {onPart:text => { entry.text = text; update(); }});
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
  function showSettings() {
    if (!$('speechSettings') || !status) return;
    $('speechState').textContent = status.error || (status.downloading ? `Descargando ${megabytes(status.received)} de ${megabytes(status.total)}`
      : status.installed ? status.quality === 'light'
        ? 'Listo para usar sin conexión. Modelo ligero. Puedes elegir Completo en Configurar para mejorar la precisión.'
        : 'Listo para usar sin conexión. Modelo completo.'
      : `Dicta mensajes y transcribe notas de voz sin enviar el audio a ningún servidor. Descarga única de ${megabytes(sizeOf(recommended))}.`);
    $('speechState').classList.toggle('is-error', !!status.error);
    $('speechDownload').hidden = status.installed || status.downloading;
    $('speechDownload').textContent = status.error ? 'Reintentar' : 'Descargar';
    $('speechCancel').hidden = $('speechProgress').hidden = !status.downloading;
    $('speechProgress').value = status.received / status.total;
    $('speechRemove').hidden = !status.installed;
  }
  document.addEventListener('DOMContentLoaded', () => {
    if (!$('speechSettings')) return;
    listeners.add(showSettings);
    $('speechConfigure').addEventListener('click', () => globalThis.SpeechOptions?.open());
    $('speechRepeat').addEventListener('click', () => void globalThis.SpeechSetup?.repeat());
    $('speechDownload').addEventListener('click', () => install());
    $('speechCancel').addEventListener('click', () => attempt('cancel'));
    $('speechRemove').addEventListener('click', async () => {
      if (!await QP.confirmAction({title:'¿Borrar el reconocimiento de voz?', message:'Dejarás de poder dictar y transcribir notas de voz en este equipo hasta que lo descargues otra vez.', confirmLabel:'Borrar', danger:true})) return;
      stopWorker();
      await attempt('remove');
    });
    const load = () => { if (QP.currentPage === 'settings') void refresh().catch(() => { $('speechState').textContent = 'No se pudo consultar el estado.'; }); };
    QP.on('view_changed', load);
    load();
  });

  return {ensureReady, prepare, transcribe, remember, addToPlayer, messageAction, refresh, install, options, setOption, reference, saveReference, clearReference,
    languages, qualityNames, recommended, megabytes, openMicrophone, completeSetup,
    get setupKnown() { return stored(setupKey) !== null; }, get needsSetup() { return stored(setupKey) === 'pending'; },
    cancel:() => attempt('cancel'), subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
    get status() { return status; }, get engine() { return engine; }, get problem() { return problem; }, get loaded() { return !!engine; }};
})();
