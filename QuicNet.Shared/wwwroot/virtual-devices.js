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
    const peer = byId('virtualDevicePeer');
    const camera = byId('virtualCamera');
    const microphone = byId('virtualMicrophone');
    const help = byId('virtualDeviceHelp');
    const request = byId('virtualDeviceRequest');
    const form = byId('virtualDeviceForm');
    const recheck = byId('virtualDeviceRecheck');
    const installers = {
      obs: { name:'OBS Studio', message:'WinGet instalará OBS Studio en este PC para crear la cámara virtual. Windows puede pedirte permisos de administrador.' },
      ffmpeg: { name:'FFmpeg', message:'WinGet instalará FFmpeg para tu usuario de Windows. QuicNet lo necesita para recibir el vídeo.' },
      vbcable: { name:'VB-CABLE', message:'QuicNet descargará y verificará el controlador oficial de VB-Audio. Autoriza el instalador de Windows, pulsa «Install Driver» y reinicia el PC al terminar. VB-CABLE se financia con donaciones en www.vb-cable.com.' }
    };
    let installing = null;
    // Platform support comes with the page. A failed driver probe must not hide the control.
    const receiver = window.__qp_capabilities?.capabilities?.virtualDevices?.available === true;
    let revision = -1, session = null, sending = false;
    open.hidden = !receiver;
    const media = s => s.camera && s.microphone ? 'la cámara y el micrófono' : s.camera ? 'la cámara' : 'el micrófono';
    function render(status) {
      if (!Number.isInteger(status?.revision) || status.revision <= revision) return;
      revision = status.revision;
      session = status.session;
      open.hidden = !receiver || !!session;
      for (const action of document.querySelectorAll('.voice-person-menu[open] [aria-controls="virtualDevicePicker"]'))
        action.hidden = open.hidden;
      if (session && picker.open) {
        picker.close();
        // The settings overlay makes the session bar inert until it closes.
        if (!session.incoming && open.closest('.modal-backdrop:not(.hidden)')) byId('closeScreenModalBtn').click();
      }
      const pending = session?.incoming && session.phase === 'pending';
      if (!pending && consent.open) consent.close();
      bar.hidden = !session || pending;
      if (!session) {
        if (status.message) QP.toast(status.message, 'error');
        return;
      }
      const s = session;
      if (pending) {
        byId('virtualConsentCopy').textContent = s.peerName + ' quiere usar ' + media(s) +
          ' de este dispositivo en aplicaciones de su PC. Puedes detener el acceso en cualquier momento.';
        if (!consent.open) consent.showModal();
        return;
      }
      const active = s.phase === 'active';
      bar.dataset.sharing = String(s.incoming);
      byId('virtualDeviceState').textContent = active
        ? (s.incoming ? 'Compartiendo con ' : 'Recibiendo de ') + s.peerName
        : ({connecting:'Conectando con ', waiting:'Esperando permiso de ', starting:'Preparando dispositivos con '})[s.phase] + s.peerName;
      byId('virtualDeviceDetail').textContent = s.incoming
        ? (s.administrator ? 'Acceso de administrador a ' : 'Acceso a ') + media(s)
        : active ? 'Selecciona ' + [s.camera && 'OBS Virtual Camera', s.microphone && 'CABLE Output'].filter(Boolean).join(' y ') + ' en tu aplicación.'
        : 'Solicitud para usar ' + media(s) + '.';
      stop.textContent = active || s.incoming ? 'Detener' : 'Cancelar';
    }
    function validate() {
      request.disabled = sending || !!installing || !peer.value || !(camera.checked || microphone.checked);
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
      updateDevice(camera, support.cameraError, support.cameraInstall, 'OBS Virtual Camera');
      updateDevice(microphone, support.microphoneError, support.microphoneInstall, 'CABLE Output (VB-CABLE)');
      const needsManualSetup = (camera.disabled && !support.cameraInstall) ||
        (microphone.disabled && !support.microphoneInstall);
      recheck.hidden = !!installing || !needsManualSetup;
      showHelp(installing ? progressMessage() : !peer.value ? 'Añade un contacto de confianza para solicitar acceso.' :
        camera.disabled && microphone.disabled ? '' : 'El otro dispositivo pedirá permiso salvo que te haya marcado como administrador.');
      validate();
    }
    function progressMessage() {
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
    recheck.addEventListener('click', async () => {
      recheck.disabled = true;
      await detect();
      recheck.disabled = false;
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
          result = await QP.api(api + '/install', {method:'POST', headers:{'Content-Type':'application/json'},
            body:JSON.stringify({component, confirmed:true})});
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
    async function send(data) {
      if (sending) return;
      sending = true;
      validate();
      try {
        render(await QP.api(api, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(data)}));
      } catch (error) {
        if (picker.open) showHelp(error.message, true);
        else QP.toast(error.message, 'error');
        await refresh();
      } finally { sending = false; validate(); }
    }
    function respond(action) {
      if (session) void send({action, id:session.id});
    }
    QP.openVirtualDevices = async (peerId = null) => {
      if (!receiver || session || open.disabled || picker.open) return;
      open.disabled = true;
      try {
        const [support, status] = await Promise.all([QP.api(api + '/support'), QP.getStatus()]);
        const settings = open.closest('.modal-backdrop:not(.hidden)');
        if (session || (!peerId && !settings)) return;
        if (!support.receiver) throw new Error('Los dispositivos virtuales requieren un PC con Windows.');
        const peers = QP.trusted(status).slice().sort((a,b) => (a.name || '').localeCompare(b.name || ''));
        if (peerId && !peers.some(p => p.id === peerId)) {
          QP.toast('Este dispositivo ya no figura entre tus contactos de confianza.', 'error');
          return;
        }
        peer.replaceChildren(...peers.map(p => new Option(p.name || 'Contacto', p.id)));
        if (peerId) peer.value = peerId;
        if (!peers.length) peer.add(new Option('Sin contactos disponibles', ''));
        peer.disabled = !peers.length;
        camera.checked = microphone.checked = false;
        applySupport(support);
        // Settings makes the rest of the app inert. Keep the picker in the active branch.
        (settings || byId('view-voice')).append(picker);
        if (settings) {
          open.disabled = false;
          open.focus({preventScroll:true});
        }
        picker.showModal();
      } catch (error) { QP.toast('No se pudieron consultar los dispositivos. Vuelve a intentarlo. ' + error.message, 'error'); }
      finally { open.disabled = false; }
    };
    open.addEventListener('click', () => QP.openVirtualDevices());
    byId('virtualDeviceCancel').addEventListener('click', () => picker.close());
    form.addEventListener('change', validate);
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (!request.disabled) void send({action:'request', peerId:peer.value, camera:camera.checked, microphone:microphone.checked});
    });
    consent.addEventListener('cancel', event => { event.preventDefault(); respond('deny'); });
    byId('virtualDeviceAccept').addEventListener('click', () => respond('accept'));
    byId('virtualDeviceReject').addEventListener('click', () => respond('deny'));
    stop.addEventListener('click', () => respond('stop'));
    async function refresh() {
      try { render(await QP.api(api)); } catch { /* Reconnect and foreground events retry. */ }
    }
    QP.on('virtual_devices', render);
    QP.on('ws_status', state => { if (state.connected) void refresh(); });
    document.addEventListener('visibilitychange', () => { if (!document.hidden) void refresh(); });
    void refresh();
  });
})();
