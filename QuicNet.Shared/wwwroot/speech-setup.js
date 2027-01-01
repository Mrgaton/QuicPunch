/* Configuración inicial del dictado (micrófono, idioma y modelo), que se abre la primera vez que se pulsa un
   micrófono de voz a texto, y el selector de micrófono que comparte con el panel de opciones (speech-options.js). */
globalThis.SpeechSetup = (() => {
  let pending = null;

  const help = text => QP.el('small', 'speech-help', text);
  function field(id, label, control, ...more) {
    const box = QP.el('div', 'speech-field'), title = QP.el('label', '', label);
    control.id = id; title.htmlFor = id;
    box.append(title, control, ...more);
    return box;
  }

  /** Selector de micrófono con prueba de nivel. No guarda nada: avisa de lo elegido con `onChange`.
      Donde el sistema no enumera micrófonos queda solo el predeterminado, y se explica. */
  function microphonePicker(id, onChange) {
    const saved = SpeechText.options();
    let chosen = {id:saved.microphone || '', name:saved.microphoneName || ''};
    let stream = null, stopMeter = null, token = 0, testing = false;
    const list = QP.el('select', 'select'), test = QP.button('Probar micrófono', ''), meter = QP.el('canvas', 'voice-level'), state = help('');
    const node = QP.el('div', 'speech-field speech-mic set-scope'), choice = QP.el('div', 'speech-block'), row = QP.el('div', 'speech-mic-test');
    const title = QP.el('label', '', 'Micrófono');
    list.id = id; title.htmlFor = id;
    meter.setAttribute('aria-hidden', 'true'); state.setAttribute('role', 'status');
    choice.append(title, list);
    row.append(test, meter);
    node.append(choice, row, state);

    function say(text, error = false) {
      state.textContent = text;
      state.classList.toggle('is-error', error);
    }
    /** El desplegable se apaga cuando no hay nada que elegir; la prueba sigue disponible para reintentar. */
    function block(reason, explanation) {
      list.disabled = !!reason;
      QP.setUnavailable(choice, reason, explanation);
    }
    /** El identificador puede cambiar entre sesiones; el nombre permite reconocer el mismo aparato.
        `known`: el sistema ya deja ver los micrófonos; sin permiso no se puede decir que falte el elegido. */
    function fill(devices, known = false) {
      const entries = devices.map((device, index) => ({id:device.deviceId, name:device.label || `Micrófono ${index + 1}`}));
      list.replaceChildren(new Option('Predeterminado del sistema', ''), ...entries.map(entry => new Option(entry.name, entry.id)));
      let match = entries.find(entry => entry.id === chosen.id);
      if (!match && chosen.id) match = chosen.name && entries.find(entry => entry.name === chosen.name);
      if (match) { chosen = {id:match.id, name:match.name}; onChange?.(chosen, false); }
      else if (chosen.id) list.add(new Option(`${chosen.name || 'Micrófono elegido'}${known ? ' (no disponible)' : ''}`, chosen.id));
      list.value = chosen.id;
    }
    async function refresh() {
      let inputs = [];
      try {
        inputs = (await navigator.mediaDevices.enumerateDevices()).filter(device => device.kind === 'audioinput' && device.deviceId);
      } catch { /* Sin la lista solo queda el predeterminado. */ }
      // «default» y «communications» repiten lo que ya ofrece el predeterminado.
      const devices = inputs.filter(device => !['default', 'communications'].includes(device.deviceId));
      fill(devices, inputs.length > 0);
      return devices.length > 0;
    }

    function stop() {
      token++; testing = false;
      stopMeter?.(); stopMeter = null;
      stream?.getTracks().forEach(track => track.stop()); stream = null;
      test.textContent = 'Probar micrófono';
      say('');
    }
    async function start() {
      stop();
      if (!navigator.mediaDevices?.getUserMedia) {
        test.disabled = true; meter.hidden = true;
        block('Sin acceso al micrófono', 'Este equipo no permite usar el micrófono aquí.');
        return;
      }
      const current = token;
      testing = true;
      test.textContent = 'Detener prueba';
      say('Abriendo el micrófono…');
      try {
        const opened = await SpeechText.openMicrophone(chosen);
        if (current !== token) { opened.stream.getTracks().forEach(track => track.stop()); return; }
        stream = opened.stream;
        try { stopMeter = drawMicrophoneLevel(stream, meter); } catch { /* El nivel es solo una ayuda visual. */ }
        const listed = await refresh();
        if (current !== token) return;
        block(listed ? '' : 'Se usa el del sistema', 'Este equipo no deja elegir micrófono desde QuicNet: cámbialo en los ajustes de sonido del sistema.');
        say(opened.fallback ? 'El micrófono elegido no está disponible; se está probando el predeterminado del sistema.'
          : 'Habla: las barras deben moverse. Esta prueba no se guarda.');
      } catch (error) {
        if (current !== token) return;
        stop();
        if (error.name === 'NotFoundError') block('Sin micrófono', 'Conecta un micrófono y pulsa «Probar micrófono».');
        say(microphoneProblem(error), true);
      }
    }
    test.type = 'button';
    test.addEventListener('click', () => { if (testing) stop(); else void start(); });
    list.addEventListener('change', () => {
      chosen = {id:list.value, name:list.value ? list.selectedOptions[0].textContent.replace(/ \(no disponible\)$/, '') : ''};
      onChange?.(chosen, true);
      if (testing) void start();
    });
    const changed = () => void refresh();
    navigator.mediaDevices?.addEventListener?.('devicechange', changed);
    fill([]);
    void refresh();
    return {node, start, stop, get chosen() { return chosen; },
      close() { stop(); navigator.mediaDevices?.removeEventListener?.('devicechange', changed); }};
  }

  /** Devuelve si hay que seguir dictando. No se cierra al pulsar fuera, con Escape ni con «atrás»: solo con sus botones.
      `again` es el repaso pedido desde Ajustes: al confirmar solo guarda, y al cancelar queda lo que había. */
  function open(again = false) {
    return new Promise(resolve => {
      const opener = document.activeElement, current = SpeechText.options();
      let waiting = false, downloading = false, ours = false, failure = '', proceed = false, decided = false;
      const box = QP.el('dialog', 'speech-options speech-setup');
      box.setAttribute('aria-labelledby', 'speechSetupTitle');
      box.setAttribute('aria-describedby', 'speechSetupIntro');
      box.setAttribute('closedby', 'none');
      const title = QP.el('h2', '', 'Configura el dictado'); title.id = 'speechSetupTitle';
      const intro = QP.el('p', 'speech-setup-intro', `${again ? 'Revisa cómo quieres dictar.' : 'Es la primera vez que dictas.'} La voz se convierte en texto en este equipo: el audio no se envía a ningún servidor.`);
      intro.id = 'speechSetupIntro';

      const microphone = microphonePicker('speechSetupMicrophone');
      const language = QP.el('select', 'select');
      for (const [code, label] of SpeechText.languages) language.append(new Option(label, code));
      language.value = current.language;
      const quality = QP.el('select', 'select'), state = help(''), progress = QP.el('progress');
      state.setAttribute('role', 'status');
      progress.max = 1; progress.setAttribute('aria-label', 'Descarga del modelo de voz');
      const later = help('La tarjeta gráfica, la pausa y la puntuación se cambian después en Ajustes o manteniendo pulsado el micrófono.');

      const warning = QP.el('p', 'speech-setup-warning');
      warning.setAttribute('role', 'alert');
      const leave = again ? 'Cancelar sin cambios' : 'Cancelar sin configurar';
      const cancel = QP.button(leave, '', () => {
        if (ours && SpeechText.status?.downloading) void SpeechText.cancel();
        finish(false, false);
      });
      const background = QP.button('Seguir en segundo plano', '', () => finish(false, true));
      const confirm = QP.button(again ? 'Guardar' : 'Empezar a dictar', 'primary', () => void accept());
      const actions = QP.el('div', 'dialog-actions'), footer = QP.el('div', 'speech-setup-footer');
      actions.append(cancel, background, confirm);
      footer.append(warning, actions);
      box.append(title, intro, microphone.node,
        field('speechSetupLanguage', 'Idioma que hablas', language, help('Limita las letras que puede escribir. El modelo reconoce el idioma por el audio.')),
        field('speechSetupQuality', 'Modelo de reconocimiento', quality, state, progress),
        later, footer);

      function finish(ready, save) {
        if (decided) return;
        decided = true; proceed = ready;
        if (save) SpeechText.completeSetup({language:language.value, microphone:microphone.chosen.id, microphoneName:microphone.chosen.name});
        box.close();
      }
      const inUse = status => status.installed && status.quality === quality.value;
      async function accept() {
        const status = SpeechText.status, wanted = quality.value;
        if (!status) return;
        failure = '';
        if (inUse(status) && !status.downloading) { finish(true, true); return; }
        waiting = true;
        microphone.stop(); // Una descarga larga no debe dejar el micrófono encendido.
        if (status.downloading) { show(); return; }
        ours = true;
        show();
        await SpeechText.install(wanted);
        const now = SpeechText.status;
        if (!decided && waiting && !now.downloading && !inUse(now)) {
          waiting = ours = false;
          if (!now.error) failure = 'No se pudo iniciar la descarga. Comprueba la conexión y vuelve a intentarlo.';
          show();
        }
      }

      function show() {
        const status = SpeechText.status;
        if (decided || !status) return;
        const entries = status.qualities || [];
        if (!quality.options.length) {
          for (const [id, label] of Object.entries(SpeechText.qualityNames)) {
            const size = entries.find(entry => entry.id === id)?.size;
            quality.append(new Option(size ? `${label} · ${SpeechText.megabytes(size)}` : label, id));
          }
          quality.value = status.target || status.quality || SpeechText.recommended;
        }
        if (status.downloading) quality.value = status.target;
        // La descarga que se esperaba ha terminado: bien, con error o cancelada desde otro sitio.
        const ended = downloading && !status.downloading;
        downloading = status.downloading;
        if (waiting && inUse(status) && !status.downloading) { finish(true, true); return; }
        if (ended) waiting = ours = false;

        const chosen = entries.find(entry => entry.id === quality.value);
        const size = SpeechText.megabytes(chosen?.size ?? status.total);
        const stored = inUse(status) || chosen?.installed;
        quality.disabled = status.downloading;
        progress.hidden = !status.downloading;
        progress.value = status.total ? status.received / status.total : 0;
        const error = failure || (!status.downloading && status.error) || '';
        state.classList.toggle('is-error', !!error);
        state.textContent = error || (status.downloading ? `Descargando ${SpeechText.megabytes(status.received)} de ${SpeechText.megabytes(status.total)}`
          : stored ? 'Ya descargado. Funciona sin conexión.'
          : `Descarga única de ${size} desde Hugging Face y jsDelivr. Puedes borrarla en Ajustes.`);
        confirm.disabled = waiting;
        confirm.textContent = waiting ? 'Descargando…' : status.downloading ? `${again ? 'Guardar' : 'Dictar'} al terminar la descarga`
          : stored ? again ? 'Guardar' : 'Empezar a dictar'
          : error ? `Reintentar la descarga (${size})` : `Descargar ${size} y ${again ? 'guardar' : 'dictar'}`;
        background.hidden = !(waiting && status.downloading);
      }
      quality.addEventListener('change', () => { failure = ''; show(); });

      // Quien intenta salir sin decidir recibe una explicación en lugar de perder el diálogo.
      function insist() {
        warning.textContent = `Para salir, elige «${leave}» o termina la configuración.`;
        box.classList.remove('is-insisting');
        void box.offsetWidth; // Reinicia la animación.
        box.classList.add('is-insisting');
      }
      // Otro aviso puede abrirse encima: entonces las teclas y «atrás» son suyos.
      const topmost = () => [...document.querySelectorAll('dialog[open]')].at(-1) === box;
      const escape = event => {
        if (event.key !== 'Escape' || !topmost()) return;
        event.preventDefault(); event.stopImmediatePropagation();
        insist();
      };
      document.addEventListener('keydown', escape, true);
      box.addEventListener('cancel', event => { event.preventDefault(); insist(); });
      box.addEventListener('click', event => {
        if (event.target !== box) return;
        const bounds = box.getBoundingClientRect();
        if (event.clientX < bounds.left || event.clientX > bounds.right || event.clientY < bounds.top || event.clientY > bounds.bottom) insist();
      });
      // El botón «atrás» de Android cierra los diálogos; este se queda.
      const back = QP.dismissWorkflowDialog;
      const stay = () => {
        if (!topmost()) return back?.() ?? false;
        insist();
        return true;
      };
      QP.dismissWorkflowDialog = stay;

      const unsubscribe = SpeechText.subscribe(show);
      box.addEventListener('close', () => {
        // Algunos navegadores cierran al repetir Escape aunque se haya rechazado.
        if (!decided) { box.showModal(); insist(); return; }
        unsubscribe(); microphone.close();
        document.removeEventListener('keydown', escape, true);
        if (QP.dismissWorkflowDialog === stay) QP.dismissWorkflowDialog = back;
        box.remove();
        if (opener?.isConnected) opener.focus({preventScroll:true});
        resolve(proceed);
      });
      document.body.append(box);
      box.showModal();
      show();
      box.querySelector('select').focus({preventScroll:true});
      void microphone.start();
    });
  }

  /** Antes de dictar: la primera vez pide la configuración; después solo comprueba que el modelo está. */
  async function ensure() {
    if (pending) return pending;
    if (!SpeechText.setupKnown || SpeechText.needsSetup) {
      try { await SpeechText.refresh(); } catch (error) { QP.toast(error.message, 'warn'); return false; }
    }
    if (!SpeechText.needsSetup) return SpeechText.ensureReady();
    return pending ??= open().finally(() => { pending = null; });
  }

  async function repeat() {
    if (!pending) {
      try { await SpeechText.refresh(); } catch (error) { QP.toast(error.message, 'warn'); return false; }
    }
    return pending ??= open(true).finally(() => { pending = null; });
  }

  return {ensure, repeat, microphonePicker};
})();
