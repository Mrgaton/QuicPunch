(() => {
  'use strict';
  document.addEventListener('DOMContentLoaded', () => {
    const byId = id => document.getElementById(id);
    const open = byId('virtualDeviceOpen');
    if (!open) return;
    const api = '/api/voice/virtual-devices';
    const picker = byId('virtualDevicePicker');
    const consent = byId('virtualDeviceConsent');
    const bar = byId('virtualDeviceBar');
    const stop = byId('virtualDeviceStop');
    const edit = byId('virtualDeviceEdit');
    const peer = byId('virtualDevicePeer');
    const camera = byId('virtualCamera');
    const microphone = byId('virtualMicrophone');
    const help = byId('virtualDeviceHelp');
    const request = byId('virtualDeviceRequest');
    const useDefault = byId('virtualDefault');
    try { useDefault.checked = localStorage.getItem('qp_virtual_default') !== 'off'; } catch {}
    useDefault.onchange = () => { try { localStorage.setItem('qp_virtual_default', useDefault.checked ? 'on' : 'off'); } catch {} };
    const form = byId('virtualDeviceForm');
    const recheck = byId('virtualDeviceRecheck');
    const rdpTrial = byId('virtualRdpTrial');
    const installers = {
      obs: { name:'OBS Studio', message:'WinGet instalará OBS Studio en este PC para crear la cámara virtual. Windows puede pedirte permisos de administrador.' },
      ffmpeg: { name:'FFmpeg', message:'WinGet instalará FFmpeg para tu usuario de Windows. QuicNet lo necesita para recibir el vídeo.' },
      vbcable: { name:'VB-CABLE', message:'QuicNet descargará y verificará el controlador oficial de VB-Audio. Windows puede cambiar tus dispositivos de sonido. QuicNet guardará la selección para restaurarla al terminar. Autoriza el instalador de Windows, pulsa «Install Driver» y reinicia el PC al terminar. VB-CABLE se financia con donaciones en www.vb-cable.com.' }
    };
    let installing = null;
    // Platform support comes with the page. A failed driver probe must not hide the control.
    const receiver = window.__qp_capabilities?.capabilities?.virtualDevices?.available === true;
    let revision = -1, session = null, sending = false, editing = null;
    const receiving = () => session?.phase === 'active' && !session.incoming;
    function updateMicrophone(button) {
      const current = session?.incoming && session.microphone && !session.camera && session.peerId === button.dataset.sendMicrophone;
      button.hidden = !!session && (!current || session.phase === 'pending');
      const label = button.querySelector('span') || button;
      label.textContent = current ? 'Dejar de enviar mi micrófono' : 'Enviar mi micrófono al PC';
    }
    QP.bindMicrophoneOffer = (button, peerId) => {
      button.dataset.sendMicrophone = peerId;
      updateMicrophone(button);
      button.addEventListener('click', async () => {
        if (session) {
          if (session.incoming && session.microphone && !session.camera && session.peerId === peerId) respond('stop');
          return;
        }
        if (await QP.adminGuard.ensure(peerId, 'microphone.lend') && !session) await send({action:'share-microphone', peerId});
      });
    };
    QP.updateVirtualDeviceAction = button => {
      const current = receiving() && session.peerId === button.dataset.peerId;
      button.hidden = !receiver || (!!session && !current);
      button.querySelector('span').textContent = current ? 'Configurar cámara y micrófono' : 'Usar su cámara o micrófono';
    };
    open.hidden = !receiver;
    const media = s => s.camera && s.microphone ? 'la cámara y el micrófono' : s.camera ? 'la cámara' : 'el micrófono';
    const preview = byId('virtualPreview'), level = byId('virtualLevel');
    let previewRequest;
    function updatePreview() {
      previewRequest?.abort();
      preview.hidden = level.hidden = true;
      level.value = 0;
      preview.getContext('2d').clearRect(0,0,160,90);
      if (document.hidden || session?.phase !== 'active' || session.incoming) return;
      const {id, camera, microphone} = session;
      level.hidden = !microphone;
      previewRequest = new AbortController();
      const {signal} = previewRequest;
      function clearPreview() {
        level.value = 0;
        preview.hidden = true;
        preview.getContext('2d').clearRect(0,0,160,90);
      }
      async function read() {
        if (signal.aborted) return;
        try {
          const response = await fetch(api + '/preview?session=' + encodeURIComponent(id), {
            cache:'no-store', signal:AbortSignal.any([signal,AbortSignal.timeout(2500)])
          });
          if (signal.aborted) return;
          if (!response.ok || response.status === 204) {
            clearPreview();
            if (response.status === 403 || response.status === 401) previewRequest.abort();
            return;
          }
          const data = await response.arrayBuffer();
          if (signal.aborted) return;
          if (data.byteLength !== 1 && data.byteLength !== 57601) return clearPreview();
          level.value = new Uint8Array(data)[0];
          if (camera && data.byteLength > 1) {
            preview.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(data,1),160,90),0,0);
            preview.hidden = false;
          }
        } catch { if (!signal.aborted) clearPreview(); }
        finally { if (!signal.aborted) setTimeout(read,250); }
      }
      void read();
    }
    function render(status) {
      if (!Number.isInteger(status?.revision) || status.revision <= revision) return;
      revision = status.revision;
      const temporaryMicrophone = session?.defaultMicrophone === true && !session.incoming;
      const wasActive = session?.phase === 'active' && session.id === status.session?.id;
      session = status.session;
      for (const button of document.querySelectorAll('[data-send-microphone]')) updateMicrophone(button);
      updatePreview();
      open.hidden = !receiver || (!!session && !receiving());
      edit.hidden = !receiving();
      for (const action of document.querySelectorAll('.voice-person-menu[open] [aria-controls="virtualDevicePicker"]'))
        QP.updateVirtualDeviceAction(action);
      if (picker.open && (editing ? editing.id !== session?.id : !!session)) {
        picker.close();
        // The settings overlay makes the session bar inert until it closes.
        if (!session?.incoming && open.closest('.modal-backdrop:not(.hidden)')) byId('closeScreenModalBtn').click();
      }
      const pending = session?.phase === 'pending';
      if (!pending && consent.open) consent.close();
      bar.hidden = !session || pending;
      if (!session) {
        if (status.message) QP.toast(status.message, 'error');
        else if (temporaryMicrophone && !sending) QP.toast('Ha terminado el uso temporal del micrófono en Windows.', 'success');
        return;
      }
      const s = session;
      if (pending) {
        byId('virtualConsentTitle').textContent = s.incoming ? 'Compartir dispositivos' : 'Recibir micrófono';
        byId('virtualDeviceAccept').textContent = s.incoming ? 'Compartir' : 'Recibir';
        byId('virtualConsentCopy').textContent = s.incoming ? s.peerName + ' quiere usar ' + media(s) +
          ' de este dispositivo en aplicaciones de su PC. Puedes detener el acceso en cualquier momento.' :
          s.peerName + ' quiere enviar su micrófono a este PC. Las aplicaciones que usen CABLE Output podrán oírlo.';
        if (!consent.open) consent.showModal();
        return;
      }
      const active = s.phase === 'active';
      if (active && !wasActive && s.incoming && s.microphone && !s.camera)
        QP.toast('Compartes el micrófono con ' + s.peerName + '. Silenciar la llamada no detiene este envío.', 'info');
      bar.dataset.sharing = String(s.incoming);
      byId('virtualDeviceState').textContent = active
        ? (s.incoming ? 'Compartiendo con ' : 'Recibiendo de ') + s.peerName
        : s.incoming && s.automatic ? 'Acceso automático de ' + s.peerName
        : ({connecting:'Conectando con ', waiting:'Esperando a ', starting:'Preparando dispositivos con '})[s.phase] + s.peerName;
      byId('virtualDeviceDetail').textContent = s.incoming
        ? (active ? ('Acceso a ' + media(s)).replace('a el ', 'al ') :
          s.phase === 'waiting' ? 'Esperando a que el PC acepte tu micrófono.' : 'Preparando ' + media(s) + '…')
        : active ? [s.camera && 'OBS Virtual Camera',
          s.microphone && ('CABLE Output' + (s.defaultMicrophone ? ' (micrófono predeterminado de Windows)' : ''))].filter(Boolean).join(' · ')
        : s.phase === 'waiting' ? 'Solicitud para usar ' + media(s) + '. En Android, abre QuicNet y permite el acceso si el sistema lo pide.'
        : 'Solicitud para usar ' + media(s) + '.';
      stop.textContent = active || s.incoming ? 'Detener' : 'Cancelar';
    }
    function validate() {
      rdpTrial.disabled = sending || !!installing || recheck.disabled;
      rdpTrial.setAttribute('aria-busy', String(installing === 'rdp'));
      byId('virtualDefaultRow').hidden = !microphone.checked || byId('virtualDefaultRow').dataset.available === 'false';
      const summary = byId('virtualSourceSummary');
      summary.hidden = !editing;
      summary.textContent = editing?.peerName || '';
      byId('virtualDeviceIntro').hidden = !editing;
      const selected = microphone.checked || camera.checked;
      if (editing) {
        request.textContent = selected ? 'Aplicar cambios' : 'Detener';
        request.disabled = sending || !!installing || editing.id !== session?.id ||
          (editing.camera === camera.checked && editing.microphone === microphone.checked &&
            (!microphone.checked || editing.useDefault === useDefault.checked));
      } else {
        request.textContent = 'Solicitar acceso';
        request.disabled = sending || !!installing || !peer.value || !selected;
      }
      stop.disabled = edit.disabled = sending;
      byId('virtualDeviceCancel').textContent = installing ? 'Cerrar' : 'Cancelar';
      for (const button of form.querySelectorAll('.virtual-install')) {
        const busy = !!installing && button.dataset.component === installing;
        button.disabled = sending || !!installing;
        button.setAttribute('aria-busy', String(busy));
        button.querySelector('span').textContent = busy ? 'Instalando…' : 'Instalar';
      }
    }
    function showHelp(message, error = false) {
      help.dataset.error = String(error);
      help.textContent = message;
    }
    function updateDevice(input, error, component, name) {
      input.disabled = !!error;
      if (input.disabled) input.checked = false;
      byId(input.id + 'Detail').textContent = error || name;
      const button = byId(input.id + 'Install');
      button.hidden = !error || !Object.hasOwn(installers, component);
      if (!button.hidden) {
        button.dataset.component = component;
        button.setAttribute('aria-label', 'Instalar ' + installers[component].name);
      } else delete button.dataset.component;
    }
    function applySupport(support) {
      byId('virtualCheckSound').hidden = !support.canOpenSound || !support.microphoneError;
      byId('virtualDefaultRow').dataset.available = String(support.canUseDefault !== false);
      rdpTrial.hidden = support.canTestRdpAudio !== true || !support.microphoneError;
      updateDevice(camera, support.cameraError, support.cameraInstall, 'OBS Virtual Camera');
      updateDevice(microphone, support.microphoneError, support.microphoneInstall, 'CABLE Output (VB-CABLE)');
      const needsManualSetup = (camera.disabled && !support.cameraInstall) ||
        (microphone.disabled && !support.microphoneInstall);
      recheck.hidden = !!installing || !needsManualSetup;
      showHelp(installing ? progressMessage() : peer.options.length === 1 && !peer.value ? 'Añade un contacto de confianza para solicitar acceso.' :
        camera.disabled && microphone.disabled ? '' : 'El otro equipo decide según los permisos que te haya dado. Su sistema puede pedir además los suyos.');
      validate();
    }
    function progressMessage() {
      if (installing === 'rdp') return 'Acepta el aviso de Windows. Espera 5 segundos, desconecta RDP y vuelve a entrar antes de un minuto sin cerrar sesión. La prueba continuará aunque cierres este panel.';
      return installing === 'vbcable' ? 'Autoriza el instalador de VB-Audio y pulsa «Install Driver» cuando se abra. Si cierras esta ventana, el asistente de Windows seguirá abierto.' :
        'WinGet está instalando ' + installers[installing].name + '…';
    }
    async function detect() {
      try {
        applySupport(await QP.api(api + '/support'));
        return true;
      } catch {
        showHelp('No se pudieron comprobar los dispositivos. Vuelve a intentarlo.', true);
        recheck.hidden = false;
        return false;
      }
    }
    async function recheckDevices() {
      if (!picker.open || installing || sending || recheck.disabled) return;
      recheck.disabled = rdpTrial.disabled = true;
      try { await detect(); }
      finally { recheck.disabled = false; validate(); }
    }
    byId('virtualCheckSound').addEventListener('click', async () => {
      try {
        await QP.api(api + '/sound-settings',{method:'POST'});
        showHelp('En Sonido elige tus altavoces y tu micrófono habituales. Vuelve aquí para comprobar el cable.');
        recheck.hidden = false;
      } catch { showHelp('Abre Configuración de Windows → Sistema → Sonido para revisar la entrada y la salida.',true); }
    });
    recheck.addEventListener('click', recheckDevices);
    rdpTrial.addEventListener('click', async () => {
      const confirmed = await QP.confirmAction({
        title:'¿Probar el audio del PC al reconectar?',
        message:'Durante 60 segundos Windows bloqueará la redirección de audio para las conexiones RDP de este PC. Requiere permisos de administrador. Desconecta y vuelve a entrar sin cambiar tu perfil. QuicNet restaurará el ajuste y comprobará si aparece VB-CABLE. No apagues ni reinicies el PC durante la prueba.',
        confirmLabel:'Probar 60 segundos'
      });
      if (!confirmed || !picker.open || rdpTrial.hidden || rdpTrial.disabled) return;
      installing = 'rdp';
      recheck.hidden = true;
      validate();
      showHelp(progressMessage());
      let result;
      try {
        result = await QP.api(api + '/rdp-audio', {method:'POST', headers:{'Content-Type':'application/json'},
          body:JSON.stringify({confirmed:true})});
      } catch (error) {
        result = {success:false, message:error.details?.message || 'No se pudo verificar el resultado. Comprueba el audio de RDP en Windows.'};
      } finally { installing = null; }
      if (picker.open) {
        await detect();
        showHelp(result.message, !result.success);
      } else QP.toast(result.message, result.success ? 'success' : 'error');
      validate();
    });
    // RDP can replace the whole audio inventory while the dialog stays open.
    navigator.mediaDevices?.addEventListener?.('devicechange', recheckDevices);
    window.addEventListener('focus', () => {
      if (microphone.disabled && !recheck.hidden) void recheckDevices();
    });
    for (const button of form.querySelectorAll('.virtual-install')) {
      button.addEventListener('click', async () => {
        const component = button.dataset.component;
        const {name, message} = installers[component];
        const confirmed = await QP.confirmAction({
          title:'¿Instalar ' + name + '?', message, confirmLabel:component === 'vbcable' ? 'Abrir instalador' : 'Instalar'
        });
        if (!confirmed || !picker.open || installing || sending || button.dataset.component !== component) return;
        installing = component;
        recheck.hidden = true;
        validate();
        showHelp(progressMessage());
        let result;
        try {
          result = await QuicNetExternal.post(api + '/install', {component, confirmed:true}) ||
            {success:false, message:'No se ha instalado nada.'};
        } catch (error) {
          result = {success:false, message:error.details?.message || error.message};
        }
        installing = null;
        if (picker.open && await detect()) {
          showHelp(result.message, !result.success);
          if (!result.success) recheck.hidden = false;
          if (button.hidden) {
            const input = component === 'vbcable' ? microphone : camera;
            if (!input.disabled) input.focus();
          }
        } else if (!picker.open) QP.toast(result.message, result.success ? 'success' : 'error');
        validate();
      });
    }
    const post = data => QP.api(api, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(data)});
    async function send(data, replaceId = null) {
      if (sending) return;
      sending = true;
      validate();
      try {
        if (replaceId) {
          // A grant belongs to one fixed set of devices. Wait for the old outputs
          // and Windows defaults to be released before requesting fresh consent.
          render(await post({action:'stop', id:replaceId}));
          for (let i = 0; session?.id === replaceId && i < 40; i++) {
            await new Promise(resolve => setTimeout(resolve, 125));
            if (session?.id === replaceId) render(await QP.api(api));
          }
          if (session) throw new Error('No se pudo cambiar la sesión de dispositivos. Comprueba la conexión.');
        }
        render(await post(data));
      } catch (error) {
        if (picker.open) showHelp(error.message, true);
        else QP.toast(error.message, 'error');
        await refresh();
      } finally { sending = false; validate(); }
    }
    function respond(action) {
      if (session) void send({action, id:session.id});
    }
    function sourceOptions(peers) {
      const counts = new Map();
      for (const p of peers) counts.set(p.name,(counts.get(p.name) || 0) + 1);
      return peers.map(p => new Option((p.name || 'Contacto') +
        (counts.get(p.name) > 1 ? ' · ' + p.id.slice(-6) : ''), p.id));
    }
    // Settings shows the form inside its page; every other place opens it as a dialog.
    let pageHost = null;
    QP.embedVirtualDevices = host => {
      if (host === pageHost) return;
      if (picker.open && pageHost) picker.close();
      pageHost = host;
      picker.classList.toggle('in-page', !!host);
      if (host) void QP.openVirtualDevices();
    };
    QP.openVirtualDevices = async (peerId = null) => {
      const current = session;
      if (current && (!receiving() || (peerId && peerId !== current.peerId)))
        return QP.toast('Detén la sesión de dispositivos actual antes de iniciar otra.', 'warning');
      if (!receiver || sending || open.disabled || picker.open) return;
      if (current) peerId = current.peerId;
      else if (peerId && !await QP.adminGuard.ensure(peerId, 'camera', 'microphone')) return;
      const origin = QP.currentPage;
      open.disabled = true;
      try {
        const [support, status] = await Promise.all([QP.api(api + '/support'), QP.getStatus()]);
        const settings = open.closest('.modal-backdrop:not(.hidden)');
        if (session?.id !== current?.id || QP.currentPage !== origin || (!peerId && !settings && origin !== 'settings')) return;
        if (!support.receiver) throw new Error('Los dispositivos virtuales requieren un PC con Windows.');
        const peers = QP.trusted(status).slice().sort((a,b) => (a.name || '').localeCompare(b.name || ''));
        if (peerId && !peers.some(p => p.id === peerId)) {
          QP.toast('Este dispositivo ya no figura entre tus contactos de confianza.', 'error');
          return;
        }
        peer.replaceChildren(...sourceOptions(peers));
        if (peerId) peer.value = peerId;
        else if (peers.length) peer.prepend(new Option('Elegir dispositivo…', '', true, true));
        if (!peers.length) peer.add(new Option('Sin contactos disponibles', ''));
        peer.disabled = !!current || !peers.length;
        editing = current ? {...current, useDefault:current.microphone ? current.defaultMicrophone != null : useDefault.checked} : null;
        picker.toggleAttribute('data-editing', !!current);
        if (editing) useDefault.checked = editing.useDefault;
        camera.checked = !!current?.camera;
        microphone.checked = !!current?.microphone;
        applySupport(support);
        // Settings makes the rest of the app inert. Keep the picker in the active branch.
        if (pageHost && !peerId) {
          const focused = document.activeElement;
          pageHost.append(picker);
          picker.show();
          focused?.focus({preventScroll:true});
          return;
        }
        picker.classList.remove('in-page');
        (settings || document.body).append(picker);
        if (settings) {
          open.disabled = false;
          open.focus({preventScroll:true});
        }
        picker.showModal();
      } catch (error) { QP.toast('No se pudieron consultar los dispositivos. Vuelve a intentarlo. ' + error.message, 'error'); }
      finally { open.disabled = false; }
    };
    open.addEventListener('click', () => QP.openVirtualDevices());
    edit.addEventListener('click', () => QP.openVirtualDevices(session?.peerId));
    picker.addEventListener('close', () => { editing = null; });
    byId('virtualDeviceCancel').addEventListener('click', () => picker.close());
    form.addEventListener('change', validate);
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (request.disabled || (editing && editing.id !== session?.id)) return;
      if (editing && !camera.checked && !microphone.checked) return respond('stop');
      void send({action:'request', peerId:editing?.peerId || peer.value, camera:camera.checked, microphone:microphone.checked,
        ...(microphone.checked && !byId('virtualDefaultRow').hidden && useDefault.checked ? {defaultMicrophone:true} : {})}, editing?.id);
    });
    consent.addEventListener('cancel', event => { event.preventDefault(); respond('deny'); });
    byId('virtualDeviceAccept').addEventListener('click', () => respond('accept'));
    byId('virtualDeviceReject').addEventListener('click', () => respond('deny'));
    stop.addEventListener('click', () => respond('stop'));
    async function refresh() {
      try { render(await QP.api(api)); } catch { /* Reconnect and foreground events retry. */ }
    }
    QP.on('status_updated', snapshot => {
      if (!picker.open || editing || !Array.isArray(snapshot?.peers)) return;
      const peers = QP.trusted(snapshot);
      const previous = peer.value;
      const options = sourceOptions(peers);
      peer.replaceChildren(new Option(peers.length ? 'Elegir dispositivo…' : 'Sin contactos disponibles',''), ...options);
      peer.disabled = !peers.length;
      peer.value = peers.some(p => p.id === previous) ? previous : '';
      validate();
      if (previous && !peer.value) showHelp('El dispositivo elegido ya no está disponible. Selecciona otro.',true);
    });
    QP.on('virtual_devices', render);
    QP.on('ws_status', state => { if (state.connected) void refresh(); });
    document.addEventListener('visibilitychange', () => { updatePreview(); if (!document.hidden) void refresh(); });
    void refresh();
  });
})();
