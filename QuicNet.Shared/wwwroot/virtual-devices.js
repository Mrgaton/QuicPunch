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
    let revision = -1, session = null, receiver = false, sending = false;
    const media = s => s.camera && s.microphone ? 'la cámara y el micrófono' : s.camera ? 'la cámara' : 'el micrófono';
    function render(status) {
      if (!Number.isInteger(status?.revision) || status.revision <= revision) return;
      revision = status.revision;
      session = status.session;
      open.hidden = !receiver || !!session;
      if (session && picker.open) picker.close();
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
      request.disabled = sending || !peer.value || !(camera.checked || microphone.checked);
    }
    async function send(data) {
      if (sending) return;
      sending = true;
      validate();
      try {
        render(await QP.api(api, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(data)}));
      } catch (error) {
        if (picker.open) help.textContent = error.message;
        else QP.toast(error.message, 'error');
        await refresh();
      } finally { sending = false; validate(); }
    }
    function respond(action) {
      if (session) void send({action, id:session.id});
    }
    open.addEventListener('click', async () => {
      open.disabled = true;
      try {
        const [support, status] = await Promise.all([QP.api(api + '/support'), QP.getStatus()]);
        if (session || !support.receiver) return;
        const peers = QP.trusted(status).slice().sort((a,b) => (a.name || '').localeCompare(b.name || ''));
        peer.replaceChildren(...peers.map(p => new Option(p.name || 'Contacto', p.id)));
        if (!peers.length) peer.add(new Option('Sin contactos disponibles', ''));
        peer.disabled = !peers.length;
        camera.checked = microphone.checked = false;
        camera.disabled = !!support.cameraError;
        microphone.disabled = !!support.microphoneError;
        byId('virtualCameraDetail').textContent = support.cameraError || 'OBS Virtual Camera';
        byId('virtualMicrophoneDetail').textContent = support.microphoneError || 'CABLE Output (VB-CABLE)';
        help.textContent = !peers.length ? 'Añade un contacto de confianza para solicitar acceso.' :
          camera.disabled && microphone.disabled ? 'Vuelve a abrir este selector después de instalar los componentes.' :
          'El otro dispositivo pedirá permiso salvo que te haya marcado como administrador.';
        validate();
        picker.showModal();
      } catch (error) { QP.toast(error.message, 'error'); }
      finally { open.disabled = false; }
    });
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
    QP.api(api + '/support').then(support => {
      receiver = !!support?.receiver;
      open.hidden = !receiver || !!session;
    }).catch(() => {});
  });
})();
