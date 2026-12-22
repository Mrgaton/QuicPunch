// Recovery panel shown when FFmpeg or an encoder is missing.
// roomState fields: pendingScreenStart, nativeCapabilities, screenShareConfig, captureSetupMessage (written),
// nativeCapabilitiesPromise.
(globalThis.QuicNetMedia ??= {}).createCaptureSetup = function({
  roomState, screenEncoderAvailable, continueScreenStart, loadNativeCapabilities, refreshScreenCodecCapabilities
}) {
  const { encoderHardware, screenCodecDefinitions } = QuicNetMedia.callCodecs;

  let captureSetupBusy = '';

  function captureIssue(data) {
    if (!data || data.error) return 'detection';
    if (data.ffmpeg?.nativeCaptureSupported === false) return 'platform';
    if (data.ffmpeg?.installed === false) return 'missing';
    if (data.nativeCaptureAvailable === false || !screenEncoderAvailable()) return 'encoder';
    return roomState.pendingScreenStart?.failure ? 'start' : '';
  }

  function captureAlternative(issue) {
    if (!['encoder', 'start'].includes(issue)) return null;
    const encoders = (roomState.nativeCapabilities?.nativeEncoders || []).filter(encoder => encoder.Available &&
      (encoder.Codec !== roomState.screenShareConfig.codec || encoderHardware(encoder) !== (roomState.screenShareConfig.acceleration !== 'cpu')));
    if (issue === 'start') return encoders.find(encoder => !encoderHardware(encoder) && encoder.Codec === roomState.screenShareConfig.codec) ||
      encoders.find(encoder => !encoderHardware(encoder)) || null;
    return encoders.find(encoder => encoderHardware(encoder) === (roomState.screenShareConfig.acceleration !== 'cpu')) ||
      encoders.find(encoder => encoder.Codec === roomState.screenShareConfig.codec) || encoders[0] || null;
  }

  function renderCaptureSetup() {
    const panel = document.getElementById('ffmpegInstallationGuide');
    if (!panel) return;
    const installation = roomState.nativeCapabilities?.ffmpeg;
    const issue = captureIssue(roomState.nativeCapabilities);
    const previous = panel.contains(document.activeElement) ? document.activeElement.dataset.captureAction || 'heading' : '';
    const linux = installation?.platform === 'linux';
    const instructionsOpen = panel.querySelector('details')?.open ?? !linux;
    const visible = !!(roomState.pendingScreenStart || captureSetupBusy || roomState.captureSetupMessage || (roomState.nativeCapabilities && issue));
    panel.classList.toggle('hidden', !visible);
    panel.replaceChildren();
    if (!visible) return;
    const alternative = captureAlternative(issue);
    const codec = screenCodecDefinitions.find(item => item.name === roomState.screenShareConfig.codec)?.label || roomState.screenShareConfig.codec;
    const [heading, description] = {
      missing: [installation?.incompatibleExecutable ? 'FFmpeg no se puede ejecutar' : 'FFmpeg no detectado', installation?.canInstallForUser
        ? 'Instala FFmpeg en tu cuenta para compartir pantalla. Puedes hacerlo sin permisos de administrador.'
        : installation?.canInstallWithWinGet
          ? 'WinGet lo instala para tu usuario. QuicNet comprobará el resultado automáticamente.'
          : `Sigue la guía para instalar FFmpeg en el equipo que ejecuta QuicNet (${installation?.system || 'sistema local'}).`],
      platform: ['Captura de pantalla no disponible en esta sesión', installation?.platform === 'linux'
        ? (installation.captureError ? installation.captureError + ' También puedes compartir desde una sesión X11.' :
          'Abre QuicNet desde tu sesión de escritorio para compartir pantalla.') : 'Este sistema no ofrece la captura de pantalla que utiliza QuicNet.'],
      detection: ['No se pudo detectar la captura de pantalla', 'Vuelve a consultar el equipo para comprobar FFmpeg y los codificadores disponibles.'],
      encoder: [roomState.nativeCapabilities?.nativeCaptureAvailable === false ? 'No hay codificadores disponibles' :
        `${codec} · ${roomState.screenShareConfig.acceleration === 'cpu' ? 'CPU' : 'GPU'} no disponible`,
        installation?.platform === 'android' ? 'QuicNet comprobó los codificadores del dispositivo.' :
          roomState.screenShareConfig.acceleration === 'gpu' ? 'FFmpeg está disponible. Si actualizas el controlador gráfico, vuelve a detectar los codificadores.' :
            'FFmpeg está disponible. El equipo no ha confirmado un codificador de CPU para este formato.'],
      start: ['No se pudo iniciar la captura', roomState.pendingScreenStart?.failure || 'Vuelve a intentar compartir la pantalla.'],
      '': ['Captura de pantalla disponible', 'QuicNet ha detectado un codificador para el perfil seleccionado.']
    }[issue];
    panel.dataset.captureState = issue || 'ready';
    const title = QP.el('h3', '', heading);
    title.id = 'captureSetupTitle'; title.tabIndex = -1;
    const status = QP.el('p', 'capture-setup-status', captureSetupBusy || roomState.captureSetupMessage);
    status.setAttribute('role', 'status'); status.hidden = !status.textContent;
    const actions = QP.el('div', 'capture-setup-actions');
    const addAction = (key, label, handler, primary = false) => {
      const button = QP.button(label, primary ? 'primary' : '', handler);
      button.dataset.captureAction = key; button.disabled = !!captureSetupBusy;
      actions.append(button);
    };

    if (!issue && roomState.pendingScreenStart) addAction('continue', {
      wayland: 'Abrir selector del escritorio',
      x11: 'Elegir pantalla'
    }[installation?.captureBackend] || 'Elegir pantalla o ventana', () => continueScreenStart(), true);
    if (issue === 'missing' && installation?.canInstallWithWinGet) addAction('install', 'Instalar con WinGet', () => void checkCaptureSetup('winget'), true);
    if (alternative) {
      const name = screenCodecDefinitions.find(item => item.name === alternative.Codec)?.label || alternative.Codec;
      const mode = encoderHardware(alternative) ? 'GPU' : 'CPU';
      addAction('alternative', `Usar ${name} con ${mode}`, () => continueScreenStart(alternative), true);
    }
    if ((issue === 'missing' || issue === 'encoder' && !alternative) && installation?.canInstallForUser)
      addAction('install', 'Instalar FFmpeg para mi usuario', () => void checkCaptureSetup('portable'), true);
    if (['missing', 'encoder', 'start'].includes(issue) && installation?.canChooseExecutable)
      addAction('choose', 'Elegir un FFmpeg existente', () => void checkCaptureSetup('choose'));
    if (issue) addAction('check', 'Volver a detectar', () => void checkCaptureSetup(), !actions.childElementCount);
    panel.append(title, QP.el('p', 'capture-setup-description', description), status);
    if (actions.childElementCount) panel.append(actions);
    if (installation?.installed === false && installation.options?.length && !(linux && issue === 'platform'))
      panel.append(captureInstallGuide(installation, instructionsOpen));
    if (previous) (panel.querySelector(`[data-capture-action="${previous}"]:not(:disabled)`) ||
      panel.querySelector('button.primary:not(:disabled)') || title).focus({ preventScroll: true });
  }

  function captureInstallGuide(installation, open) {
    const guide = QP.el('details', 'capture-install-guide');
    guide.open = open;
    guide.append(QP.el('summary', '', installation.platform === 'linux' ? 'Ver instalación del sistema' : 'Guía y descargas'));
    for (const option of installation.options) {
      const item = QP.el('div', 'capture-install-option');
      item.append(QP.el('h4', '', option.title), QP.el('p', 'inline-help', option.note));
      if (option.command) {
        const command = QP.el('textarea', 'capture-install-command');
        command.value = option.command; command.readOnly = true; command.rows = 3;
        command.setAttribute('aria-label', 'Comando de ' + option.title);
        const copy = QP.button('Copiar comando', '', async () => {
          try { await navigator.clipboard.writeText(option.command); copy.textContent = 'Comando copiado'; }
          catch { command.focus(); command.select(); copy.textContent = 'Comando seleccionado'; }
        });
        item.append(command, copy);
      }
      if (/^https:\/\//.test(option.url || '')) {
        const link = QP.el('a', 'btn', installation.platform === 'windows' ? 'Abrir descargas' : 'Ver paquete o guía');
        link.href = option.url; link.target = '_blank'; link.rel = 'noopener noreferrer';
        item.append(link);
      }
      guide.append(item);
    }
    return guide;
  }

  async function checkCaptureSetup(action) {
    if (captureSetupBusy) return;
    captureSetupBusy = {
      winget: 'WinGet está descargando e instalando FFmpeg…',
      portable: 'Descargando y verificando FFmpeg para tu usuario…',
      choose: 'Elige el archivo FFmpeg en la ventana de QuicNet…'
    }[action] || 'Comprobando FFmpeg y los codificadores…';
    roomState.captureSetupMessage = '';
    renderCaptureSetup();
    try {
      if (action) {
        await QP.api('/api/voice/ffmpeg/' + (action === 'choose' ? 'choose' : 'install'), { method: 'POST' });
        captureSetupBusy = 'Comprobando FFmpeg y los codificadores…';
        renderCaptureSetup();
      }
      if (roomState.nativeCapabilitiesPromise) await roomState.nativeCapabilitiesPromise;
      const capabilities = await loadNativeCapabilities(true);
      if (capabilities.error) throw new Error('No se pudo consultar el equipo.');
      if (roomState.pendingScreenStart) roomState.pendingScreenStart.failure = '';
      roomState.captureSetupMessage = capabilities.ffmpeg?.installed === false ? 'QuicNet sigue sin encontrar FFmpeg.' :
        captureIssue(capabilities) ? 'Detección completada. Revisa las opciones disponibles para compartir.' : 'Detección completada.';
      void refreshScreenCodecCapabilities().catch(() => {});
    } catch (error) {
      roomState.captureSetupMessage = error.details?.message || error.message;
    } finally {
      captureSetupBusy = '';
      renderCaptureSetup();
    }
  }

  return { renderCaptureSetup, checkCaptureSetup, captureIssue };
};
