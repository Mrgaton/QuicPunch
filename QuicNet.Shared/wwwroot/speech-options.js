/* Panel de voz a texto: se abre al mantener pulsado el micrófono (clic derecho en el equipo) y desde Ajustes.
   Las preferencias y el modelo los gestiona speech.js; aquí solo se muestran y se cambian. El selector de
   micrófono es el de la configuración inicial (speech-setup.js). */
globalThis.SpeechOptions = (() => {
  const RATE = 16000, SECONDS = 5;
  const sentences = {
    es:'Hola, esta es mi voz y ahora voy a dictar en español.', en:'Hello, this is my voice and I am going to dictate in English.',
    fr:'Bonjour, voici ma voix et je vais dicter en français.', de:'Hallo, das ist meine Stimme und ich diktiere jetzt auf Deutsch.',
    it:'Ciao, questa è la mia voce e ora detterò in italiano.', pt:'Olá, esta é a minha voz e agora vou ditar em português.'
  };
  let dialog = null;

  function select(entries, value) {
    const node = QP.el('select', 'select');
    for (const [key, label] of entries) node.append(new Option(label, key));
    node.value = String(value);
    return node;
  }
  /** Etiqueta, control y explicación, en ese orden. */
  function field(id, label, control, ...more) {
    const box = QP.el('div', 'speech-field'), title = QP.el('label', '', label);
    control.id = id; title.htmlFor = id;
    box.append(title, control, ...more);
    return box;
  }
  function check(label, name) {
    const box = QP.el('label', 'speech-check'), input = QP.el('input');
    input.type = 'checkbox'; input.checked = SpeechText.options()[name];
    input.addEventListener('change', () => SpeechText.setOption(name, input.checked));
    box.append(input, QP.el('span', '', label));
    return box;
  }
  const help = text => QP.el('small', 'speech-help', text);

  /** Graba unos segundos y guarda la voz sin el silencio del final. */
  async function capture(signal, onSecond) {
    let stream, context;
    try {
      stream = (await SpeechText.openMicrophone()).stream;
      context = new AudioContext({sampleRate:RATE});
      await context.audioWorklet.addModule('/speech-capture.js');
      const blocks = [];
      await new Promise((resolve, reject) => {
        const node = new AudioWorkletNode(context, 'speech-capture', {numberOfOutputs:0, channelCount:1, channelCountMode:'explicit'});
        signal.addEventListener('abort', () => reject(new DOMException('', 'AbortError')), {once:true});
        if (signal.aborted) reject(new DOMException('', 'AbortError'));
        node.port.onmessage = ({data}) => {
          blocks.push(data);
          if (blocks.length % 10 === 0) onSecond(SECONDS - blocks.length / 10);
          if (blocks.length >= SECONDS * 10) resolve();
        };
        context.createMediaStreamSource(stream).connect(node);
      });
      const levels = blocks.map(block => Math.sqrt(block.reduce((sum, sample) => sum + sample * sample, 0) / block.length));
      const loudest = Math.max(...levels);
      // Un chasquido no cuenta: hace falta al menos medio segundo de sonido.
      if (levels.filter(level => level > .01).length < 5) throw new Error('No se ha oído nada. Acércate al micrófono y vuelve a intentarlo.');
      const spoken = levels.findLastIndex(level => level > loudest * .15) + 4;
      const length = Math.min(blocks.length, spoken), pcm = new Float32Array(length * blocks[0].length);
      for (let index = 0; index < length; index++) pcm.set(blocks[index], index * blocks[0].length);
      return pcm;
    } finally {
      stream?.getTracks().forEach(track => track.stop());
      void context?.close();
    }
  }

  function open() {
    if (dialog) return;
    void globalThis.ChatDictation?.finish();
    const opener = document.activeElement, current = SpeechText.options(), closing = new AbortController();
    const box = dialog = QP.el('dialog', 'speech-dialog speech-options');
    box.setAttribute('aria-labelledby', 'speechOptionsTitle');
    const title = QP.el('h2', '', 'Voz a texto'); title.id = 'speechOptionsTitle';
    const head = QP.el('header', 'dialog-head'); head.append(title, QP.closeButton(() => box.close()));

    // Al cambiarlo se guarda; si solo cambia su identificador entre sesiones, también.
    const microphone = SpeechSetup.microphonePicker('speechMicrophone', ({id, name}) => {
      const saved = SpeechText.options();
      if ((saved.microphone || '') !== id) SpeechText.setOption('microphone', id);
      if ((saved.microphoneName || '') !== name) SpeechText.setOption('microphoneName', name);
    });
    const language = select(SpeechText.languages, current.language);
    language.addEventListener('change', () => SpeechText.setOption('language', language.value));

    const sampleState = help(''), record = QP.button('Grabar 5 s', ''), forget = QP.button('Borrar', 'ghost', () => SpeechText.clearReference());
    const sampleActions = QP.el('div', 'speech-actions'); sampleActions.append(record, forget);
    const sample = QP.el('div', 'speech-field set-scope'), sampleBlock = QP.el('div', 'speech-block');
    sampleBlock.append(QP.el('strong', '', 'Tu frase de ejemplo'), sampleState, sampleActions);
    sample.append(sampleBlock);
    // Los avisos emergentes quedarían detrás del diálogo, así que los errores se muestran aquí.
    let recording = false, sampleError = '';
    record.addEventListener('click', async () => {
      recording = true; sampleError = ''; record.disabled = forget.disabled = true;
      sampleState.classList.remove('is-error');
      sampleState.textContent = `Lee en voz alta: «${sentences[SpeechText.options().language] || 'Di una frase completa en tu idioma.'}»`;
      record.textContent = `Grabando… ${SECONDS}`;
      try {
        SpeechText.saveReference(await capture(closing.signal, left => { record.textContent = `Grabando… ${left}`; }));
      } catch (error) {
        if (error.name !== 'AbortError') sampleError = error.name === 'Error' ? error.message : microphoneProblem(error);
      }
      recording = false; show();
    });

    const names = SpeechText.qualityNames;
    const quality = select(Object.entries(names), SpeechText.status?.target || SpeechText.recommended);
    const modelState = help(''), progress = QP.el('progress'), use = QP.button('', 'primary', () => SpeechText.install(quality.value));
    const stop = QP.button('Cancelar descarga', '', () => SpeechText.cancel());
    progress.max = 1; progress.setAttribute('aria-label', 'Descarga del modelo de voz');
    const modelActions = QP.el('div', 'speech-actions'); modelActions.append(use, stop);
    quality.addEventListener('change', show);

    const device = select([['auto', 'Tarjeta gráfica, si se puede'], ['cpu', 'Solo procesador']], current.device);
    device.addEventListener('change', () => { SpeechText.setOption('device', device.value); load(); });
    const deviceState = help('');
    deviceState.setAttribute('role', 'status');
    let loads = 0, testing = false, failure = '';
    async function load() {
      if (!SpeechText.status?.installed) return;
      // Cambiar de opción detiene la carga anterior: solo cuenta la última.
      const current = ++loads;
      testing = true; failure = ''; show();
      let message = '';
      try { await SpeechText.prepare(); } catch (error) { message = error.message; }
      if (current !== loads) return;
      testing = false; failure = message; show();
    }

    const deviceBox = QP.el('div', 'set-scope'), deviceField = field('speechDevice', 'Dónde se ejecuta', device, deviceState);
    deviceBox.append(deviceField);

    const pause = select([['16', 'Corta (1,5 segundos)'], ['30', 'Media (3 segundos)'], ['60', 'Larga (6 segundos)']], current.pause);
    pause.addEventListener('change', () => SpeechText.setOption('pause', Number(pause.value)));

    box.append(head, microphone.node,
      field('speechLanguage', 'Idioma que hablas', language,
        help('Parakeet detecta el idioma por el audio. Este ajuste limita las letras que puede escribir. Para orientar frases cortas, graba una frase de ejemplo en el idioma que vas a usar.')),
      sample,
      field('speechQuality', 'Modelo', quality, modelState, progress, modelActions),
      deviceBox,
      field('speechPause', 'Dar la frase por terminada tras una pausa', pause, help('Con una pausa larga entiende mejor las frases con dudas.')),
      check('Filtrar el ruido del micrófono', 'denoise'),
      check('Escribir puntos, comas y signos', 'punctuation'));

    function show() {
      if (dialog !== box) return;
      const status = SpeechText.status, stored = !!SpeechText.reference();
      if (!recording) {
        sampleState.textContent = sampleError || (stored ? 'Guardada en este equipo. Ayuda a entender las frases cortas en tu idioma.'
          : 'Si una palabra suelta sale en otro idioma, graba una frase: se usará como referencia.');
        sampleState.classList.toggle('is-error', !!sampleError);
        record.textContent = stored ? 'Grabar de nuevo' : 'Grabar 5 s';
        record.disabled = forget.disabled = false;
        forget.hidden = !stored;
        if (!navigator.mediaDevices?.getUserMedia) {
          record.disabled = true;
          QP.setUnavailable(sampleBlock, 'Sin acceso al micrófono', 'Este equipo no permite usar el micrófono aquí.');
        }
      }
      if (!status) { modelState.textContent = 'Consultando…'; progress.hidden = use.hidden = stop.hidden = true; return; }
      if (status.downloading) quality.value = status.target;
      const chosen = status.qualities?.find(entry => entry.id === quality.value);
      const active = status.installed && status.quality === quality.value;
      quality.disabled = status.downloading;
      progress.hidden = stop.hidden = !status.downloading;
      progress.value = status.received / status.total;
      use.hidden = status.downloading || active;
      use.textContent = chosen?.installed ? 'Usar este modelo' : `Descargar ${SpeechText.megabytes(chosen?.size ?? status.total)}`;
      modelState.classList.toggle('is-error', !!status.error);
      modelState.textContent = status.error || (status.downloading ? `Descargando ${SpeechText.megabytes(status.received)} de ${SpeechText.megabytes(status.total)}`
        : active ? 'En uso.' : quality.value === 'light' ? 'Ocupa menos memoria.'
        : status.quality === 'light' ? 'Ahora usas Ligero. Cambia a Completo para mejorar la precisión.'
        : 'Recomendado para mejorar la precisión.');
      deviceState.textContent = failure || (!status.installed ? 'Primero descarga el modelo.' : testing ? 'Cargando el modelo…'
        : SpeechText.engine === 'webgpu' ? 'Ahora usa la tarjeta gráfica.'
        : SpeechText.engine ? (SpeechText.problem ? `Ahora usa el procesador. ${SpeechText.problem}` : 'Ahora usa el procesador.')
        : 'Se comprueba al cargar el modelo.');
      // Sin modelo no hay nada que elegir; si la gráfica no sirve, solo queda el procesador.
      const noGraphics = status.installed && device.value === 'auto' && SpeechText.engine === 'wasm' && !!SpeechText.problem;
      device.disabled = !status.installed || noGraphics;
      QP.setUnavailable(deviceField, !status.installed ? 'Modelo sin descargar' : noGraphics ? 'Sin tarjeta gráfica compatible' : '',
        !status.installed ? 'Descarga el modelo para elegir dónde se ejecuta.' : `${SpeechText.problem} Se usa el procesador.`);
    }
    const unsubscribe = SpeechText.subscribe(show);
    box.addEventListener('close', () => {
      closing.abort(); unsubscribe(); microphone.close(); box.remove(); dialog = null;
      if (opener?.isConnected) opener.focus({preventScroll:true});
    }, {once:true});
    show();
    document.body.append(box);
    box.showModal();
    // Cargar el modelo dice si la tarjeta gráfica sirve en este equipo.
    void SpeechText.refresh().then(load, error => { modelState.textContent = error.message; });
  }

  // El micrófono ofrece estas opciones en lugar de un menú.
  globalThis.QuicMenu?.register('#dictateBtn', () => { open(); return true; });
  return {open};
})();
