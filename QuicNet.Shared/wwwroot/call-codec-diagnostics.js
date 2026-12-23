// Who can decode each codec, and the warnings when somebody cannot.
// roomState fields: voiceState.
(globalThis.QuicNetMedia ??= {}).createCodecDiagnostics = function({
  roomState, normalizePeerId, remoteScreenCodecCapabilities, localScreenAllowed, resolvePeerName,
  openScreenSettingsModal, activeScreenStreams, renderMediaSettings
}) {
  const { screenCodecDefinitions, codecMaskBit } = QuicNetMedia.callCodecs;

  const decoderDiagnostics = new Map();
  const decoderWarnings = new Map();

  function codecReceiverState(codecName, target = null) {
    const definition = screenCodecDefinitions.find(d => d.name === codecName);
    const bit = codecMaskBit(definition.id);
    const peers = globalThis.QuicNetNativeVideo?.snapshot.peers ?? [];
    const byId = new Map(peers.map(peer => [normalizePeerId(peer.peerId), peer]));
    const calls = roomState.voiceState.activeCalls?.length ? roomState.voiceState.activeCalls : peers;
    return calls.map(call => {
      const id = normalizePeerId(call.peerId), peer = byId.get(id), reported = remoteScreenCodecCapabilities.get(id);
      const item = peer?.capabilities?.decoders?.find(decoder => decoder.codecId === definition.id);
      const hardwareMask = reported?.decoderHardwarePreferenceMask ?? call.screenDecoderHardwarePreferenceMask;
      const mask = reported?.decoderCodecMask ?? call.screenDecoderCodecMask;
      const receiving = call.screenShareAllowed !== false && localScreenAllowed.get(call.peerId) !== false &&
        (!target || id === normalizePeerId(target));
      return { name: call.peerName || peer?.name || resolvePeerName(id), receiving,
        hardware: item ? item.hardware : hardwareMask == null ? null : !!(hardwareMask & bit),
        software: item ? item.software : mask != null && (reported || call.screenCapabilitiesReceived || mask) && !(mask & bit) ? false : null };
    });
  }

  // How the participants decode a codec: lit when all of them use the GPU, grey when only some do.
  function receptionSummary(rows) {
    const receivers = rows.filter(row => row.receiving !== false);
    const accelerated = receivers.filter(row => row.hardware === true).length;
    const blocked = receivers.filter(row => row.hardware === false && row.software === false);
    if (!receivers.length) return { state: 'pending', text: '—', title: 'Sin receptores' };
    if (blocked.length) return { state: 'blocked', text: blocked.length === 1 ? '1 no puede' : `${blocked.length} no pueden`,
      title: 'No lo puede reproducir: ' + blocked.map(row => row.name).join(', ') };
    if (accelerated === receivers.length) return { state: 'all', text: 'GPU', title: 'Lo reciben con aceleración por GPU' };
    if (receivers.some(row => row.hardware == null)) return { state: 'pending', text: 'Sin datos', title: 'Falta que confirmen cómo lo reciben' };
    return accelerated ? { state: 'some', text: `GPU ${accelerated}/${receivers.length}`, title: `${accelerated} de ${receivers.length} lo reciben con la GPU; el resto, con la CPU` }
      : { state: 'none', text: 'CPU', title: 'Lo reciben con la CPU' };
  }

  // The indicator opens the detail of each person, next to it.
  function codecReception(rows, label, open = false) {
    const summary = receptionSummary(rows);
    const chip = QP.el('button', 'codec-chip', summary.text);
    chip.type = 'button'; chip.dataset.support = summary.state; chip.title = summary.title;
    chip.setAttribute('aria-label', `${label}: ${summary.title}. Ver por persona`);
    const list = QP.el('ul', 'codec-receivers');
    for (const { name, hardware, software, receiving } of rows) {
      const state = hardware === true ? 'GPU' : hardware == null ? 'Sin confirmar' : software === false ? 'No compatible' : 'CPU';
      const item = QP.el('li', '');
      item.append(QP.el('span', '', name), QP.el('span', '', receiving === false ? 'No recibe tu vídeo' : state));
      list.append(item);
    }
    const toggle = value => { list.hidden = !value; chip.setAttribute('aria-expanded', String(value)); };
    chip.disabled = !rows.length;
    chip.addEventListener('click', event => { event.preventDefault(); toggle(list.hidden); });
    toggle(open && rows.length > 0);
    return { chip, list };
  }

  function syncCodecParticipants() {
    const active = new Set((roomState.voiceState.activeCalls || []).map(c => normalizePeerId(c.peerId)));
    for (const id of remoteScreenCodecCapabilities.keys()) if (!active.has(id)) remoteScreenCodecCapabilities.delete(id);
    for (const [key, item] of decoderDiagnostics) if (!active.has(item.peerId)) decoderDiagnostics.delete(key);
    renderMediaSettings();
  }
  function decoderWarningText(item) {
    const name = resolvePeerName(item.peerId), profile = item.codec || '';
    const codec = /^hvc1|^hev1/.test(profile) ? 'H.265 / HEVC' : /^avc1/.test(profile) ? 'H.264' :
      /^vp09/.test(profile) ? 'VP9' : /^av01/.test(profile) ? 'AV1' : profile || 'el códec elegido';
    const reception = /no respondió/i.test(item.reason || '') ? 'no ha confirmado que pueda reproducir' : 'no puede reproducir';
    return item.remote
      ? `${name} ${reception} este perfil de ${codec}. ${roomState.voiceState.isScreenSharing
          ? 'Puedes seguir emitiendo; los demás participantes no se ven afectados.'
          : 'Elige otro códec antes de volver a compartir.'}`
      : `Tu dispositivo no puede reproducir ${codec} de ${name}. La transmisión del emisor continúa.`;
  }
  function updateDecoderWarningForStream(entry) {
    if (!entry?.loadingEl || entry.isLocal) return;
    const warning = decoderWarnings.get('local:' + normalizePeerId(entry.peerId));
    if (warning) {
      entry.loadingEl.textContent = decoderWarningText(warning);
      entry.loadingEl.classList.add('codec-incompatible'); entry.loadingEl.classList.remove('hidden');
    } else if (entry.loadingEl.classList.contains('codec-incompatible')) {
      entry.loadingEl.classList.remove('codec-incompatible'); entry.loadingEl.textContent = 'Conectando vídeo…';
    }
  }
  function renderDecoderWarnings() {
    const host = document.getElementById('screenCompatibilityNotice');
    if (!host) return;
    host.replaceChildren(); host.classList.toggle('hidden', decoderWarnings.size === 0);
    for (const item of decoderWarnings.values()) {
      const text = document.createElement('p'); text.textContent = decoderWarningText(item); host.append(text);
    }
    if (decoderWarnings.size) {
      const button = document.createElement('button'); button.className = 'btn sm'; button.type = 'button'; button.textContent = 'Cambiar códec';
      button.onclick = () => openScreenSettingsModal('video'); host.append(button);
    }
    for (const entry of activeScreenStreams.values()) updateDecoderWarningForStream(entry);
  }
  function clearDecoderWarnings(remote, peerId) {
    for (const [key, item] of decoderWarnings) if (item.remote === remote && (!peerId || normalizePeerId(item.peerId) === normalizePeerId(peerId))) decoderWarnings.delete(key);
    renderDecoderWarnings();
  }
  function recordDecoderDiagnostic(peerId, diagnostic, remote = false) {
    peerId = normalizePeerId(peerId);
    const key = (remote ? 'remote:' : 'local:') + peerId;
    if (decoderDiagnostics.size >= 24 && !decoderDiagnostics.has(key)) decoderDiagnostics.delete(decoderDiagnostics.keys().next().value);
    const item = {...diagnostic, peerId, remote};
    decoderDiagnostics.set(key, item);
    if (item.supported) decoderWarnings.delete(key);
    else {
      if (!decoderWarnings.has(key)) QP.toast?.(decoderWarningText(item), 'warning');
      if (decoderWarnings.size >= 24 && !decoderWarnings.has(key)) decoderWarnings.delete(decoderWarnings.keys().next().value);
      decoderWarnings.set(key, item);
    }
    renderDecoderWarnings(); renderMediaSettings();
  }

  return { codecReceiverState, codecReception, recordDecoderDiagnostic,
    syncCodecParticipants, decoderWarnings, renderDecoderWarnings, decoderDiagnostics, clearDecoderWarnings,
    updateDecoderWarningForStream };
};
