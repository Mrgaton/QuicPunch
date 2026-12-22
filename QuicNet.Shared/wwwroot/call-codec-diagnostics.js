// Codec picker cards and the warnings about what each participant can decode.
// roomState fields: voiceState, codecPreviewTarget.
(globalThis.QuicNetMedia ??= {}).createCodecDiagnostics = function({
  roomState, normalizePeerId, remoteScreenCodecCapabilities, localScreenAllowed, resolvePeerName,
  openScreenSettingsModal, activeScreenStreams
}) {
  const { screenCodecDefinitions, codecMaskBit } = QuicNetMedia.callCodecs;

  const decoderDiagnostics = new Map();
  const decoderWarnings = new Map();

  let codecPickerSignature = '';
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

  function codecReception(rows) {
    const receivers = rows.filter(row => row.receiving !== false);
    const accelerated = receivers.filter(row => row.hardware === true).length;
    const pending = receivers.some(row => row.hardware == null);
    const badge = QP.el('span', 'codec-reception-badge');
    if (!receivers.length) {
      badge.dataset.support = 'pending';
      badge.textContent = 'Sin receptores';
    } else if (pending) {
      badge.dataset.support = 'pending';
      badge.textContent = `${accelerated}/${receivers.length} por hardware · pendiente`;
    } else {
      badge.dataset.support = accelerated === receivers.length ? 'all' : accelerated ? 'some' : 'none';
      badge.textContent = `${accelerated}/${receivers.length} por hardware`;
    }
    if (!rows.length) return badge;
    const details = QP.el('details', 'codec-receivers');
    const summary = QP.el('summary', '');
    summary.append(badge);
    const list = QP.el('ul', 'codec-receiver-list');
    for (const { name, hardware, software, receiving } of rows) {
      const label = hardware === true ? 'Hardware' : hardware == null ?
        (software === true ? 'Software · hardware pendiente' : 'Pendiente') : software === true ? 'Software' :
          software === false ? 'Sin soporte' : 'Software por confirmar';
      const item = QP.el('li', '');
      item.append(QP.el('span', '', name), QP.el('span', '', receiving === false ? label + ' · fuera del envío' : label));
      list.append(item);
    }
    details.append(summary, list);
    return details;
  }

  function renderCodecCompatibility() {
    const select=document.getElementById('screenCodecSelect'),host=document.getElementById('screenCodecOptions');
    if(!select||!host)return;
    const cards = screenCodecDefinitions.map(({name, label}) => ({ codec: name, label, rows: codecReceiverState(name, roomState.codecPreviewTarget) }));
    const signature = JSON.stringify([cards, select.value, Array.from(select.options, option => [option.value, option.disabled])]);
    if (signature === codecPickerSignature) return;
    codecPickerSignature = signature;
    const focused = document.activeElement;
    const focus = host.contains(focused) ? focused.dataset.value : null;
    const focusedDetails = host.contains(focused) ? focused.closest('.codec-choice')?.dataset.codec : null;
    const expanded = new Set(Array.from(host.querySelectorAll('.codec-receivers[open]'), detail => detail.parentElement.dataset.codec));
    host.replaceChildren();
    for(const { codec, label: name, rows } of cards){
      const card=document.createElement('div');card.className='codec-choice';card.dataset.codec=codec;
      const title=document.createElement('strong');title.textContent=name;
      const reception = codecReception(rows);
      if (expanded.has(codec) && reception.matches('details')) reception.open = true;
      const choices=document.createElement('div');choices.className='codec-processing';choices.setAttribute('role','group');choices.setAttribute('aria-label',name);
      for(const mode of ['gpu','cpu']){
        const value=codec+':'+mode,option=Array.from(select.options).find(o=>o.value===value);
        const button=document.createElement('button');button.type='button';button.className='codec-choice-button';button.dataset.value=value;
        button.disabled=!option||option.disabled;button.setAttribute('aria-pressed',String(select.value===value));
        button.setAttribute('aria-label',name+' · '+mode.toUpperCase());
        button.textContent=mode.toUpperCase()+(select.value===value?' ✓':'');
        button.title=button.disabled?'No hay un codificador disponible en este dispositivo':mode==='gpu'?'Codificar con la GPU de este dispositivo':'Codificar con la CPU de este dispositivo';
        button.addEventListener('click',()=>{select.value=value;select.dispatchEvent(new Event('change',{bubbles:true}));});
        choices.append(button);
      }
      card.classList.toggle('is-selected',select.value.startsWith(codec+':'));
      card.append(title,choices,reception);host.append(card);
    }
    if(focus)host.querySelector(`[data-value="${focus}"]`)?.focus({preventScroll:true});
    else if (focusedDetails) host.querySelector(`[data-codec="${focusedDetails}"] summary`)?.focus({preventScroll:true});
  }
  function initCodecPicker() {
    const host=document.getElementById('screenCodecOptions');if(!host)return;
    host.addEventListener('keydown',event=>{
      if(!['ArrowDown','ArrowUp','ArrowLeft','ArrowRight','Home','End'].includes(event.key))return;
      const items=[...host.querySelectorAll('button:not(:disabled)')],index=items.indexOf(document.activeElement);if(index<0)return;
      event.preventDefault();const backwards=['ArrowUp','ArrowLeft'].includes(event.key);
      items[event.key==='Home'?0:event.key==='End'?items.length-1:(index+(backwards?-1:1)+items.length)%items.length]?.focus();
    });
  }
  function syncCodecParticipants() {
    const active = new Set((roomState.voiceState.activeCalls || []).map(c => normalizePeerId(c.peerId)));
    for (const id of remoteScreenCodecCapabilities.keys()) if (!active.has(id)) remoteScreenCodecCapabilities.delete(id);
    for (const [key, item] of decoderDiagnostics) if (!active.has(item.peerId)) decoderDiagnostics.delete(key);
    renderCodecCompatibility();
  }
  function decoderWarningText(item) {
    const name = resolvePeerName(item.peerId), profile = item.codec || '';
    const codec = /^hvc1|^hev1/.test(profile) ? 'H.265 / HEVC' : /^avc1/.test(profile) ? 'H.264 / AVC' :
      /^vp09/.test(profile) ? 'VP9' : /^av01/.test(profile) ? 'AV1' : profile || 'el códec elegido';
    const reception = /no respondió/i.test(item.reason || '') ? 'no ha confirmado que pueda reproducir' : 'no puede reproducir';
    return item.remote
      ? `${name} ${reception} este perfil de ${codec}. ${roomState.voiceState.isScreenSharing
          ? 'Puedes seguir emitiendo; los demás participantes no se ven afectados.'
          : 'Revisa los detalles de compatibilidad antes de volver a intentar compartir.'}`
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
      const button = document.createElement('button'); button.className = 'btn sm'; button.type = 'button'; button.textContent = 'Ver detalles de compatibilidad';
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
    renderDecoderWarnings(); renderCodecCompatibility();
  }

  return { codecReception, renderCodecCompatibility, initCodecPicker, recordDecoderDiagnostic,
    syncCodecParticipants, decoderWarnings, renderDecoderWarnings, decoderDiagnostics, clearDecoderWarnings,
    updateDecoderWarningForStream };
};
