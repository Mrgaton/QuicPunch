// Microphone and speaker selection, and the outgoing call tone.
// roomState fields: audioDeviceFeedback (written), voiceStateRevision (written), voiceState.
(globalThis.QuicNetMedia ??= {}).createCallDevices = function({
  roomState, renderVoice, activeCallsList, refreshVoice
}) {
  let deviceListRevision = 0;
  const deviceRows = {
    input: {id:'micSelect', key:'currentInput', revision:0},
    output: {id:'speakerSelect', key:'currentOutput', revision:0}
  };
  function confirmDevice(row, value) {
    const field = document.getElementById(row.id);
    if (!field || !value) return;
    row.confirmed = value;
    if (![...field.options].some(option => option.value === value)) {
      if (!field.options.length) return;
      const missing = new Option('Dispositivo desconectado', value);
      missing.disabled = true;
      field.add(missing);
      const feedback = document.getElementById(row.id + 'Status');
      feedback.dataset.error = 'true';
      feedback.textContent = 'El dispositivo ya no aparece. Elige otro o vuelve al predeterminado.';
    }
    field.value = value;
  }
  async function loadAudioDevices() {
    const revision = ++deviceListRevision;
    const pending = Object.entries(deviceRows).map(([type,row]) => [type,row,row.revision]);
    try {
      const res = await QP.api('/api/voice/devices', {signal:AbortSignal.timeout(6000)});
      if (!res || revision !== deviceListRevision) return;
      for (const [type,row,request] of pending) {
        const field = document.getElementById(row.id);
        const devices = res[type + 's'];
        if (!field || !Array.isArray(devices) || switching.has(type) || request !== row.revision) continue;
        field.replaceChildren(...devices.map(d => new Option(d.id === 'default' ? 'Predeterminado del sistema' : d.name,d.id)));
        confirmDevice(row,res[row.key] || 'default');
        field.disabled = !field.options.length;
        QP.setUnavailable(field.closest('.set-row'), field.options.length ? '' : 'No se ha encontrado ningún dispositivo',
          'Conecta uno y vuelve a abrir esta pantalla.');
      }
      roomState.audioDeviceFeedback = '';
    } catch (e) {
      if (revision === deviceListRevision) roomState.audioDeviceFeedback = 'No se pudieron consultar los dispositivos: ' + e.message;
    } finally { if (revision === deviceListRevision) renderVoice(); }
  }

  async function updateOutgoingTone(change) {
    const toggle = document.getElementById('outgoingToneEnabled');
    const preview = document.getElementById('outgoingTonePreview');
    if (!toggle || !preview) return;
    let enabled = toggle.dataset.saved === 'true';
    toggle.disabled = preview.disabled = true;
    QP.setText('outgoingToneStatus', change?.preview ? 'Reproduciendo la muestra…' : change ? 'Guardando…' : 'Cargando preferencia…');
    try {
      const state = await QP.api('/api/voice/outgoing-tone', change ? {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(change)
      } : undefined);
      if (typeof state?.enabled !== 'boolean') throw new Error('La preferencia no está disponible.');
      enabled = state.enabled;
      toggle.dataset.saved = String(enabled);
      QP.setText('outgoingToneStatus', change?.preview ? (state.played ? 'Muestra finalizada.' : 'La muestra está disponible fuera de una llamada.') : change ? 'Preferencia guardada.' : '');
    } catch (error) { QP.setText('outgoingToneStatus', error.message); }
    finally {
      toggle.checked = enabled;
      toggle.disabled = preview.disabled = toggle.dataset.saved === undefined;
    }
  }

  const switching = new Set();
  async function setDevice(type, deviceId) {
    const test = type === 'test-output';
    if (test) type = 'output';
    if (switching.has(type)) return;
    switching.add(type);
    const row = deviceRows[type];
    const revision = ++row.revision;
    roomState.voiceStateRevision++;
    const control = document.getElementById(type === 'input' ? 'micSelect' : 'speakerSelect');
    const feedback = document.getElementById(control.id + 'Status');
    control.disabled = true;
    if (type === 'output') document.getElementById('testSpeakerBtn').disabled = true;
    feedback.textContent = test ? 'Reproduciendo sonido…' : 'Cambiando…';
    feedback.dataset.error = 'false';
    try {
      const result = await QP.api('/api/voice/device', {
        method: 'POST', signal: AbortSignal.timeout(8000),
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ type:test ? 'test-output' : type, deviceId })
      });
      if (test) { feedback.textContent = 'Prueba finalizada. Si no oíste el tono, elige otra salida.'; return; }
      confirmDevice(row,result.deviceId || deviceId);
      roomState.voiceStateRevision++;
      feedback.textContent = roomState.voiceState.isTestLoopback || activeCallsList().length ? 'Dispositivo seleccionado' : 'Selección guardada para la próxima llamada';
      void refreshVoice();
    } catch (e) {
      feedback.dataset.error = 'true';
      feedback.textContent = ['TimeoutError','AbortError'].includes(e.name) ? 'No se pudo confirmar el cambio. Comprueba el dispositivo y vuelve a intentarlo.' : e.message;
      confirmDevice(row,e.details?.deviceId || row.confirmed || roomState.voiceState[row.key + 'Device'] || 'default');
      void QP.api('/api/voice/devices', {signal:AbortSignal.timeout(3000)}).then(data => {
        if (row.revision === revision) confirmDevice(row,data[row.key]);
      }).catch(() => {});
    } finally {
      switching.delete(type);
      if (type === 'output') document.getElementById('testSpeakerBtn').disabled = false;
      control.disabled = !control.options.length;
      renderVoice();
    }
  }

  return { loadAudioDevices, setDevice, updateOutgoingTone, deviceRows, switching, confirmDevice };
};
