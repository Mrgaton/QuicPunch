(() => {
  let voiceStatus = null;
  let voiceState = {
    isMuted: false,
    isDeafened: false,
    masterVolume: 1.0,
    isTestLoopback: false,
    currentInputDevice: 'default',
    currentOutputDevice: 'default',
    backendName: 'Native Audio',
    activeCalls: []
  };

  const callOperations = new Map();
  let outgoingRevision = 0;
  const outgoingLabels = {
    preparing: 'Preparando micrófono…', connecting: 'Conectando…', pending: 'Esperando respuesta…',
    cancelling: 'Cancelando…', failed: 'No se pudo completar la llamada.'
  };
  const voiceSignalVersions = new Map();
  const localPeerVolumes = new Map();
  const localPeerMutes = new Map();
  const localOutboundMutes = new Map();
  const localScreenAllowed = new Map();
  const talkingPeers = new Set();
  let localSpeaking = false;
  let floatingSpeakerId = '';
  let audioDeviceFeedback = '';
  let micTestPending = false;
  let micTestOwned = false;
  let micTestRevision = 0;
  let voiceStateRevision = 0;
  const participantCards = new Map();
  let settingsReturnToPicker = false;
  const decoderDiagnostics = new Map();
  const decoderWarnings = new Map();
  let codecPreviewTarget = null;
  let codecPickerSignature = '';
  function codecReceiverState(codecName, target = null) {
    const definition = screenCodecDefinitions.find(d => d.name === codecName);
    const bit = codecMaskBit(definition.id);
    const peers = globalThis.QuicNetNativeVideo?.snapshot.peers ?? [];
    const byId = new Map(peers.map(peer => [normalizePeerId(peer.peerId), peer]));
    const calls = voiceState.activeCalls?.length ? voiceState.activeCalls : peers;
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
    const cards = screenCodecDefinitions.map(({name, label}) => ({ codec: name, label, rows: codecReceiverState(name, codecPreviewTarget) }));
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
    const active = new Set((voiceState.activeCalls || []).map(c => normalizePeerId(c.peerId)));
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
      ? `${name} ${reception} este perfil de ${codec}. ${voiceState.isScreenSharing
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
  function decoderModeLabel(mode) {
    return mode === 'prefer-software' ? 'CPU solicitada · alternativa por software' :
      mode === 'prefer-hardware' ? 'GPU solicitada' : 'Selección automática';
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
  function updateCaptureEncodingSummary() {
    renderScreenQuality();
  }
  let screenDecoderAcceleration = 'no-preference';
  let decoderPreferenceRevision = 0;
  try {
    const saved = localStorage.getItem('qp_screen_decoder_acceleration');
    if (['no-preference', 'prefer-hardware', 'prefer-software'].includes(saved)) screenDecoderAcceleration = saved;
  } catch { }
  let fullscreenTile = null;
  let tileFullscreenMode = '';
  let tileFullscreenRevision = 0;
  let tilePreviousInfo = false;
  let localSettingsAnchor = null;

  function setDesktopVideoFullscreen(enabled) {
    if (typeof window.external?.sendMessage !== 'function') return false;
    window.external.sendMessage('quicnet:video-fullscreen:' + (enabled ? 'on' : 'off'));
    return true;
  }
  globalThis.addEventListener?.('pagehide', () => {
    if (tileFullscreenMode === 'desktop') setDesktopVideoFullscreen(false);
    stopOwnedMicTest(true);
  });

  function setVoiceDrawer(open) {
    const drawer = document.getElementById('voiceDrawer');
    const toggle = document.getElementById('voiceStartCallBtn');
    if (!drawer || !toggle) return;
    if (!open && drawer.contains(document.activeElement)) {
      toggle.focus({ preventScroll: true });
    }
    drawer.hidden = !open; drawer.inert = !open;
    toggle.setAttribute('aria-expanded', String(open));
    syncVoiceDrawerOcclusion();
    if (open) {
      renderVoicePeers(QP.trusted(voiceStatus || QP.state?.status || {}), roomCallsList());
      const addContact = document.getElementById('voiceAddContactBtn');
      const search = document.getElementById('voiceContactSearch');
      (search.closest('label').hidden ? addContact : search).focus({ preventScroll: true });
    }
  }

  function syncVoiceDrawerOcclusion() {
    const media = document.getElementById('voiceRoomMedia');
    const drawer = document.getElementById('voiceDrawer');
    const covered = !drawer.hidden && window.matchMedia('(max-width:760px)').matches;
    if (covered && media.contains(document.activeElement)) document.getElementById('voiceContactSearch').focus();
    media.inert = covered;
  }

  let mediaIdleTimer;

  function revealMediaLabels(event) {
    if (event?.target.closest?.('.is-tile-fullscreen:not(.is-driving-screen) .screen-tile-body') &&
        (['pointerdown', 'pointerup', 'focusin'].includes(event.type) ||
          (event.type === 'keydown' && [' ', 'Enter'].includes(event.key) && !event.altKey && !event.ctrlKey && !event.metaKey))) return;
    const room = document.getElementById('view-voice');
    room.classList.remove('is-media-idle');
    fullscreenTile?.classList.remove('has-hidden-stream-header');
    clearTimeout(mediaIdleTimer);
    mediaIdleTimer = setTimeout(() => {
      if (!room.querySelector('.voice-person-menu[open], .screen-tile-vol-group[open]')) room.classList.add('is-media-idle');
    }, 3000);
  }

  function positionPeerMenu(menu) {
    const panel = menu.querySelector('.voice-person-popover');
    panel.style.transform = '';
    panel.style.maxHeight = '';
    if (getComputedStyle(panel).position === 'fixed') return;
    // Keep the entire peer menu inside the media area, above the call controls.
    const room = menu.closest('.is-tile-fullscreen, .voice-room-media')?.getBoundingClientRect();
    if (!room?.height) return;
    panel.style.maxHeight = Math.max(0, room.height - 16) + 'px';
    const bounds = panel.getBoundingClientRect();
    const dy = Math.min(0, room.bottom - 8 - bounds.bottom);
    const left = dy < 0 ? menu.getBoundingClientRect().left - bounds.width - 6 : bounds.left;
    const dx = Math.max(room.left + 8, Math.min(left, room.right - bounds.width - 8)) - bounds.left;
    panel.style.transform = `translate(${dx}px,${dy}px)`;
  }

  function initVoiceDrawer() {
    const toggle = document.getElementById('voiceStartCallBtn');
    const drawer = document.getElementById('voiceDrawer');
    const navigation = document.querySelector('.nav-wrap');
    const sizeNavigation = () => document.documentElement.style.setProperty('--voice-nav-height', window.matchMedia('(max-width:680px)').matches ? `${navigation?.getBoundingClientRect().height || 0}px` : '0px');
    if (navigation) new ResizeObserver(sizeNavigation).observe(navigation);
    window.addEventListener('resize', () => {
      sizeNavigation();
      document.querySelectorAll('.voice-person-menu[open]').forEach(positionPeerMenu);
    });
    sizeNavigation();
    window.matchMedia('(max-width:760px)').addEventListener('change', syncVoiceDrawerOcclusion);
    toggle.addEventListener('click', () => setVoiceDrawer(drawer.hidden));
    document.getElementById('voiceDrawerClose').addEventListener('click', () => setVoiceDrawer(false));
    for (const event of ['pointermove', 'pointerdown', 'pointerup', 'keydown', 'focusin', 'wheel', 'scroll']) document.addEventListener(event, revealMediaLabels, { passive: true, capture: true });
    document.addEventListener('toggle', event => {
      if (!event.target.closest?.('.has-hidden-stream-header') || event.target.open) revealMediaLabels();
    }, true);
    document.addEventListener('click', event => {
      for (const volume of document.querySelectorAll('.screen-tile-vol-group[open]')) {
        if (!volume.contains(event.target)) volume.open = false;
      }
    }, true);
    revealMediaLabels();
    document.getElementById('view-voice').addEventListener('keydown', event => {
      if (event.key === 'Escape' && !event.defaultPrevented && !drawer.hidden && !document.querySelector('dialog[open], .voice-person-menu[open], .modal-backdrop:not(.hidden):not(#screenShareSettingsModal)')) {
        setVoiceDrawer(false); toggle.focus({ preventScroll: true }); event.preventDefault();
      }
    });
  }

  function voiceIcon(name, crossed = false) {
    const ns = 'http://www.w3.org/2000/svg';
    const icon = document.createElementNS(ns, 'svg');
    icon.setAttribute('class', 'voice-icon'); icon.setAttribute('viewBox', '0 0 24 24'); icon.setAttribute('aria-hidden', 'true');
    const use = document.createElementNS(ns, 'use'); use.setAttribute('href', '#voice-icon-' + name); icon.append(use);
    if (crossed) { const slash = document.createElementNS(ns, 'path'); slash.setAttribute('d', 'M3 3 21 21'); icon.append(slash); }
    return icon;
  }

  function updateGlobalCallControl(id, icon, pressed, action) {
    const button = document.getElementById(id);
    if (!button) return;
    if (!button.firstChild || button.getAttribute('aria-pressed') !== String(pressed))
      button.replaceChildren(voiceIcon(icon, pressed));
    button.title = action;
    button.setAttribute('aria-pressed', String(pressed));
  }

  function renderFloatingCallSpeaker(calls) {
    if (!calls.length) {
      floatingSpeakerId = '';
      return;
    }
    const isSpeaking = id => id === 'local' ? localSpeaking : talkingPeers.has(id);
    const previousId = floatingSpeakerId === 'local' || calls.some(call => call.peerId === floatingSpeakerId) ? floatingSpeakerId : '';
    if (!isSpeaking(previousId)) {
      const speakingPeer = calls.find(call => isSpeaking(call.peerId));
      const fallback = localSpeaking ? 'local' : previousId || calls[0].peerId;
      floatingSpeakerId = speakingPeer?.peerId || fallback;
    }
    const open = document.getElementById('floatingCallOpen');
    if (!open || open.parentElement.hidden) return;
    const snapshot = voiceStatus || QP.state?.status;
    const isLocal = floatingSpeakerId === 'local';
    const call = calls.find(item => item.peerId === floatingSpeakerId);
    const peer = isLocal ? snapshot?.node :
      QP.findPeer(snapshot, floatingSpeakerId) || snapshot?.savedPeers?.find(item => item.id === floatingSpeakerId);
    const name = isLocal ? 'Tú' : peer?.name || call?.peerName || 'Contacto';
    const avatar = document.getElementById('floatingCallAvatar');
    const speaking = isSpeaking(floatingSpeakerId);
    QP.paintAvatar(avatar, peer || {id: floatingSpeakerId, name}, snapshot, 'floating-call');
    avatar.classList.toggle('is-speaking', speaking);
    const label = speaking ? (isLocal ? 'Estás hablando' : `${name} está hablando`) : name;
    open.title = `${label} · Abrir llamada`;
    open.setAttribute('aria-label', `Abrir llamada · ${label}`);
  }

  function initFloatingCall() {
    const card = document.getElementById('floatingCall');
    const open = document.getElementById('floatingCallOpen');
    if (!card || !open) return;
    const area = card.parentElement;
    let drag = null;
    let moved = false;

    function place(x, y, snap = false) {
      const maxX = Math.max(0, area.clientWidth - card.offsetWidth);
      const maxY = Math.max(0, area.clientHeight - card.offsetHeight);
      let left = Math.max(0, Math.min(x, maxX));
      const top = Math.max(0, Math.min(y, maxY));
      if (snap && Math.min(left, maxX - left) < 24) left = left < maxX / 2 ? 0 : maxX;
      card.style.setProperty('--call-x', maxX ? left / maxX : 0);
      card.style.setProperty('--call-top', `calc((100% - var(--call-height)) * ${maxY ? top / maxY : 0})`);
    }

    open.addEventListener('pointerdown', event => {
      if (drag || !event.isPrimary || event.button !== 0) return;
      const bounds = card.getBoundingClientRect(), frame = area.getBoundingClientRect();
      drag = {id: event.pointerId, x: event.clientX, y: event.clientY,
        left: bounds.left - frame.left, top: bounds.top - frame.top};
      moved = false;
      open.setPointerCapture(event.pointerId);
    });
    open.addEventListener('pointermove', event => {
      if (event.pointerId !== drag?.id) return;
      const dx = event.clientX - drag.x, dy = event.clientY - drag.y;
      if (!moved && Math.hypot(dx, dy) < 7) return;
      moved = true;
      card.classList.add('is-dragging');
      place(drag.left + dx, drag.top + dy);
    });
    open.addEventListener('pointerup', event => {
      if (event.pointerId !== drag?.id) return;
      if (!moved) {
        if (event.pointerType === 'touch') QP.navigate('voice');
        return;
      }
      card.classList.remove('is-dragging');
      place(drag.left + event.clientX - drag.x, drag.top + event.clientY - drag.y, true);
    });
    // Activate touch taps on release and suppress compatibility mouse events on the drag surface.
    open.addEventListener('touchstart', event => event.preventDefault(), {passive: false});
    open.addEventListener('lostpointercapture', event => {
      if (event.pointerId !== drag?.id) return;
      drag = null;
      card.classList.remove('is-dragging');
    });
    open.addEventListener('click', event => {
      if (!card.hidden && (!moved || event.detail === 0)) QP.navigate('voice');
      moved = false;
    });
    open.addEventListener('keydown', event => {
      const direction = {ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1]}[event.key];
      if (!direction || event.altKey || event.ctrlKey || event.metaKey || drag) return;
      event.preventDefault();
      place(card.offsetLeft + direction[0] * 24, card.offsetTop + direction[1] * 24);
    });
  }

  function setVoiceControl(key, icon, label, description, state = '') {
    const button = document.getElementById(key === 'Settings' ? 'voiceScreenSettingsBtn' : `voicePanel${key}Btn`);
    if (!button) return;
    button.className = 'voice-ctrl-btn' + (state ? ' ' + state : '');
    button.title = description; button.setAttribute('aria-label', description);
    button.setAttribute('aria-pressed', String(!!state));
    const holder = document.getElementById(`voicePanel${key}Icon`);
    if (holder && holder.dataset.iconState !== icon + state) {
      holder.replaceChildren(voiceIcon(icon, state === 'is-muted')); holder.dataset.iconState = icon + state;
    }
    QP.setText(`voicePanel${key}Text`, label); QP.setText(`voicePanel${key}Sub`, description);
  }

  // Screen Sharing State & Multi-Stream Grid Manager
  let screenStream = null;
  let localVideoKind = 'screen';
  let videoStartPending = false;
  let videoSettingsPending = false;
  let cancelNativeSourcePicker = null;
  let videoOperation = 0;
  let videoStopPending = null;
  let videoCaptureCleanup = Promise.resolve();
  const localVideoStopRequests = new Set();
  let cameraPickerPending = false;
  let cameraSwitchPending = false;
  let cameraFacing = 'user';
  let cameraDeviceId = '';
  try {
    cameraDeviceId = localStorage.getItem('quicnet.cameraDeviceId') || '';
    if (localStorage.getItem('quicnet.cameraFacing') === 'environment') cameraFacing = 'environment';
  } catch { }
  let beforeCameraConfig = null;
  const androidCapture = /Android/i.test(navigator.userAgent);
  let pendingRemoteScreen = null;
  let activeScreenTargetPeerId = null;
  let screenCaptureInterval = null;
  let screenCaptureActive = false;
  let screenTransmissionReady = false;
  let screenCaptureVideo = null;
  let screenCaptureAnimId = null;

  let screenVideoReader = null;
  let screenFramePacer = null;
  const activeScreenStreams = new Map(); // peerId.toLowerCase() -> entry
  const remoteScreenCodecCapabilities = new Map();
  let screenOffscreenCanvas = null;
  let screenCodecCapabilityPromise = null;
  let localScreenEncoderCodecMask = 0;
  let localScreenDecoderCodecMask = 0;
  const localScreenCodecDetails = new Map();

  let screenShareConfig = {
    codec: 'h264',
    resolution: '1080',
    fps: 60,
    bitrate: 12000000,
    backend: '', encoder: '', encoderPreset: '', acceleration: 'gpu', source: '', preset: 'balanced',
    rateControl: 'cbr', quality: 23, keyFrameIntervalMs: 1000, bufferMs: 50, content: 'auto'
  };

  let currentIncomingCall = null;
  const answeredIncomingCalls = new Set();
  let nativeCapabilities = null;
  let nativeCapabilitiesPromise = null;
  let pendingScreenStart = null;
  let captureSetupBusy = '';
  let captureSetupMessage = '';
  let nativeSharing = false;
  let browserCaptureSelected = false;
  let browserSourceBounds = null;
  let nativeStartPending = false;
  let screenGeneration = Date.now();
  let fallbackInProgress = false;
  let remoteBrowserChangeInFlight = false;
  let mediaEvidenceTimer = null;
  let roomDurationTimer = null;
  let roomStartedAt = null;
  let capturePickerSource = null;
  let mediaEvidence = null;
  let mediaEvidencePromise = null;
  let screenSettingsOriginal = null;
  const screenReception = new Map();

  function syncNativeScreenState(state) {
    if (state.isNativeScreenSharing) activeScreenTargetPeerId = state.screenShareTargetPeerId || null;
    else screenReception.clear();
    renderScreenQuality();
  }

  async function remoteScreenCommand(peerId, action, extra = {}) {
    return QP.api('/api/voice/screen-share/remote', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ peerId, action, ...extra }) });
  }






  async function openRemoteScreenSettings(peerId) {
    let overlay;
    const tile = fullscreenTile;
    try {
      QP.toast('Consultando los ajustes disponibles del emisor…');
      const reply = await remoteScreenCommand(peerId, 'capabilities');
      if (!reply.Success || !reply.Capabilities) throw new Error(reply.Error || 'El peer no admite control de transmisión.');
      const caps = reply.Capabilities;
      if (caps.Version !== 1 || !Array.isArray(caps.Codecs) || caps.Codecs.length > 4 ||
          caps.Codecs.some(c => !['h264','hevc','vp9','av1'].includes(c)) ||
          !Array.isArray(caps.Encoders) || caps.Encoders.length > 32 || caps.Encoders.some(e => typeof e !== 'string' || e.length > 64) ||
          !Array.isArray(caps.Heights) || caps.Heights.length > 16 || caps.Heights.some(h => !Number.isInteger(h) || h < 128 || h > 4320) ||
          !Array.isArray(caps.FrameRates) || caps.FrameRates.length > 16 || caps.FrameRates.some(f => !Number.isInteger(f) || f < 5 || f > 144) ||
          !Number.isInteger(caps.MinQuality) || !Number.isInteger(caps.MaxQuality) || caps.MinQuality < 0 || caps.MaxQuality > 51 || caps.MaxQuality < caps.MinQuality ||
          caps.MinBitrate < 500000 || caps.MaxBitrate > 100000000 || caps.MaxBitrate < caps.MinBitrate || !caps.Current)
        throw new Error('El emisor ha enviado opciones de transmisión inválidas.');
      if (!caps.Sharing) throw new Error('Este peer todavía no está compartiendo pantalla.');
      if (!caps.CanConfigure) throw new Error(caps.Backend === 'platform'
        ? 'Los ajustes de esta captura se cambian desde el dispositivo que comparte.'
        : 'El emisor debe darte permiso para cambiar su transmisión o marcarte como administrador.');
      if (!caps.Codecs.length) throw new Error('La captura no tiene opciones disponibles; comprueba que su interfaz está abierta.');
      document.getElementById('remoteScreenSettingsModal')?.remove();
      overlay = QP.el('div', 'modal-backdrop'); overlay.id = 'remoteScreenSettingsModal';
      const card = QP.el('div', 'modal-card remote-screen-modal'); card.setAttribute('role', 'dialog'); card.setAttribute('aria-modal', 'true');
      const head = QP.el('div', 'modal-head');
      head.append(QP.el('h2', '', `Transmisión de ${resolvePeerName(peerId)}`));
      const dismiss = () => {
        overlay.remove();
        (tile?.isConnected ? tile.querySelector('.screen-transmission-btn') : null)?.focus({ preventScroll: true });
      };
      const close = QP.button('Cerrar', '', dismiss); head.append(close);
      const body = QP.el('div', 'modal-body');
      body.append(QP.el('p', 'muted', `Opciones enviadas por el emisor · ${caps.Backend === 'native' ? 'Captura nativa' : 'Captura web'}`));
      const controls = {};
      const field = (key, label, values, current) => {
        const container = QP.el('label', 'field', label);
        const select = document.createElement('select'); select.className = 'select';
        for (const [value, text] of values) select.append(new Option(text, String(value)));
        select.value = String(current); if (!select.value) select.selectedIndex = 0;
        controls[key] = select; container.append(select); body.append(container);
      };
      const advertised = Array.isArray(caps.Receivers) ? caps.Receivers.slice(0, 32).filter(receiver => receiver && typeof receiver.Name === 'string') : [];
      const receiversByCodec = new Map(screenCodecDefinitions.map(({name, id}) => {
        const local = QuicNetNativeVideo.snapshot.local.decoders?.find(decoder => decoder.codecId === id);
        const support = mask => Number.isInteger(mask) ? !!(mask & codecMaskBit(id)) : null;
        const rows = advertised.map(receiver => ({ name: receiver.IsRequester === true ? 'Este dispositivo' : receiver.Name.slice(0, 64),
          hardware: support(receiver.HardwareMask), software: support(receiver.SoftwareMask) }));
        if (!advertised.some(receiver => receiver.IsRequester === true))
          rows.unshift({ name: 'Este dispositivo', hardware: local?.hardware, software: local?.software });
        return [name, rows];
      }));
      const codecGroup = QP.el('fieldset', 'remote-codec-picker');
      codecGroup.append(QP.el('legend', '', 'Códec del emisor'));
      const selection = caps.Codecs.includes(caps.Current.Codec) ? caps.Current.Codec : caps.Codecs[0];
      for (const {name, label} of screenCodecDefinitions.filter(codec => caps.Codecs.includes(codec.name))) {
        const row = QP.el('div', 'remote-codec-option');
        const option = QP.el('label', 'remote-codec-label');
        const radio = document.createElement('input');
        radio.type = 'radio'; radio.name = 'remoteScreenCodec'; radio.value = name; radio.checked = name === selection;
        option.append(radio, document.createTextNode(label));
        row.append(option, codecReception(receiversByCodec.get(name)));
        codecGroup.append(row);
      }
      const selectedCodec = () => codecGroup.querySelector('input:checked').value;
      body.append(codecGroup);
      field('Height', 'Resolución máxima (16:9)', caps.Heights.map(h => [h, `${h}p`]), caps.Current.Height);
      field('Fps', 'Fotogramas por segundo', caps.FrameRates.map(f => [f, `${f} FPS`]), caps.Current.Fps);
      const bitrateField = QP.el('label', 'field', `Bitrate (Mbps, ${caps.MinBitrate / 1e6}–${caps.MaxBitrate / 1e6})`);
      const bitrate = document.createElement('input'); bitrate.type = 'number'; bitrate.className = 'input';
      bitrate.min = caps.MinBitrate / 1e6; bitrate.max = caps.MaxBitrate / 1e6; bitrate.step = '0.5';
      bitrate.value = caps.Current.Bitrate / 1e6; bitrateField.append(bitrate); body.append(bitrateField);
      if (caps.Backend === 'native') {
        field('Encoder', 'Encoder del equipo remoto', caps.Encoders.filter(e => e !== 'auto').map(e => [e, e]), caps.Current.Encoder);
        const presetNames = { speed: 'Velocidad', balanced: 'Equilibrada', quality: 'Calidad' };
        field('Preset', 'Prioridad de codificación', caps.Presets.map(p => [p, presetNames[p] || p]), caps.Current.Preset);
        field('RateControl', 'Control de bitrate', caps.RateControls.map(r => [r, r.toUpperCase()]), caps.Current.RateControl);
        field('Quality', 'Calidad VBR (menor valor, más calidad)', Array.from({ length: caps.MaxQuality - caps.MinQuality + 1 }, (_, i) => [i + caps.MinQuality, String(i + caps.MinQuality)]), caps.Current.Quality);
        const refreshEncoders = () => {
          const selected = controls.Encoder.value;
          controls.Encoder.replaceChildren();
          for (const encoder of caps.Encoders.filter(e => e !== 'auto' && encoderCodec(e) === selectedCodec()))
            controls.Encoder.append(new Option(encoder, encoder));
          controls.Encoder.value = selected;
          if (!controls.Encoder.value) controls.Encoder.selectedIndex = 0;
          refreshQuality();
        };
        const refreshQuality = () => {
          const encoder = controls.Encoder.value;
          const supportsQuality = encoder.endsWith('_nvenc') || ['libx264', 'libx265'].includes(encoder);
          controls.Quality.disabled = controls.RateControl.value !== 'vbr' || !supportsQuality;
          controls.Quality.title = controls.Quality.disabled ? 'Este ajuste requiere VBR y NVENC, libx264 o libx265.' : 'Calidad objetivo de codificación variable.';
        };
        controls.Encoder.addEventListener('change', refreshQuality);
        controls.RateControl.addEventListener('change', refreshQuality);
        codecGroup.addEventListener('change', refreshEncoders); refreshEncoders();
      }
      const numericFields = [
        ['KeyFrameIntervalMs', 'Intervalo de fotogramas clave (ms)', caps.MinKeyFrameIntervalMs, caps.MaxKeyFrameIntervalMs],
        ...(caps.Backend === 'native' ? [['BufferMs', 'Buffer de codificación (ms)', caps.MinBufferMs, caps.MaxBufferMs]] : [])
      ];
      for (const [key, label, min, max] of numericFields) {
        const container = QP.el('label', 'field', label), input = document.createElement('input');
        input.type = 'number'; input.className = 'input'; input.min = min; input.max = max;
        input.value = caps.Current[key]; controls[key] = input; container.append(input); body.append(container);
      }
      const error = QP.el('p', 'modal-error'); body.append(error);
      const foot = QP.el('div', 'modal-foot');
      const apply = QP.button('Aplicar en el emisor', 'accent', async () => {
        apply.disabled = true; error.textContent = '';
        try {
          const settings = { ...caps.Current, Codec: selectedCodec() };
          for (const [key, control] of Object.entries(controls)) settings[key] = ['Height','Fps','Quality','KeyFrameIntervalMs','BufferMs'].includes(key) ? Number(control.value) : control.value;
          settings.Width = settings.Height * 16 / 9; settings.Bitrate = Math.round(Number(bitrate.value) * 1e6);
          if (!Number.isFinite(settings.Bitrate) || settings.Bitrate < caps.MinBitrate || settings.Bitrate > caps.MaxBitrate) throw new Error('Bitrate fuera del rango disponible.');
          const result = await remoteScreenCommand(peerId, 'configure', { revision: caps.Revision, settings });
          if (!result.Success) throw new Error(result.Error || result.Code);
          const current = result.Capabilities.Current;
          QP.toast(`Emisor actualizado: ${current.Width}×${current.Height} · ${current.Fps} FPS · ${current.Codec.toUpperCase()} · ${current.Bitrate / 1e6} Mbps`, 'success');
          dismiss();
        } catch (e) { error.textContent = e.message; apply.disabled = false; }
      });
      foot.append(apply); card.append(head, body, foot); overlay.append(card);
      (fullscreenTile === tile && tile?.isConnected ? tile : document.body).append(overlay);
      close.focus({ preventScroll: true });
    } catch (e) { overlay?.remove(); QP.toast(e.message, 'error'); }
  }


  function encoderHardware(item) {
    return item.Hardware ?? !String(item.Id).startsWith('lib');
  }
  function encoderCodec(id) {
    return ({ libx264: 'h264', libx265: 'hevc', 'libvpx-vp9': 'vp9', libsvtav1: 'av1' })[id] || id.split('_')[0];
  }
  function codecSelection() { return screenShareConfig.codec + ':' + (screenShareConfig.acceleration || 'gpu'); }
  function readCodecSelection(value) {
    const [codec, acceleration] = value.split(':');
    screenShareConfig.codec = codec;
    if (acceleration) screenShareConfig.acceleration = acceleration;
  }
  function chooseConcreteDefaults(){
  screenShareConfig.backend='ffmpeg';browserCaptureSelected=false;
  const encoders=nativeCapabilities?.nativeEncoders||[];
  let selected=encoders.find(e=>e.Available&&e.Id===screenShareConfig.encoder&&e.Codec===screenShareConfig.codec);
  if(!selected)selected=encoders.find(e=>e.Available&&e.Codec===screenShareConfig.codec&&encoderHardware(e)===(screenShareConfig.acceleration!=='cpu'));
  if(selected && encoderHardware(selected)===(screenShareConfig.acceleration!=='cpu'))screenShareConfig.encoder=selected.Id;
}

  async function ensureMicrophonePermission() {
    if (!/Android/i.test(navigator.userAgent || '') || !/Android/i.test(voiceState.backendName || '')) return;
    if (!navigator.mediaDevices?.getUserMedia) throw new Error('Este WebView no permite solicitar el micrófono. Revisa los permisos de Android.');
    try {
      const permissionStream = await navigator.mediaDevices.getUserMedia({ audio: true });
      permissionStream.getTracks().forEach(track => track.stop()); // Release before native AudioRecord opens it.
    } catch (error) {
      throw new Error(error.name === 'NotAllowedError' ? 'Permite el micrófono en Ajustes de Android → QuicNet → Permisos.' :
        'No se pudo preparar el micrófono: ' + error.message);
    }
  }

  function readNativeControls() {
    for (const [id, key] of [['screenEncoderSelect','encoder'],
      ['screenEncoderPresetSelect','encoderPreset'], ['screenPresetSelect','preset'], ['screenRateControlSelect','rateControl']]) {
      const el = document.getElementById(id);
      if (el) screenShareConfig[key] = el.value;
    }
    for (const [id,key] of [['screenResolutionSelect','resolution']]) {const el=document.getElementById(id);if(el?.value)screenShareConfig[key]=el.value;}
    for (const [id, key] of [['screenFpsSelect','fps'],['screenBitrateSelect','bitrate'],['screenGopInput','keyFrameIntervalMs'], ['screenBufferInput','bufferMs'], ['screenQualityInput','quality']]) {
      const el = document.getElementById(id);
      if (el) screenShareConfig[key] = Number(el.value);
    }
  }

  function captureIssue(data) {
    if (!data || data.error) return 'detection';
    if (data.ffmpeg?.nativeCaptureSupported === false) return 'platform';
    if (data.ffmpeg?.installed === false) return 'missing';
    if (data.nativeCaptureAvailable === false || !screenEncoderAvailable()) return 'encoder';
    return pendingScreenStart?.failure ? 'start' : '';
  }

  function captureAlternative(issue) {
    if (!['encoder', 'start'].includes(issue)) return null;
    const encoders = (nativeCapabilities?.nativeEncoders || []).filter(encoder => encoder.Available &&
      (encoder.Codec !== screenShareConfig.codec || encoderHardware(encoder) !== (screenShareConfig.acceleration !== 'cpu')));
    if (issue === 'start') return encoders.find(encoder => !encoderHardware(encoder) && encoder.Codec === screenShareConfig.codec) ||
      encoders.find(encoder => !encoderHardware(encoder)) || null;
    return encoders.find(encoder => encoderHardware(encoder) === (screenShareConfig.acceleration !== 'cpu')) ||
      encoders.find(encoder => encoder.Codec === screenShareConfig.codec) || encoders[0] || null;
  }

  function renderCaptureSetup() {
    const panel = document.getElementById('ffmpegInstallationGuide');
    if (!panel) return;
    const installation = nativeCapabilities?.ffmpeg;
    const issue = captureIssue(nativeCapabilities);
    const previous = panel.contains(document.activeElement) ? document.activeElement.dataset.captureAction || 'heading' : '';
    const linux = installation?.platform === 'linux';
    const instructionsOpen = panel.querySelector('details')?.open ?? !linux;
    const visible = !!(pendingScreenStart || captureSetupBusy || captureSetupMessage || (nativeCapabilities && issue));
    panel.classList.toggle('hidden', !visible);
    panel.replaceChildren();
    if (!visible) return;
    const alternative = captureAlternative(issue);
    const codec = screenCodecDefinitions.find(item => item.name === screenShareConfig.codec)?.label || screenShareConfig.codec;
    const [heading, description] = {
      missing: [installation?.incompatibleExecutable ? 'FFmpeg no se puede ejecutar' : 'FFmpeg no detectado', installation?.canInstallForUser
        ? 'Instala FFmpeg en tu cuenta para compartir pantalla. Puedes hacerlo sin permisos de administrador.'
        : installation?.canInstallWithWinGet
          ? 'WinGet lo instala para tu usuario. QuicNet comprobará el resultado automáticamente.'
          : `Sigue la guía para instalar FFmpeg en el equipo que ejecuta QuicNet (${installation?.system || 'sistema local'}).`],
      platform: ['Captura de pantalla no disponible en esta sesión', installation?.platform === 'linux'
        ? (installation.captureError ? installation.captureError + ' También puedes compartir desde una sesión X11.' :
          'Inicia una sesión X11 para compartir pantalla desde QuicNet.') : 'Este sistema no ofrece la captura de pantalla que utiliza QuicNet.'],
      detection: ['No se pudo detectar la captura de pantalla', 'Vuelve a consultar el equipo para comprobar FFmpeg y los codificadores disponibles.'],
      encoder: [nativeCapabilities?.nativeCaptureAvailable === false ? 'No hay codificadores disponibles' :
        `${codec} · ${screenShareConfig.acceleration === 'cpu' ? 'CPU' : 'GPU'} no disponible`,
        installation?.platform === 'android' ? 'QuicNet comprobó los codificadores del dispositivo.' :
          screenShareConfig.acceleration === 'gpu' ? 'FFmpeg está disponible. Si actualizas el controlador gráfico, vuelve a detectar los codificadores.' :
            'FFmpeg está disponible. El equipo no ha confirmado un codificador de CPU para este formato.'],
      start: ['No se pudo iniciar la captura', pendingScreenStart?.failure || 'Vuelve a intentar compartir la pantalla.'],
      '': ['Captura de pantalla disponible', 'QuicNet ha detectado un codificador para el perfil seleccionado.']
    }[issue];
    panel.dataset.captureState = issue || 'ready';
    const title = QP.el('h3', '', heading);
    title.id = 'captureSetupTitle'; title.tabIndex = -1;
    const status = QP.el('p', 'capture-setup-status', captureSetupBusy || captureSetupMessage);
    status.setAttribute('role', 'status'); status.hidden = !status.textContent;
    const actions = QP.el('div', 'capture-setup-actions');
    const addAction = (key, label, handler, primary = false) => {
      const button = QP.button(label, primary ? 'primary' : '', handler);
      button.dataset.captureAction = key; button.disabled = !!captureSetupBusy;
      actions.append(button);
    };

    if (!issue && pendingScreenStart) addAction('continue', {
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
    captureSetupMessage = '';
    renderCaptureSetup();
    try {
      if (action) {
        await QP.api('/api/voice/ffmpeg/' + (action === 'choose' ? 'choose' : 'install'), { method: 'POST' });
        captureSetupBusy = 'Comprobando FFmpeg y los codificadores…';
        renderCaptureSetup();
      }
      if (nativeCapabilitiesPromise) await nativeCapabilitiesPromise;
      const capabilities = await loadNativeCapabilities(true);
      if (capabilities.error) throw new Error('No se pudo consultar el equipo.');
      if (pendingScreenStart) pendingScreenStart.failure = '';
      captureSetupMessage = capabilities.ffmpeg?.installed === false ? 'QuicNet sigue sin encontrar FFmpeg.' :
        captureIssue(capabilities) ? 'Detección completada. Revisa las opciones disponibles para compartir.' : 'Detección completada.';
      void refreshScreenCodecCapabilities().catch(() => {});
    } catch (error) {
      captureSetupMessage = error.details?.message || error.message;
    } finally {
      captureSetupBusy = '';
      renderCaptureSetup();
    }
  }

  function continueScreenStart(encoder) {
    const request = pendingScreenStart;
    const config = { ...screenShareConfig };
    if (encoder) Object.assign(config, { codec: encoder.Codec, codecExplicit: true, encoder: encoder.Id, encoderPreset: '',
      acceleration: encoderHardware(encoder) ? 'gpu' : 'cpu' });
    if (request) closeScreenSettingsModal();
    screenShareConfig = config;
    if (encoder) {
      const select = document.getElementById('screenCodecSelect');
      if (select) select.value = codecSelection();
      syncMediaControls();
    }
    captureSetupMessage = '';
    renderCaptureSetup();
    if (request) void startScreenShare(request.targetPeerId, request.forControl);
  }

  async function loadNativeCapabilities(refresh = false) {
    if (nativeCapabilitiesPromise) return nativeCapabilitiesPromise;
    if (nativeCapabilities && !refresh) return nativeCapabilities;
    const status = document.getElementById('mediaDetectionStatus');
    if (status) status.textContent = 'Consultando pantallas y probando codificadores del equipo…';
    nativeCapabilitiesPromise = QP.api('/api/voice/media-capabilities' + (refresh ? '?refresh=1' : ''))
      .then(data => {
        nativeCapabilities = data;
        screenShareConfig.backend='ffmpeg';
        chooseConcreteDefaults();
        renderCaptureSetup();
        const help = document.getElementById('screenNativeStatus');
        if (help) help.textContent = data.nativeCaptureAvailable
          ? 'FFmpeg codifica con el componente seleccionado. GPU y CPU se prueban por separado; el perfil exacto se comprueba al iniciar.'
          : data.ffmpeg?.message || 'FFmpeg no disponible: ' + (data.nativeEncoders?.find(e => e.Reason)?.Reason || 'no hay codificadores operativos en este dispositivo.');
        if (status) status.textContent = `${(data.displays || []).length} pantallas detectadas`;
        return data;
      }).catch(error => {
        nativeCapabilities = null; // A temporary backend failure must be retryable.
        if (status) status.textContent = 'No se pudo consultar el equipo. Puedes volver a detectar desde los ajustes de vídeo.';
        renderCaptureSetup();
        return { nativeEncoders: [], error: error.message };
      }).finally(() => { nativeCapabilitiesPromise = null; });
    return nativeCapabilitiesPromise;
  }

  function usesBrowserCapture(){return false;}

  function encoderPresets(encoder) {
    const reported = nativeCapabilities?.nativeEncoders?.find(item => item.Id === encoder)?.Presets;
    if (Array.isArray(reported)) return reported;
    if (/_nvenc$/.test(encoder)) return ['p1','p2','p3','p4','p5','p6','p7'];
    if (/_amf$/.test(encoder)) return ['speed','balanced','quality'];
    if (['libx264','libx265'].includes(encoder)) return ['ultrafast','superfast','veryfast','faster','fast','medium','slow'];
    if (encoder === 'libvpx-vp9') return ['8','7','6','5','4'];
    if (encoder === 'libsvtav1') return ['12','11','10','9','8','7','6'];
    return [];
  }

  function syncEncoderTuning() {
    const browser = usesBrowserCapture(), encoder = screenShareConfig.encoder || '';
    const presetField = document.getElementById('screenEncoderPresetField');
    if (presetField) presetField.hidden = browser;
    const presets = encoderPresets(encoder);
    const preset = document.getElementById('screenEncoderPresetSelect');
    if (!presets.includes(screenShareConfig.encoderPreset)) screenShareConfig.encoderPreset = '';
    if (preset) {
      preset.replaceChildren(new Option('Automático según la prioridad', ''));
      for (const value of presets) preset.append(new Option(value, value));
      preset.value = screenShareConfig.encoderPreset;
      preset.disabled = browser || !presets.length;
    }
    const priority = document.getElementById('screenPresetSelect');
    if (priority) priority.disabled = androidCapture || browser || !!screenShareConfig.encoderPreset;
    const help = document.getElementById('screenEncoderPresetHelp');
    const automatic = /_nvenc$/.test(encoder) ? {speed:'p1',balanced:'p3',quality:'p5'} :
      encoder === 'libx264' ? {speed:'ultrafast',balanced:'veryfast',quality:'fast'} :
      encoder === 'libx265' ? {speed:'ultrafast',balanced:'ultrafast',quality:'fast'} :
      encoder === 'libvpx-vp9' ? {speed:'8',balanced:'8',quality:'6'} :
      encoder === 'libsvtav1' ? {speed:'12',balanced:'10',quality:'8'} : {speed:'speed',balanced:'balanced',quality:'quality'};
    if (help) help.textContent = browser ? 'Los presets de FFmpeg no se aplican a FFmpeg nativo.' :
      `Preset efectivo: ${screenShareConfig.encoderPreset || automatic[screenShareConfig.preset] || 'automático'}. ` +
      (/_nvenc$/.test(encoder) ? 'P1 prioriza velocidad; P7 dedica más trabajo a la compresión.' :
       /_amf$/.test(encoder) ? 'Speed prioriza velocidad; quality dedica más trabajo a la compresión.' :
       ['libvpx-vp9','libsvtav1'].includes(encoder) ? 'Un número menor dedica más trabajo a la compresión.' : 'Los presets más lentos dedican más CPU a la compresión.') +
      ' Comprueba los FPS reales al compartir. Perfil de salida: ' + (screenShareConfig.codec === 'h264' ? 'H.264 High' : screenShareConfig.codec === 'hevc' ? 'HEVC Main' : screenShareConfig.codec.toUpperCase()) + ' · 8 bits · 4:2:0.';
    const summary=document.getElementById('screenTuningSummary');
    if(summary)summary.textContent=`${encoder || 'Sin codificador'} · ${androidCapture?'ajustes MediaCodec':'preset '+(screenShareConfig.encoderPreset || automatic[screenShareConfig.preset] || screenShareConfig.preset)} · ${screenShareConfig.fps} FPS · ${screenShareConfig.bitrate/1000000} Mbps · ${screenShareConfig.rateControl.toUpperCase()} · clave cada ${screenShareConfig.keyFrameIntervalMs} ms`;
    if(androidCapture){if(help)help.textContent='FFmpeg controla MediaCodec. Se aplican códec, resolución, FPS, bitrate, CBR/VBR e intervalo de fotogramas clave; los presets y CRF no están disponibles.';const quality=document.getElementById('screenQualityInput');if(quality)quality.disabled=true;const buffer=document.getElementById('screenBufferInput');if(buffer)buffer.disabled=true;}
  }

  function captureBounds(sourceId = screenShareConfig.source) {
    if (usesBrowserCapture()) {
      const track = browserSourceBounds || screenStream?.getVideoTracks()[0]?.getSettings();
      return track?.width && track?.height ? { width: track.width, height: track.height, exact: true, fps: track.frameRate } : null;
    }
    // Settings no longer choose a source. Until the share action confirms one,
    // use display limits rather than binding the choices to the last window.
    if (!nativeSharing && !nativeStartPending) {
      const displays = nativeCapabilities?.displays || [];
      if (displays.length) return { width: Math.max(...displays.map(d => d.Width)), height: Math.max(...displays.map(d => d.Height)), exact: false };
      return null;
    }
    const source = nativeCapabilities?.sources?.find(item => item.Id === sourceId);
    if (source?.Width && source?.Height) return { width: source.Width, height: source.Height, exact: true, fps: source.RefreshRate };
    // Output 0 is not necessarily the primary display. Bound presets by real
    // display modes without pretending to know the DXGI-to-Win32 association.
    const displays = nativeCapabilities?.displays || [];
    if (sourceId === 'dxgi:0' && displays.length) {
      const largest = displays.reduce((a, b) => a.Width * a.Height >= b.Width * b.Height ? a : b);
      return { width: largest.Width, height: largest.Height, exact: false };
    }
    return null;
  }

  function syncMediaControls(){
  screenShareConfig.backend='ffmpeg';
  const encoders=(nativeCapabilities?.nativeEncoders||[]).filter(e=>e.Available&&e.Codec===screenShareConfig.codec&&encoderHardware(e)===(screenShareConfig.acceleration!=='cpu'));
  if(encoders.length&&!encoders.some(e=>e.Id===screenShareConfig.encoder)){screenShareConfig.encoder=encoders[0].Id;screenShareConfig.encoderPreset='';}
  const selector=document.getElementById('screenEncoderSelect');if(selector){selector.replaceChildren(...encoders.map(e=>new Option(e.Id,e.Id)));selector.value=screenShareConfig.encoder;}
  const field=document.getElementById('screenEncoderField');if(field)field.hidden=false;
  fillQualityControls('settings');
  fillQualityControls('picker');
  const status=document.getElementById('screenNativeStatus');if(status)status.textContent=androidCapture?'FFmpeg nativo · MediaProjection / Camera2 → codificador del sistema.':'FFmpeg nativo · '+encoders.length+' codificador(es) disponibles para la selección.';
  syncEncoderTuning();renderCodecMatrix();renderCodecCompatibility();renderScreenQuality();
}

  function renderCodecMatrix(){
  const body=document.getElementById('mediaCodecMatrix');if(!body)return;body.replaceChildren();
  const hidden=document.getElementById('mediaBrowserColumn');if(hidden)hidden.hidden=true;
  for(const definition of screenCodecDefinitions){const row=document.createElement('tr');const list=(nativeCapabilities?.nativeEncoders||[]).filter(e=>e.Available&&e.Codec===definition.name);const receiver=QuicNetNativeVideo.snapshot.local.decoders?.find(d=>d.codecId===definition.id);
    for(const value of [definition.label,list.filter(encoderHardware).map(e=>e.Id).join(', ')||'No disponible',list.filter(e=>!encoderHardware(e)).map(e=>e.Id).join(', ')||'No disponible',receiver?.hardware?'Hardware verificado':receiver?.software?'Software verificado':receiver?.status==='unsupported'?'No compatible':'Pendiente']){const cell=document.createElement('td');cell.dataset.label=['Códec','Codificación por GPU','Codificación por CPU','Recepción nativa'][row.children.length];cell.textContent=value;row.append(cell);}body.append(row);}
}

  function nativeCanEncode(codec, acceleration = screenShareConfig.acceleration) {

    return (nativeCapabilities?.nativeEncoders || []).some(e => e.Available && e.Codec === codec &&
      encoderHardware(e) === (acceleration !== 'cpu'));
  }

  function screenEncoderAvailable() {
    return !screenShareConfig.codecExplicit
      ? !!nativeCapabilities?.nativeEncoders?.some(encoder => encoder.Available)
      : nativeCanEncode(screenShareConfig.codec);
  }



  function chooseNativeSource(targetPeerId = null) {
    codecPreviewTarget = targetPeerId;
    return openNativeScreenSourcePicker({
      initialSource: screenShareConfig.source,
      getSources: () => QP.api('/api/voice/screen-share/sources'),
      onSources: sources => { if (nativeCapabilities) nativeCapabilities.sources = sources; },
      onSelection: source => {
        capturePickerSource = source;
        fillQualityControls('picker');
        updateCaptureEncodingSummary();
      },
      updateEncodingSummary: updateCaptureEncodingSummary,
      setCancel: cancel => { cancelNativeSourcePicker = cancel; },
      onCancel: () => { settingsReturnToPicker = false; },
      onEncodingSettings: () => {
        settingsReturnToPicker = true;
        openScreenSettingsModal('video');
        document.getElementById('videoFormatDetails').open = true;
      }
    });
  }

  async function startNativeScreenShare(targetPeerId, cancelled, usePortal = false) {
    nativeStartPending = true;
    try {
      const source = usePortal ? 'wayland-portal' : await chooseNativeSource(targetPeerId);
      if (cancelled()) return true;
      if (source === 'cancel') return true;
      if (!usePortal) selectQuality('picker');
      if (!screenEncoderAvailable())
        throw new Error('El formato y codificador elegidos no están disponibles. Revisa la tabla de compatibilidad.');

      screenShareConfig.source = source;
      const profile = screenTransmissionConfig(usePortal ? 'settings' : 'picker', targetPeerId);
      if (usePortal) QP.toast('Elige qué compartir en el selector de tu escritorio.', 'info');
      const result = await QP.api('/api/voice/screen-share/native-start', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...profile, source, targetPeerId })
      });
      const p = result.profile;
      if (cancelled()) { await stopScreenShare(); return true; }
      nativeSharing = true;
      voiceState.isScreenSharing = true;
      voiceState.nativeEncoder = p;
      activeScreenTargetPeerId = targetPeerId;
      createOrUpdateScreenTile('local', 'Tú · Pantalla', p.Width, p.Height, p.CodecId, p.Fps, true);
      renderVoice();
      QP.toast('Compartiendo pantalla · ' + formatOutput(p), 'success');
      void refreshMediaEvidence();
      return p;
    } finally {
      nativeStartPending = false;
      capturePickerSource = null;
      codecPreviewTarget = null;
    }
  }


  function normalizePeerId(id) {
    if (!id) return '';
    return String(id).toLowerCase().trim();
  }

  function resolvePeerName(peerId) {
    if (!peerId) return 'Peer';
    const norm = normalizePeerId(peerId);
    if (norm === 'local' || norm === 'me') return 'You';

    const active = (voiceState.activeCalls || []).find(c => normalizePeerId(c.peerId) === norm);
    if (active && active.peerName) return active.peerName;

    const netCalls = (voiceStatus?.activeVoiceCalls || []).find(c => normalizePeerId(c.peerId) === norm);
    if (netCalls && netCalls.peerName) return netCalls.peerName;

    const trusted = (voiceStatus?.peers || []).find(p => normalizePeerId(p.id) === norm);
    if (trusted && trusted.name) return trusted.name;

    return 'Peer';
  }

  function parseGuidFromBytes(bytes, offset = 0) {
    if (!bytes || bytes.length < offset + 16) return '';
    const d1 = (bytes[offset + 3] << 24 | bytes[offset + 2] << 16 | bytes[offset + 1] << 8 | bytes[offset]) >>> 0;
    const d2 = (bytes[offset + 5] << 8 | bytes[offset + 4]) >>> 0;
    const d3 = (bytes[offset + 7] << 8 | bytes[offset + 6]) >>> 0;

    const p1 = d1.toString(16).padStart(8, '0');
    const p2 = d2.toString(16).padStart(4, '0');
    const p3 = d3.toString(16).padStart(4, '0');

    let p4 = '';
    for (let i = 8; i < 10; i++) p4 += bytes[offset + i].toString(16).padStart(2, '0');
    let p5 = '';
    for (let i = 10; i < 16; i++) p5 += bytes[offset + i].toString(16).padStart(2, '0');

    return `${p1}-${p2}-${p3}-${p4}-${p5}`.toLowerCase();
  }

  function showIncomingCall(petition) {
    currentIncomingCall = petition;
    const banner = document.getElementById('incomingCallBanner');
    if (!banner) return;
    const snapshot = voiceStatus || QP.state?.status;
    const peer = QP.identity.findPeer(petition.peerId, snapshot) || {id: petition.peerId, name: petition.peerName || 'Contacto'};
    QP.identity.mount(document.getElementById('incomingCallIdentity'), peer,
      {snapshot, slot: 'incoming-call', size: 'large', nameId: 'incomingCallPeerName', avatarId: 'incomingCallAvatar'});
    banner.classList.remove('hidden');
  }

  function hideIncomingCall() {
    currentIncomingCall = null;
    const banner = document.getElementById('incomingCallBanner');
    if (banner) banner.classList.add('hidden');
  }

  function isIncomingVoiceCall(petition) {
    return petition?.requestId && petition.notify !== false &&
      /voice|call/i.test(petition.protocolName || '') && !answeredIncomingCalls.has(petition.requestId);
  }

  function syncIncomingCall(status) {
    const petitions = status?.pendingPetitions;
    if (!Array.isArray(petitions)) return;
    for (const id of answeredIncomingCalls) {
      if (!petitions.some(petition => petition.requestId === id)) answeredIncomingCalls.delete(id);
    }
    const current = petitions.find(petition => petition.requestId === currentIncomingCall?.requestId && isIncomingVoiceCall(petition));
    const next = current || petitions.find(isIncomingVoiceCall);
    if (next) showIncomingCall(next);
    else hideIncomingCall();
  }

  async function respondToIncomingCall(accept) {
    if (!currentIncomingCall) return;
    const petition = currentIncomingCall;
    answeredIncomingCalls.add(petition.requestId);
    hideIncomingCall();
    try {
      if (accept) await ensureMicrophonePermission();
      await QP.api('/api/respond-petition', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ requestId: petition.requestId, accept })
      });
      if (accept) {
        QP.navigate('voice');
        void refreshVoice();
      }
    } catch (error) {
      answeredIncomingCalls.delete(petition.requestId);
      syncIncomingCall(voiceStatus);
      QP.toast(error.message, 'error');
    }
  }

  document.addEventListener('DOMContentLoaded', () => {
    initVoiceDrawer();
    const androidRemoteOptions = document.getElementById('androidRemoteScreenOptions');
    if (androidRemoteOptions) androidRemoteOptions.hidden = !androidCapture;
    document.getElementById('androidRemoteAccessibility')?.addEventListener('click', () =>
      QP.api('/api/voice/remote-input/accessibility', { method: 'POST' }).catch(error => QP.toast(error.message, 'error')));
    for (const name of ['fullscreenchange', 'webkitfullscreenchange']) {
      document.addEventListener(name, () => {
        if (!fullscreenTile) return;
        if (currentFullscreenElement() === fullscreenTile) tileFullscreenMode = 'native';
        else if (tileFullscreenMode === 'native') clearTileFullscreen();
      });
    }
    document.addEventListener('keydown', event => {
      if (!fullscreenTile || document.querySelector('dialog[open]')) return;
      const remote = activeScreenStreams.get(fullscreenTile.dataset.streamPeerId)?.remoteInput;
      if (remote?.capturesKeyboard(event)) return;
      if (event.key === 'Escape') {
        event.preventDefault(); event.stopImmediatePropagation();
        const settings = fullscreenTile.querySelector('.modal-backdrop:not(.hidden)');
        if (settings) {
          if (settings.id === 'screenShareSettingsModal') closeScreenSettingsModal();
          else settings.querySelector('.modal-head button')?.click();
          return;
        }
        const volume = fullscreenTile.querySelector('.screen-tile-vol-group[open]');
        if (volume) {
          volume.open = false;
          volume.querySelector('summary').focus();
          return;
        }
        if (!remote?.pause()) exitTileFullscreen();
      }
      if (event.key === 'Tab') {
        const scope = fullscreenTile.querySelector('.modal-backdrop:not(.hidden)') || fullscreenTile;
        const controls = [...scope.querySelectorAll('button:not(:disabled),input:not(:disabled),select:not(:disabled),summary,.screen-tile-body')].filter(el => el.getClientRects().length && getComputedStyle(el).visibility === 'visible');
        const index = controls.indexOf(document.activeElement);
        if (controls.length && (index < 0 || event.shiftKey && index === 0 || !event.shiftKey && index === controls.length - 1)) {
          event.preventDefault(); controls[event.shiftKey ? controls.length - 1 : 0].focus();
        }
      }
    }, true);
    // Global Topbar & Call Bar Buttons
    const micBtn = document.getElementById('globalMicBtn');
    if (micBtn) micBtn.addEventListener('click', toggleMute);

    const deafenBtn = document.getElementById('globalDeafenBtn');
    if (deafenBtn) deafenBtn.addEventListener('click', toggleDeafen);

    const callMicBtn = document.getElementById('globalCallMicBtn');
    if (callMicBtn) callMicBtn.addEventListener('click', toggleMute);

    const callDeafenBtn = document.getElementById('globalCallDeafenBtn');
    if (callDeafenBtn) callDeafenBtn.addEventListener('click', toggleDeafen);

    initFloatingCall();

    // Llamadas "My Audio & Streaming" Panel Buttons
    const panelMicBtn = document.getElementById('voicePanelMicBtn');
    if (panelMicBtn) panelMicBtn.addEventListener('click', toggleMute);

    const panelDeafenBtn = document.getElementById('voicePanelDeafenBtn');
    if (panelDeafenBtn) panelDeafenBtn.addEventListener('click', toggleDeafen);

    const panelScreenBtn = document.getElementById('voicePanelScreenBtn');
    if (panelScreenBtn) panelScreenBtn.addEventListener('click', toggleScreenShare);
    document.getElementById('voiceLeaveBtn')?.addEventListener('click', hangupAll);
    const callSearch = document.getElementById('voiceContactSearch');
    const addContact = document.getElementById('voiceAddContactBtn');
    addContact?.addEventListener('click', () => {
      setVoiceDrawer(false);
      QP.openContactInvitation(addContact, { restore(accepted) {
        if (QP.currentPage !== 'voice') return;
        if (accepted) { callSearch.value = ''; void QP.getStatus(true).catch(() => {}); }
        setVoiceDrawer(true);
      }});
    });
    document.getElementById('voiceContactSearch')?.addEventListener('input', () => renderVoicePeers(QP.trusted(voiceStatus || {}), roomCallsList()));
    document.addEventListener('click', event => {
      document.querySelectorAll('.voice-person-menu[open]').forEach(menu => { if (!menu.contains(event.target)) menu.open = false; });
    });
    document.addEventListener('keydown', event => {
      if (event.key !== 'Escape') return;
      const menu = document.querySelector('.voice-person-menu[open]');
      if (menu) { menu.open = false; menu.querySelector('summary')?.focus(); event.preventDefault(); }
    });
    document.getElementById('voicePanelCameraBtn')?.addEventListener('click', toggleCamera);
    document.getElementById('voiceCameraPickerCancel')?.addEventListener('click', () => document.getElementById('voiceCameraPicker')?.close());
    document.getElementById('voiceCameraPickerForm')?.addEventListener('submit', async event => {
      event.preventDefault();
      readCameraChoice(document.getElementById('voiceCameraPickerSelect').value);
      document.getElementById('voiceCameraPicker').close();
      await startCamera();
    });
    navigator.mediaDevices?.addEventListener?.('devicechange', () => {
      if (document.getElementById('voiceCameraPicker')?.open) refreshCameraChoices('voiceCameraPickerSelect', document.getElementById('voiceCameraPickerSelect').value).catch(error => QP.toast(error.message, 'error'));
    });
    document.getElementById('voiceCameraSelect')?.addEventListener('change', event => {
      readCameraChoice(event.target.value);
      if (localVideoKind === 'camera') startCamera();
    });
    document.getElementById('voiceCameraFlipBtn')?.addEventListener('click', async () => {
      try{const cameras=await QP.api('/api/voice/cameras');if(cameras.length<2)return;cameraDeviceId=cameras[(cameras.findIndex(c=>c.id===cameraDeviceId)+1)%cameras.length].id;cameraSwitchPending=true;await startCamera();}catch(error){QP.toast(error.message,'error');}
    });

    // Incoming Call Banner Buttons
    const acceptCallBtn = document.getElementById('acceptIncomingCallBtn');
    if (acceptCallBtn) acceptCallBtn.addEventListener('click', () => void respondToIncomingCall(true));

    const declineCallBtn = document.getElementById('declineIncomingCallBtn');
    if (declineCallBtn) declineCallBtn.addEventListener('click', () => void respondToIncomingCall(false));

    // Device Selects
    const micSelect = document.getElementById('micSelect');
    if (micSelect) {
      micSelect.addEventListener('change', () => {
        setDevice('input', micSelect.value);
      });
    }

    const speakerSelect = document.getElementById('speakerSelect');
    if (speakerSelect) {
      speakerSelect.addEventListener('change', () => {
        setDevice('output', speakerSelect.value);
      });
    }

    // Master Volume
    const masterSlider = document.getElementById('masterVolumeSlider');
    if (masterSlider) {
      masterSlider.addEventListener('input', () => {
        const val = Number(masterSlider.value) / 100;
        setMasterVolume(val);
        const label = document.getElementById('masterVolumeLabel');
        if (label) label.textContent = `${masterSlider.value}%`;
      });
    }

    // Test Mic Button
    const testBtn = document.getElementById('testMicBtn');
    if (testBtn) testBtn.addEventListener('click', toggleTestMic);

    for (const tab of ['Video', 'Audio']) {
      const button = document.getElementById(`media${tab}Tab`);
      button?.addEventListener('click', () => selectMediaTab(tab.toLowerCase()));
      button?.addEventListener('keydown', event => {
        if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();
        const tabs = ['Video','Audio'].filter(name => !document.getElementById(`media${name}Tab`)?.disabled);
        const index = tabs.indexOf(tab);
        const next = event.key === 'Home' ? tabs[0] : event.key === 'End' ? tabs.at(-1) : tabs[(index + (event.key === 'ArrowLeft' ? tabs.length - 1 : 1)) % tabs.length];
        selectMediaTab(next.toLowerCase());
        document.getElementById(`media${next}Tab`)?.focus();
      });
    }
    document.getElementById('refreshMediaCapabilitiesBtn')?.addEventListener('click', async event => {
      event.target.disabled = true;
      try { await checkCaptureSetup(false); }
      finally { event.target.disabled = false; }
    });

    document.getElementById('saveOpusModalBtn')?.addEventListener('click', saveOpusModal);
    document.getElementById('retryVoiceAudioBtn')?.addEventListener('click', async () => {
      try {
        if (!activeCallsList().length) await toggleTestMic();
        else {
          await ensureMicrophonePermission();
          await setDevice('input', voiceState.currentInputDevice || 'default');
        }
      }
      catch (error) { QP.toast(error.message, 'error'); }
    });

    // Screen Settings Modal & Buttons
    const screenSettingsBtn = document.getElementById('voiceScreenSettingsBtn');
    if (screenSettingsBtn) screenSettingsBtn.addEventListener('click', () => openScreenSettingsModal('audio'));

    const screenGlobalSettingsBtn = document.getElementById('screenShareGlobalSettingsBtn');
    if (screenGlobalSettingsBtn) screenGlobalSettingsBtn.addEventListener('click', openScreenSettingsModal);

    const closeScreenBtn = document.getElementById('closeScreenModalBtn');
    if (closeScreenBtn) closeScreenBtn.addEventListener('click', () => closeScreenSettingsModal());

    const saveScreenBtn = document.getElementById('saveScreenModalBtn');
    if (saveScreenBtn) saveScreenBtn.addEventListener('click', () => saveScreenSettingsModal(false));
    document.getElementById('applyScreenModalBtn')?.addEventListener('click', () => saveScreenSettingsModal(true));
    document.getElementById('outgoingToneEnabled')?.addEventListener('change', event => void updateOutgoingTone({ enabled: event.target.checked }));
    document.getElementById('outgoingTonePreview')?.addEventListener('click', () => void updateOutgoingTone({ preview: true }));

    document.getElementById('remoteScreenRequestStartBtn')?.addEventListener('click', () => {
      const request = pendingRemoteScreen;
      if (!request) return;
      pendingRemoteScreen = null;
      document.getElementById('remoteScreenRequestBanner')?.classList.add('hidden');
      void startScreenShare(request.peerId, request.forControl);
    });

    for (const surface of ['settings', 'picker']) {
      const [resolution, fps, content] = qualityControls(surface);
      for (const control of [resolution, fps])
        control?.addEventListener('change', () => selectQuality(surface, true));
      content?.addEventListener('change', () => selectQuality(surface));
    }
    document.getElementById('screenBitrateSelect')?.addEventListener('change', () => { readNativeControls(); updateCaptureEncodingSummary(); });

    initCodecPicker();
    loadScreenShareSettings();
    loadNativeCapabilities();
    let codecTuning = {};
    try { codecTuning = JSON.parse(localStorage.getItem('qp_screen_codec_tuning') || '{}'); } catch {}
    const tuningFields = [['screenEncoderSelect','encoder'], ['screenEncoderPresetSelect','encoderPreset'], ['screenPresetSelect','preset'], ['screenRateControlSelect','rateControl'],
      ['screenGopInput','keyFrameIntervalMs'], ['screenBufferInput','bufferMs'], ['screenQualityInput','quality']];
    document.getElementById('screenAutomaticCodec')?.addEventListener('click', () => {
      screenShareConfig.codecExplicit = false;
      renderScreenQuality();
    });
    document.getElementById('screenCodecSelect')?.addEventListener('change', event => {
      screenShareConfig.codecExplicit = true;
      readNativeControls();
      codecTuning[screenShareConfig.codec] = Object.fromEntries(tuningFields.map(([, key]) => [key, screenShareConfig[key]]));
      readCodecSelection(event.target.value);
      Object.assign(screenShareConfig, { encoder: '', encoderPreset: '', preset: 'balanced', rateControl: 'cbr', quality: 23,
        keyFrameIntervalMs: 1000, bufferMs: 50 }, codecTuning[screenShareConfig.codec] || {});
      for (const [id, key] of tuningFields) {
        const el = document.getElementById(id);
        if (el) el.value = String(screenShareConfig[key]);
      }
      try { localStorage.setItem('qp_screen_codec_tuning', JSON.stringify(codecTuning)); } catch {}
      updateScreenCodecOptions();
    });
    for (const id of ['screenEncoderSelect', 'screenEncoderPresetSelect', 'screenPresetSelect', 'screenRateControlSelect']) {
      document.getElementById(id)?.addEventListener('change', () => {
        if (id === 'screenEncoderSelect' || id === 'screenEncoderPresetSelect') screenShareConfig.codecExplicit = true;
        readNativeControls();
        syncEncoderTuning();
        renderScreenQuality();
      });
    }

    // WebSocket Events
    if (window.QP && typeof QP.on === 'function') {
      QP.on('focus_voice_peer', data => {
        if (data?.peerId) startCall(data.peerId);
      });

      QP.on('screen_decoder_diagnostic', data => recordDecoderDiagnostic(data.peerId, {...data.config.diagnostic, supported:data.config.supported}, true));
      QP.on('screen_audio_error', data => {
        if (data.audioSessionId && data.audioSessionId !== screenAudioCapture.sessionId) return;
        stopScreenAudioCapture(); QP.toast(data.error || 'Se ha detenido el audio compartido.', 'error');
      });

      QP.on('screen_encoder_failed', async data => {
        if (androidCapture) { console.error('Captura Android detenida:', data.reason); QP.toast('La captura se ha detenido: ' + data.reason, 'error'); return; }
        if ((!nativeSharing && !nativeStartPending) || fallbackInProgress) return;
        const target = activeScreenTargetPeerId;
        nativeSharing = false;
        browserCaptureSelected = false;
        browserSourceBounds = null;
        voiceState.isScreenSharing = false;
        fallbackInProgress = true;
        if (screenShareConfig.backend === 'ffmpeg') {
          try { await stopScreenShare(); QP.toast('FFmpeg se ha detenido: ' + data.reason, 'error'); }
          finally { fallbackInProgress = false; }
          return;
        }
        QP.toast('FFmpeg se ha detenido: ' + data.reason + '. Intentando captura web.', 'warning');
        try { await stopScreenShare(); await startScreenShare(target); }
        finally { fallbackInProgress = false; }
      });
      QP.on('voice_vad', onVoiceVad);
      QP.on('voice_state', onVoiceStateUpdated);
      QP.on('voice_signal', onVoiceSignal);
      QP.on('screen_share_started', onScreenShareStarted);
      QP.on('screen_share_stopped', onScreenShareDetenido);
      QP.on('remote_input_state', data => { if (data.session?.incoming && fullscreenTile && currentFullscreenElement() === fullscreenTile) exitTileFullscreen(); });
      QP.on('screen_share_request', data => {
        QP.navigate('voice');
        pendingRemoteScreen = data;
        const banner = document.getElementById('remoteScreenRequestBanner');
        const label = document.getElementById('remoteScreenRequestText');
        if (label) label.textContent = data.forControl
          ? `${data.peerName || 'Un contacto'} solicita el control remoto. Comparte la pantalla para continuar.`
          : `${data.peerName || 'Un contacto'} solicita que compartas tu pantalla. Elige la ventana o monitor si el sistema lo pide.`;
        banner?.classList.remove('hidden');
        QP.toast(label?.textContent || 'Solicitud de pantalla recibida.');
      });
      QP.on('screen_share_request_denied', data =>
        QP.toast(`${data.peerName || 'El peer'} no ha autorizado peticiones para compartir su pantalla.`, 'error'));
      QP.on('screen_platform_consent', data =>
        QP.toast(`${data.peerName || 'El otro dispositivo'} solicita compartir tu pantalla. Confirma en Android para continuar.`));
      QP.on('screen_codec_capabilities', onScreenCodecCapabilities);
      QP.on('native_video_inventory', renderCodecCompatibility);
      QP.on('native_playback_changed', value => configureScreenAudioPlayback(value.bufferMs));
      QP.on('screen_reception', status => {
        if (!status?.peerId) return;
        screenReception.set(normalizePeerId(status.peerId), { status, at: performance.now() });
        renderScreenQuality();
      });
      QP.on('screen_frame', onScreenFrameReceived);
      QP.on('ws_binary', onWsBinaryReceived);
      QP.on('petition_received', petition => {
        if (!currentIncomingCall && isIncomingVoiceCall(petition)) showIncomingCall(petition);
      });
      QP.on('status_updated', status => {
        voiceStatus = status;
        syncIncomingCall(status);
        renderVoice();
      });
      QP.on('peer_connected', () => refreshVoice());
      QP.on('peer_disconnected', () => refreshVoice());
      QP.on('ws_status', event => {
        if (event?.connected && (QP.currentPage === 'voice' || callOperations.size || roomCallsList().length)) void refreshVoice();
      });
      QP.on('view_changed', data => {
        if (data?.page !== 'voice') {
          exitTileFullscreen();
          stopOwnedMicTest();
        }
        renderVoice();
        if (data && data.page === 'voice') refreshVoice();
      });
    }

    loadAudioDevices();
    refreshScreenCodecCapabilities();
    if (mediaEvidenceTimer) clearInterval(mediaEvidenceTimer);
    mediaEvidenceTimer = setInterval(() => {
      if (!document.hidden && document.querySelector('#screenShareSettingsModal:not(.hidden,[data-capture-recovery]) #mediaVideoPanel:not(.hidden), #screenNativeCaptureModal:not(.hidden)'))
        void refreshMediaEvidence();
    }, 2500);
    refreshVoice();
  });

  async function loadAudioDevices() {
    const controls = ['micSelect', 'speakerSelect'].map(id => document.getElementById(id)).filter(Boolean);
    controls.forEach(control => { control.disabled = true; });
    try {
      const res = await QP.api('/api/voice/devices');
      if (!res) return;

      const micSelect = document.getElementById('micSelect');
      if (micSelect && Array.isArray(res.inputs)) {
        QP.clear(micSelect);
        res.inputs.forEach(dev => {
          const opt = document.createElement('option');
          opt.value = dev.id;
          opt.textContent = dev.id === 'default' ? 'Predeterminado del sistema' : dev.name;
          if (dev.id === res.currentInput) opt.selected = true;
          micSelect.appendChild(opt);
        });
      }

      const speakerSelect = document.getElementById('speakerSelect');
      if (speakerSelect && Array.isArray(res.outputs)) {
        QP.clear(speakerSelect);
        res.outputs.forEach(dev => {
          const opt = document.createElement('option');
          opt.value = dev.id;
          opt.textContent = dev.id === 'default' ? 'Predeterminado del sistema' : dev.name;
          if (dev.id === res.currentOutput) opt.selected = true;
          speakerSelect.appendChild(opt);
        });
      }
      audioDeviceFeedback = '';
    } catch (e) { audioDeviceFeedback = 'No se pudieron consultar los dispositivos: ' + e.message; }
    finally {
      controls.forEach(control => { control.disabled = !control.options.length; });
      renderVoice();
    }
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

  async function setDevice(type, deviceId) {
    const control = document.getElementById(type === 'input' ? 'micSelect' : 'speakerSelect');
    if (control) control.disabled = true;
    audioDeviceFeedback = 'Aplicando dispositivo…';
    renderVoice();
    try {
      const result = await QP.api('/api/voice/device', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ type, deviceId })
      });
      await refreshVoice();
      if (result?.deviceId && control) control.value = result.deviceId;
      const device = control?.selectedOptions[0]?.textContent;
      const label = type === 'input' ? 'Micrófono' : 'Salida';
      audioDeviceFeedback = device ? `${label} seleccionado · ${device}` : `${label} actualizado.`;
    } catch (e) {
      await loadAudioDevices();
      audioDeviceFeedback = e.message;
    } finally {
      if (control) control.disabled = !control.options.length;
      renderVoice();
    }
  }

  async function refreshVoice() {
    try {
      const netPromise = (QP.state && QP.state.status) ? Promise.resolve(QP.state.status) : (QP.getStatus ? QP.getStatus() : QP.api('/api/status'));
      const revision = outgoingRevision;
      const stateRevision = voiceStateRevision;
      const [status, state, outgoing] = await Promise.all([
        netPromise,
        QP.api('/api/voice/state').catch(() => null),
        QP.api('/api/voice/outgoing').catch(() => null)
      ]);
      const latestStatus = QP.state?.status || status;
      syncIncomingCall(latestStatus);
      if (stateRevision === voiceStateRevision) {
        voiceStatus = state && Array.isArray(state.activeCalls)
          ? { ...latestStatus, activeVoiceCalls: state.activeCalls } : latestStatus;
      }
      if (revision === outgoingRevision && Array.isArray(outgoing)) {
        for (const [peerId, operation] of callOperations) {
          if (operation.attemptId && operation.state !== 'failed' && operation.state !== 'cancelling' &&
              !outgoing.some(attempt => attempt.attemptId === operation.attemptId)) callOperations.delete(peerId);
        }
        for (const attempt of outgoing) updateOutgoingAttempt({...attempt, signal: 'call-' + attempt.state});
      }
      if (state && stateRevision === voiceStateRevision) {
        voiceState = state;
        nativeSharing = !!state.isNativeScreenSharing;
        syncNativeScreenState(state);
        if (nativeSharing) activeScreenTargetPeerId = state.screenShareTargetPeerId || null;
        if (Array.isArray(state.activeCalls)) {
          state.activeCalls.forEach(c => {
            localPeerVolumes.set(c.peerId, c.volume);
            localPeerMutes.set(c.peerId, c.muted);
            localOutboundMutes.set(c.peerId, !!c.outboundMuted);
            localScreenAllowed.set(c.peerId, c.screenShareAllowed !== false);
            updateRemoteScreenCodecCapabilities(c);
          });
        }
      }
      syncCodecParticipants();
      renderVoice();
    } catch (e) {
      console.warn('Error refreshing voice status', e);
    }
  }

  function onVoiceStateUpdated(state) {
    if (!state) return;
    voiceStateRevision++;
    voiceState = state;
    if (Array.isArray(state.activeCalls)) {
      voiceStatus = { ...(voiceStatus || QP.state?.status), activeVoiceCalls: state.activeCalls };
      for (const [key, item] of decoderWarnings) if (!state.activeCalls.some(call => normalizePeerId(call.peerId) === item.peerId)) decoderWarnings.delete(key);
      renderDecoderWarnings();
    }
    nativeSharing = !!state.isNativeScreenSharing;
    syncNativeScreenState(state);
    if (nativeSharing) activeScreenTargetPeerId = state.screenShareTargetPeerId || null;
    if (Array.isArray(state.activeCalls)) {
      state.activeCalls.forEach(c => {
        localPeerVolumes.set(c.peerId, c.volume);
        localPeerMutes.set(c.peerId, c.muted);
        localOutboundMutes.set(c.peerId, !!c.outboundMuted);
        localScreenAllowed.set(c.peerId, c.screenShareAllowed !== false);
        updateRemoteScreenCodecCapabilities(c);
      });
    }
    syncCodecParticipants();
    renderVoice();
  }

  function onVoiceSignal(data) {
    if (!data) return;
    if (data.attemptId) {
      outgoingRevision++;
      updateOutgoingAttempt(data);
      renderVoice();
      return;
    }
    voiceStateRevision++;
    voiceSignalVersions.set(data.peerId, (voiceSignalVersions.get(data.peerId) || 0) + 1);
    const operation = callOperations.get(data.peerId);
    if (data.signal === 'call-established') {
      outgoingRevision++;
      if (currentIncomingCall?.peerId === data.peerId) hideIncomingCall();
      const reconnected = voiceState.logicalCalls?.some(call => call.peerId === data.peerId && call.reconnecting);
      if (operation?.state !== 'cancelling') {
        if (operation) callOperations.delete(data.peerId);
        if (!activeCallsList().some(call => call.peerId === data.peerId)) {
          voiceStatus = { ...(voiceStatus || QP.state?.status), activeVoiceCalls: [...activeCallsList(), {
            peerId: data.peerId, peerName: resolvePeerName(data.peerId)
          }] };
        }
        renderVoice();
        if (QP.currentPage !== 'voice' && !reconnected) QP.toast('Llamada conectada', 'success');
      }
      refreshVoice();
    } else if (data.signal === 'call-ended' || data.signal === 'call-failed') {
      remoteScreenCodecCapabilities.delete(normalizePeerId(data.peerId));
      decoderDiagnostics.delete('remote:' + normalizePeerId(data.peerId));
      decoderDiagnostics.delete('local:' + normalizePeerId(data.peerId));
      if (operation && ['preparing', 'connecting', 'pending'].includes(operation.state)) operation.state = 'failed';
      if (operation?.state === 'cancelling') operation.ended = true;
      talkingPeers.delete(data.peerId);
      if (voiceStatus?.activeVoiceCalls) voiceStatus.activeVoiceCalls = voiceStatus.activeVoiceCalls.filter(call => call.peerId !== data.peerId);
      if (!activeCallsList().length) void stopScreenShare();
      if (currentIncomingCall?.peerId === data.peerId) hideIncomingCall();
      removeScreenTile(data.peerId);
      renderVoice();
      refreshVoice();
    }
  }

  function updateOutgoingAttempt({ peerId, attemptId, signal, reason }) {
    const state = signal === 'call-connecting' || signal === 'call-accepted' ? 'connecting' : signal === 'call-pending' ? 'pending' : null;
    let operation = callOperations.get(peerId);
    if (operation?.request && !operation.attemptId) {
      operation.signals?.set(attemptId, { peerId, attemptId, signal, reason });
      return;
    }
    if (state && (!operation || (operation.state === 'failed' && operation.attemptId !== attemptId))) {
      if (activeCallsList().some(call => call.peerId === peerId)) return;
      operation = { attemptId, state };
      callOperations.set(peerId, operation);
    }
    if (!operation || operation.attemptId !== attemptId) return;
    if (state) {
      if (operation.state === 'connecting' || operation.state === 'pending') operation.state = state;
    } else if (operation.state === 'cancelling') {
      operation.ended = true;
    } else if (signal === 'call-cancelled') {
      callOperations.delete(peerId);
    } else {
      operation.state = 'failed';
      operation.reason = reason;
    }
  }

  function onVoiceVad(data) {
    if (!data) return;
    const wasSpeaking = data.isLocal ? localSpeaking : talkingPeers.has(data.peerId);
    if (data.isLocal) {
      const meter = document.getElementById('micMeter');
      if (meter) {
        const pct = Math.min(100, Math.round(data.level * 100));
        meter.style.width = `${pct}%`;
      }
      localSpeaking = !!data.speaking;
      updateLocalSpeaking();
    } else if (data.peerId) {
      if (data.speaking) talkingPeers.add(data.peerId);
      else talkingPeers.delete(data.peerId);
      const stream = activeScreenStreams.get(normalizePeerId(data.peerId));
      stream?.cardEl.classList.toggle('is-speaking', !!data.speaking);
      const peerCard = document.querySelector(`[data-call-peer-id="${data.peerId}"]`);
      if (peerCard) {
        peerCard.classList.toggle('is-speaking', !!data.speaking);
        const avatar = peerCard.querySelector('.avatar');
        const badge = peerCard.querySelector('.live-badge');
        if (data.speaking) {
          avatar?.classList.add('talking');
          if (badge) {
            badge.className = 'voice-participant-status live-badge talking-badge';
            badge.textContent = 'Hablando';
          }
        } else {
          avatar?.classList.remove('talking');
          if (badge) {
            badge.className = 'voice-participant-status live-badge';
            badge.textContent = 'En llamada';
          }
        }
      }
    }
    if (wasSpeaking !== (data.isLocal ? localSpeaking : talkingPeers.has(data.peerId)))
      renderFloatingCallSpeaker(activeCallsList());
  }

  function activeCallsList() {
    return voiceStatus?.activeVoiceCalls || [];
  }

  function roomCallsList() {
    const calls = new Map(activeCallsList().map(call => [call.peerId, call]));
    for (const logical of voiceState.logicalCalls || []) {
      if (logical.reconnecting || calls.has(logical.peerId))
        calls.set(logical.peerId, { ...calls.get(logical.peerId), ...logical });
    }
    return [...calls.values()];
  }

  function updateRoomDuration(calls) {
    const timer = document.getElementById('voiceRoomDuration');
    if (!timer) return;
    const times = calls.map(call => call.startedAtUnixMs).filter(value => Number.isFinite(value) && value > 0);
    roomStartedAt = times.length ? Math.min(...times) : null;
    timer.hidden = roomStartedAt === null;
    if (timer.hidden) {
      clearInterval(roomDurationTimer);
      roomDurationTimer = null;
      return;
    }
    update();
    roomDurationTimer ??= setInterval(update, 1000);

    function update() {
      const seconds = Math.max(0, Math.floor((Date.now() - roomStartedAt) / 1000));
      const parts = [Math.floor(seconds / 60) % 60, seconds % 60].map(value => String(value).padStart(2, '0'));
      if (seconds >= 3600) parts.unshift(String(Math.floor(seconds / 3600)));
      const duration = parts.join(':');
      if (timer.textContent !== duration) timer.textContent = duration;
    }
  }

  function updateLocalSpeaking() {
    if (voiceState.isMuted || voiceState.captureRunning === false || voiceState.captureError || !activeCallsList().length) localSpeaking = false;
    const self = document.querySelector('.voice-self-tile');
    self?.classList.toggle('is-speaking', localSpeaking);
    document.getElementById('voiceSelfAvatar')?.classList.toggle('talking', localSpeaking);
    for (const entry of activeScreenStreams.values()) if (entry.isLocal) entry.cardEl.classList.toggle('is-speaking', localSpeaking);
    const status = self?.querySelector('.voice-self-status');
    if (status) status.textContent = !activeCallsList().length ? 'En la sala' :
      voiceState.isMuted ? 'Micrófono silenciado' : localSpeaking ? 'Hablando' : 'Micrófono activo';
  }

  function syncMediaSettingsVisibility(calls) {
    document.getElementById('voiceScreenSettingsBtn')?.classList.remove('hidden');
    document.getElementById('screenShareGlobalSettingsBtn')?.classList.toggle('hidden', !calls.length);
  }

  function renderVoice() {
    const connected = activeCallsList().filter(call => !voiceState.logicalCalls?.some(logical => logical.peerId === call.peerId && logical.reconnecting));
    const calls = roomCallsList();
    for (const {peerId} of calls) {
      if (callOperations.get(peerId)?.state !== 'cancelling') callOperations.delete(peerId);
    }
    syncMediaSettingsVisibility(calls);
    const peers = QP.trusted(voiceStatus || QP.state?.status || {});
    const apply = document.getElementById('applyScreenModalBtn');
    const save = document.getElementById('saveScreenModalBtn');
    if (apply && save) {
      const portalStream = (voiceState.nativeSettings?.Source ?? voiceState.nativeSettings?.source ?? screenShareConfig.source) === 'wayland-portal';
      apply.hidden = !nativeSharing || settingsReturnToPicker || portalStream;
      save.classList.toggle('primary', apply.hidden);
      apply.disabled = save.disabled = videoSettingsPending || !!videoStopPending;
    }
    const microphoneFailed = !!voiceState.captureError || (connected.length > 0 && voiceState.captureRunning === false);

    const audioStatus = document.getElementById('voiceAudioStatus');
    const audioStatusText = voiceState.captureError || voiceState.playbackError || audioDeviceFeedback ||
      (micTestPending ? 'Preparando la prueba de micrófono…' : voiceState.isTestLoopback ? 'Prueba activa. Habla para escucharte en tu dispositivo.' : '') ||
      (voiceState.captureRunning ? 'Micrófono abierto y capturando audio.' : 'El micrófono se abrirá al llamar o al iniciar una prueba.');
    if (audioStatus && audioStatus.textContent !== audioStatusText) audioStatus.textContent = audioStatusText;
    // Badges & Top Actions
    QP.setText('voiceBadge', String(calls.length));
    const voiceBadge = document.getElementById('voiceBadge');
    if (voiceBadge) {
      if (calls.length > 0) voiceBadge.classList.remove('hidden');
      else voiceBadge.classList.add('hidden');
    }

    const backendBadge = document.getElementById('audioBackendBadge');
    if (backendBadge && voiceState.backendName) {
      backendBadge.textContent = voiceState.backendName;
    }

    // 1. Global Topbar Buttons
    const micBtn = document.getElementById('globalMicBtn');
    if (micBtn) {
      micBtn.textContent = voiceState.isMuted ? '🔇' : '🎙️';
      micBtn.className = `btn sm ${voiceState.isMuted || microphoneFailed ? 'danger' : 'green'}`;
      micBtn.title = microphoneFailed ? (voiceState.captureError || 'El micrófono no está capturando audio') : voiceState.isMuted ? 'Micrófono silenciado' : 'Micrófono preparado';
    }

    const deafenBtn = document.getElementById('globalDeafenBtn');
    if (deafenBtn) {
      deafenBtn.textContent = voiceState.isDeafened ? '🔇' : '🎧';
      deafenBtn.className = `btn sm ${voiceState.isDeafened ? 'danger' : 'green'}`;
      deafenBtn.title = voiceState.isDeafened ? 'Audio silenciado: no escuchas a los participantes' : 'Audio de la llamada activado';
    }

    // One predictable control dock; state changes do not change button size.
    const cameraActive = localVideoKind === 'camera' && (nativeSharing || voiceState.isScreenSharing || !!screenStream);
    const screenActive = localVideoKind !== 'camera' && (!!screenStream || !!voiceState.isScreenSharing);
    setVoiceControl('Mic', 'mic', 'Micrófono', microphoneFailed ? 'Micrófono no disponible: abre Ajustes para reintentarlo' : voiceState.isMuted ? 'Activar micrófono' : 'Silenciar micrófono', voiceState.isMuted || microphoneFailed ? 'is-muted' : '');
    setVoiceControl('Deafen', 'headphones', 'Audio', voiceState.isDeafened ? 'Activar audio de la llamada' : 'Silenciar audio de la llamada', voiceState.isDeafened ? 'is-muted' : '');
    setVoiceControl('Camera', 'camera', 'Cámara', cameraActive ? 'Desactivar cámara' : 'Activar cámara', cameraActive ? 'is-on' : '');
    setVoiceControl('Screen', 'screen', 'Pantalla', screenActive ? 'Dejar de compartir pantalla' : 'Compartir pantalla', screenActive ? 'is-on' : '');
    for (const id of ['voicePanelCameraBtn', 'voicePanelScreenBtn']) {
      const button = document.getElementById(id); if (button) button.disabled = videoStartPending || !!videoStopPending || cameraPickerPending || !connected.length;
      if (button && !connected.length) button.title = 'Disponible durante una llamada conectada';
    }
    const stage = document.querySelector('.voice-stage');
    stage?.classList.toggle('has-session-controls', calls.length > 0);
    stage?.classList.toggle('has-outgoing-calls', callOperations.size > 0);
    const leave = document.getElementById('voiceLeaveBtn');
    if (leave) {
      const restoreFocus = leave === document.activeElement;
      leave.disabled = !calls.length;
      leave.parentElement.hidden = leave.disabled;
      if (leave.disabled && restoreFocus) document.getElementById('voiceStartCallBtn')?.focus({ preventScroll: true });
    }
    for (const id of ['voicePanelMicBtn', 'voicePanelDeafenBtn', 'voicePanelCameraBtn', 'voicePanelScreenBtn']) {
      const button = document.getElementById(id);
      if (button) button.hidden = !calls.length;
    }
    document.getElementById('voiceCameraOptions')?.classList.toggle('hidden', !cameraActive && !cameraSwitchPending);
    document.getElementById('voiceCameraFlipBtn')?.classList.toggle('hidden', !androidCapture);
    const cameraFlip = document.getElementById('voiceCameraFlipBtn');
    if (cameraFlip) {
      cameraFlip.textContent = cameraSwitchPending ? 'Cambiando cámara…' : 'Cambiar cámara';
      cameraFlip.title = 'Cambiar a la siguiente cámara del dispositivo';
      cameraFlip.setAttribute('aria-label', cameraFlip.title);
    }
    for (const id of ['voiceCameraSelect', 'voiceCameraFlipBtn']) {
      const control = document.getElementById(id); if (control) control.disabled = videoStartPending || videoSettingsPending || !!videoStopPending;
    }
    if (!calls.length && document.getElementById('voiceCameraPicker')?.open) document.getElementById('voiceCameraPicker').close();
    if (!calls.length && document.getElementById('androidScreenSharePicker')?.open) document.getElementById('androidScreenSharePicker').close();
    stage?.classList.toggle('in-call', connected.length > 0);
    stage?.classList.toggle('is-reconnecting', calls.some(call => call.reconnecting));
    const roomStatus = document.getElementById('voiceRoomStatus');
    const roomLabel = calls.length ? (connected.length ? 'En llamada' : 'Reconectando…') : callOperations.size ? 'Llamadas' : 'Listo para llamar';
    if (roomStatus && roomStatus.textContent !== roomLabel) roomStatus.textContent = roomLabel;
    QP.setText('voiceRoomCount', calls.length ? `${calls.length + 1} participantes` : '');
    updateRoomDuration(calls);
    const start = document.getElementById('voiceStartCallBtn');
    if (start) {
      const buttonLabel = calls.length ? 'Añadir persona' : 'Llamar a alguien';
      start.setAttribute('aria-label', buttonLabel);
      start.title = buttonLabel;
      const caption = start.querySelector('span');
      if (caption.textContent !== buttonLabel) caption.textContent = buttonLabel;
      if (!calls.length && callOperations.size && start.getAttribute('aria-expanded') === 'true') setVoiceDrawer(false);
      start.hidden = !calls.length && callOperations.size > 0;
      const action = document.getElementById(calls.length ? 'voiceDockInvite' : 'voiceIdleCallAction');
      if (action && start.parentElement !== action) {
        const restoreFocus = start === document.activeElement;
        action.append(start);
        if (restoreFocus && !start.hidden) start.focus({ preventScroll: true });
      }
    }
    const dockHint = microphoneFailed ? 'El micrófono necesita atención. Abre Ajustes.' : voiceState.isMuted ? 'Tu micrófono está silenciado' : '';
    QP.setText('voiceDockHint', dockHint);
    const dockHintElement = document.getElementById('voiceDockHint');
    if (dockHintElement) dockHintElement.hidden = !calls.length || !dockHint;

    const floatingCall = document.getElementById('floatingCall');
    if (floatingCall) {
      floatingCall.hidden = !calls.length || QP.currentPage === 'voice' || document.body.dataset.page === 'voice';
      if (!floatingCall.hidden) {
        updateGlobalCallControl('globalCallMicBtn', 'mic', voiceState.isMuted, voiceState.isMuted ? 'Activar micrófono' : 'Silenciar micrófono');
        updateGlobalCallControl('globalCallDeafenBtn', 'headphones', voiceState.isDeafened, voiceState.isDeafened ? 'Activar audio de la llamada' : 'Silenciar audio de la llamada');
      }
    }

    // Test Mic Button text
    const testBtn = document.getElementById('testMicBtn');
    const retryMic = document.getElementById('retryVoiceAudioBtn');
    if (retryMic) {
      retryMic.classList.toggle('hidden', !microphoneFailed);
      retryMic.hidden = !microphoneFailed;
      retryMic.disabled = micTestPending;
    }
    if (testBtn) {
      testBtn.textContent = voiceState.isTestLoopback ? 'Detener prueba' : 'Probar micrófono';
      testBtn.className = voiceState.isTestLoopback ? 'btn danger' : 'btn';
      testBtn.disabled = micTestPending || (calls.length > 0 && !voiceState.isTestLoopback);
      testBtn.hidden = microphoneFailed || (calls.length > 0 && !voiceState.isTestLoopback);
      testBtn.classList.toggle('hidden', testBtn.hidden);
    }

    // Master Volume Slider
    const masterSlider = document.getElementById('masterVolumeSlider');
    if (masterSlider && document.activeElement !== masterSlider) {
      const pct = Math.round((voiceState.masterVolume ?? 1.0) * 100);
      masterSlider.value = String(pct);
      const label = document.getElementById('masterVolumeLabel');
      if (label) label.textContent = `${pct}%`;
    }

    for (const id of talkingPeers) if (!calls.some(call => call.peerId === id)) talkingPeers.delete(id);
    renderActiveCalls(calls, peers);
    renderVoicePeers(peers, calls);
    renderScreenQuality();
    updateLocalSpeaking();
    renderFloatingCallSpeaker(calls);
    for (const entry of activeScreenStreams.values()) paintScreenAvatar(entry);
  }

  function renderActiveCalls(calls, peers) {
    const host = document.getElementById('activeCalls');
    if (!host) return;
    const ids = new Set([...calls.map(call => call.peerId), ...callOperations.keys()]);
    document.getElementById('voiceCallEmpty')?.classList.toggle('hidden', ids.size > 0);
    host.dataset.count = String(calls.length ? calls.length + 1 : ids.size);
    for (const [id, entry] of participantCards) if (!ids.has(id)) { entry.menu.remove(); entry.card.remove(); participantCards.delete(id); }
    if (!ids.size) { document.querySelector('.voice-self-tile')?.remove(); updateGridState(); return; }
    for (const id of ids) {
      const operation = callOperations.get(id);
      const call = calls.find(item => item.peerId === id);
      const peer = peers.find(p => p.id === id) || operation?.peer || { id, name: call?.peerName || 'Contacto' };
      let entry = participantCards.get(peer.id);
      if (!entry) {
        const card = QP.el('article', 'voice-participant'); card.dataset.callPeerId = peer.id;
        const avatar = QP.el('div', 'avatar voice-participant-avatar', QP.initials(peer.name));
        QP.paintAvatar?.(avatar, peer, voiceStatus, 'voice-call');
        const name = QP.el('strong', 'voice-participant-name', peer.name);
        const status = QP.el('span', 'voice-participant-status live-badge');
        const meta = QP.el('span', 'voice-participant-meta');
        const flags = QP.el('div', 'voice-participant-flags');
        const menu = document.createElement('details'); menu.className = 'voice-person-menu';
        const summary = document.createElement('summary'); summary.title = 'Opciones de ' + peer.name; summary.setAttribute('aria-label', summary.title); summary.append(voiceIcon('more'));
        const panel = QP.el('div', 'voice-person-popover');
        const heading = QP.el('strong', 'voice-person-heading', peer.name); panel.append(heading);
        const volume = QP.el('label', 'voice-person-volume'); const value = QP.el('output', '', '100%');
        const volumeHead = QP.el('span', 'voice-volume-heading'); volumeHead.append(QP.el('span', '', 'Volumen'), value);
        const slider = document.createElement('input'); slider.type = 'range'; slider.min = '0'; slider.max = '200'; slider.step = '5'; slider.setAttribute('aria-label', 'Volumen de ' + peer.name);
        slider.addEventListener('input', () => { value.textContent = slider.value + '%'; setPeerVolume(peer.id, Number(slider.value) / 100); });
        volume.append(volumeHead, slider); panel.append(volume);
        const action = (icon, label, handler, toggle = false) => {
          const button = document.createElement('button'); button.type = 'button'; button.className = 'voice-menu-action';
          button.append(voiceIcon(icon), QP.el('span', '', label));
          if (toggle) button.setAttribute('aria-pressed', 'false');
          button.addEventListener('click', () => { if (!toggle) menu.open = false; handler(peer.id); }); panel.append(button); return button;
        };
        const mute = action('headphones', 'Silenciar a esta persona', togglePeerMute, true);
        const outbound = action('mic', 'Silenciar mi voz para ella', toggleOutboundMute, true);
        const screen = action('screen', 'Permitir que vea mi vídeo', togglePeerScreenShare, true);
        const divider = QP.el('div', 'voice-menu-divider'); panel.append(divider);
        const devices = action('camera', 'Usar su cámara o micrófono', peerId => {
          summary.focus({preventScroll:true});
          QP.openVirtualDevices(peerId);
        });
        devices.setAttribute('aria-haspopup', 'dialog');
        devices.setAttribute('aria-controls', 'virtualDevicePicker');
        devices.hidden = true;
        action('screen', 'Pedir que comparta pantalla', requestPeerScreenShare);
        action('screen', 'Solicitar control remoto', peerId => globalThis.QuicNetRemoteInput?.requestWithCapture(peerId));
        action('settings', 'Reproducción de vídeo', () => { summary.focus(); openScreenSettingsModal('video', true); });
        action('settings', 'Ajustes de su transmisión', openRemoteScreenSettings);
        const hangupButton = action('hangup', 'Finalizar esta llamada', hangup); hangupButton.classList.add('is-danger');
        menu.append(summary, panel);
        menu.addEventListener('toggle', () => {
          if (!menu.open) return;
          devices.hidden = document.getElementById('virtualDeviceOpen')?.hidden !== false;
          document.querySelectorAll('.voice-person-menu[open]').forEach(other => { if (other !== menu) other.open = false; });
          positionPeerMenu(menu);
        });
        const callActions = QP.el('div', 'voice-outgoing-actions');
        const retry = QP.el('button', 'btn primary', 'Volver a llamar'); retry.type = 'button';
        const cancel = QP.el('button', 'btn', 'Cancelar llamada'); cancel.type = 'button';
        retry.addEventListener('click', () => { startCall(id); cancel.focus({preventScroll:true}); });
        cancel.addEventListener('click', () => void hangup(id, { restoreFocus: true }));
        callActions.append(retry, cancel);
        card.append(menu, avatar, name, status, flags, meta, callActions); host.append(card);
        entry = { card, menu, avatar, name, status, meta, flags, heading, summary, mute, outbound, screen, slider, value, callActions, retry, cancel }; participantCards.set(peer.id, entry);
      }
      entry.name.textContent = peer.name; entry.heading.textContent = peer.name;
      QP.paintAvatar?.(entry.avatar, peer, voiceStatus, 'voice-call');
      const focusWasInActions = entry.callActions.contains(document.activeElement);
      entry.menu.hidden = entry.flags.hidden = entry.meta.hidden = !!operation;
      entry.callActions.hidden = !operation;
      entry.card.classList.toggle('is-outgoing', !!operation);
      entry.card.classList.toggle('is-waiting', !!operation && operation.state !== 'failed' && operation.state !== 'cancelling');
      entry.status.classList.toggle('live-badge', !operation);
      if (operation) {
        const failed = operation.state === 'failed';
        const cancelling = operation.state === 'cancelling';
        const label = operation.reason || outgoingLabels[operation.state];
        entry.status.setAttribute('aria-live', 'polite');
        if (entry.status.textContent !== label) entry.status.textContent = label;
        entry.retry.hidden = !failed;
        entry.retry.setAttribute('aria-label', `Volver a llamar a ${peer.name}`);
        entry.cancel.setAttribute('aria-disabled', String(cancelling));
        entry.cancel.textContent = failed ? 'Cerrar' : 'Cancelar llamada';
        entry.cancel.setAttribute('aria-label', failed ? `Cerrar intento con ${peer.name}` : `Cancelar llamada a ${peer.name}`);
        continue;
      }
      if (focusWasInActions) entry.summary.focus({preventScroll:true});
      entry.status.removeAttribute('aria-live');
      entry.summary.setAttribute('aria-label', 'Opciones de ' + peer.name);
      entry.summary.title = 'Opciones de ' + peer.name;
      entry.meta.textContent = Number.isFinite(peer.ping) ? `${Math.round(peer.ping)} ms` : '';
      entry.slider.setAttribute('aria-label', 'Volumen de ' + peer.name);
      const speaking = !call?.reconnecting && talkingPeers.has(peer.id);
      entry.avatar.classList.toggle('talking', speaking);
      entry.card.classList.toggle('is-speaking', speaking);
      const label = call?.reconnecting ? 'Reconectando…' : speaking ? 'Hablando' : 'En llamada';
      if (entry.status.textContent !== label) entry.status.textContent = label;
      entry.mute.setAttribute('aria-pressed', String(!!localPeerMutes.get(peer.id)));
      entry.outbound.setAttribute('aria-pressed', String(!!localOutboundMutes.get(peer.id)));
      entry.screen.setAttribute('aria-pressed', String(localScreenAllowed.get(peer.id) !== false));
      const flagState = [!!localPeerMutes.get(peer.id), !!localOutboundMutes.get(peer.id), localScreenAllowed.get(peer.id) === false];
      if (entry.flags.dataset.state !== String(flagState)) {
        entry.flags.replaceChildren();
        [['headphones', 'Audio silenciado para ti'], ['mic', 'Tu micrófono está silenciado para esta persona'], ['screen', 'No puede ver tu vídeo']].forEach(([icon, label], index) => {
          if (!flagState[index]) return;
          const marker = document.createElement('span'); marker.title = label; marker.setAttribute('aria-label', label); marker.setAttribute('role', 'img'); marker.append(voiceIcon(icon, true)); entry.flags.append(marker);
        });
        entry.flags.dataset.state = String(flagState);
      }
      if (document.activeElement !== entry.slider) entry.slider.value = String(Math.round((localPeerVolumes.get(peer.id) ?? 1) * 100));
      entry.value.textContent = entry.slider.value + '%';
    }
    let self = document.querySelector('.voice-self-tile');
    if (!calls.length) {
      self?.remove();
      updateGridState();
      return;
    }
    if (!self) {
      self = QP.el('article', 'voice-participant voice-self-tile');
      const avatar = QP.el('div', 'avatar voice-participant-avatar local-avatar'); avatar.id = 'voiceSelfAvatar'; avatar.append(voiceIcon('user'));
      self.append(avatar, QP.el('strong', 'voice-participant-name', 'Tú'), QP.el('span', 'voice-self-status'));
      host.append(self);
    }
    if (voiceStatus?.node) QP.paintAvatar?.(document.getElementById('voiceSelfAvatar'), voiceStatus.node, voiceStatus, 'voice-self');
    self.classList.toggle('is-muted', !!voiceState.isMuted);
    updateGridState();
  }

  function renderVoicePeers(peers, calls) {
    const box = document.getElementById('voicePeers'); if (!box) return;
    const field = document.getElementById('voiceContactSearch');
    const loaded = !!(voiceStatus || QP.state?.status);
    field.closest('label').hidden = loaded && peers.length === 0;
    document.getElementById('voiceAddContactBtn').hidden = !loaded || peers.length > 0;
    const search = (peers.length ? field?.value || '' : '').trim().toLocaleLowerCase();
    const filtered = peers.filter(peer => (peer.name || 'Contacto').toLocaleLowerCase().includes(search))
      .sort((a, b) => (a.name || '').localeCompare(b.name || '') || a.id.localeCompare(b.id));
    if (!filtered.length) {
      if (!box.querySelector('.voice-no-contacts')) {
        box.replaceChildren(QP.el('p', 'voice-no-contacts'));
        box.firstElementChild.setAttribute('role', 'status');
      }
      const message = !loaded ? 'Cargando contactos…' : peers.length ? 'No hay contactos con ese nombre.' : 'Añade un contacto de confianza para llamar.';
      if (box.firstElementChild.textContent !== message) box.firstElementChild.textContent = message;
      if (search && !box.querySelector('button')) box.append(QP.button('Limpiar búsqueda', '', () => {
        field.value = ''; field.dispatchEvent(new Event('input')); field.focus();
      }));
      if (!search) box.querySelector('button')?.remove();
      return;
    }
    const focused = box.contains(document.activeElement) ? document.activeElement : null;
    const existing = new Map([...box.children].filter(row => row.dataset.peerId).map(row => [row.dataset.peerId, row]));
    const keep = new Set(filtered.map(peer => peer.id));
    for (const row of [...box.children]) if (!keep.has(row.dataset.peerId)) row.remove();
    for (const [index, peer] of filtered.entries()) {
      const call = calls.find(item => item.peerId === peer.id);
      const inCall = !!call;
      const callState = callOperations.get(peer.id)?.state;
      const cancelling = callState === 'cancelling';
      const calling = !!callState && callState !== 'failed' && !cancelling;
      let row = existing.get(peer.id);
      if (!row) {
        row = QP.el('div', 'voice-contact'); row.dataset.peerId = peer.id;
        const copy = QP.el('div', 'voice-contact-copy');
        copy.append(QP.identity.createCapsule(peer, {snapshot: voiceStatus, slot: 'voice-peer', size: 'compact'}), QP.el('span', 'voice-contact-status'));
        const action = QP.el('button', 'voice-contact-call'); action.type = 'button';
        action.addEventListener('click', () => {
          const current = callOperations.get(peer.id)?.state;
          if (current && current !== 'failed') void hangup(peer.id);
          else {
            if (!activeCallsList().length) setVoiceDrawer(false);
            startCall(peer.id);
          }
        });
        row.append(copy, action);
      }
      QP.identity.updateCapsule(row.querySelector('.ci'), peer, {snapshot: voiceStatus});
      const status = row.querySelector('.voice-contact-status');
      status.classList.toggle('is-connected', inCall);
      const presence = QP.userPresence?.(peer, voiceStatus);
      const labelText = inCall ? (call.reconnecting ? 'Reconectando…' : 'En llamada') : calling || cancelling ? outgoingLabels[callState] :
        presence?.state === 'unknown' ? 'Conectado' : presence?.label || (peer.isQuicConnected ? 'Disponible' : 'Sin conexión directa');
      if (status.textContent !== labelText) status.textContent = labelText;
      const button = row.querySelector('.voice-contact-call');
      const mode = inCall ? 'active' : calling || cancelling ? 'calling' : 'ready';
      if (button.dataset.mode !== mode) {
        button.dataset.mode = mode;
        button.replaceChildren(voiceIcon(mode === 'calling' ? 'close' : 'phone'), QP.el('span', '', mode === 'calling' ? 'Cancelar' : 'Llamar'));
      }
      const label = (mode === 'calling' ? 'Cancelar llamada a ' : 'Llamar a ') + (peer.name || 'Contacto');
      button.setAttribute('aria-label', label); button.title = label; button.hidden = inCall;
      button.setAttribute('aria-disabled', String(cancelling));
      button.classList.toggle('is-danger', calling);
      if (box.children[index] !== row) box.insertBefore(row, box.children[index] || null);
    }
    if (focused?.isConnected && !focused.hidden && document.activeElement !== focused) focused.focus({preventScroll: true});
  }

  async function startCall(peerId) {
    const previous = callOperations.get(peerId);
    if ((previous && previous.state !== 'failed') || roomCallsList().some(call => call.peerId === peerId)) return;
    const peer = QP.trusted(voiceStatus || QP.state?.status || {}).find(peer => peer.id === peerId) || previous?.peer;
    const operation = { state: 'preparing', peer, signals: new Map() };
    callOperations.set(peerId, operation);
    renderVoice();
    if (!activeCallsList().length && QP.currentPage === 'voice') participantCards.get(peerId)?.cancel.focus({preventScroll:true});
    try {
      await ensureMicrophonePermission();
      if (callOperations.get(peerId) !== operation || operation.state !== 'preparing') return;
      operation.state = 'connecting';
      operation.request = QP.api('/api/connect-peer', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, protocol: 'voice' })
      });
      renderVoice();
      const response = await operation.request;
      if (callOperations.get(peerId) !== operation) return;
      operation.attemptId = response?.attemptId;
      const signal = operation.signals.get(operation.attemptId);
      delete operation.signals;
      if (signal) updateOutgoingAttempt(signal);
      if (response?.reused) void refreshVoice();
      renderVoice();
    } catch (e) {
      if (callOperations.get(peerId) !== operation || operation.state === 'cancelling') return;
      operation.reason = e.message;
      operation.state = 'failed';
      renderVoice();
    }
  }

  async function hangup(peerId, { restoreFocus = false } = {}) {
    const operation = callOperations.get(peerId);
    if (operation?.state === 'cancelling') return;
    if (operation?.state === 'failed' || operation?.state === 'preparing') {
      callOperations.delete(peerId);
      renderVoice();
      if (restoreFocus) document.getElementById('voiceStartCallBtn')?.focus({preventScroll:true});
      return;
    }
    const priorPhase = operation?.state;
    if (operation) {
      operation.state = 'cancelling';
      renderVoice();
      // Register the outgoing request before cancelling it on the server.
      await operation.request?.catch(() => { operation.ended = true; });
    }
    const signalVersion = voiceSignalVersions.get(peerId) || 0;
    const previousCall = activeCallsList().find(call => call.peerId === peerId);
    const previousLogical = voiceState.logicalCalls?.find(call => call.peerId === peerId);
    if (previousLogical) voiceState.logicalCalls = voiceState.logicalCalls.filter(call => call.peerId !== peerId);
    const previousStateCall = voiceState.activeCalls?.find(call => call.peerId === peerId);
    talkingPeers.delete(peerId);
    if (Array.isArray(voiceState.activeCalls)) {
      voiceState.activeCalls = voiceState.activeCalls.filter(c => c.peerId !== peerId);
    }
    if (voiceStatus && Array.isArray(voiceStatus.activeVoiceCalls)) {
      voiceStatus.activeVoiceCalls = voiceStatus.activeVoiceCalls.filter(c => c.peerId !== peerId);
    }
    removeScreenTile(peerId);

    // If no active calls remain, stop screen broadcast
    if (activeCallsList().length === 0 && (screenStream || voiceState.isScreenSharing || videoStartPending || nativeStartPending)) {
      stopScreenShare();
    }

    renderVoice();

    try {
      await QP.api('/api/voice-hangup', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, attemptId: operation?.attemptId })
      });
      if (operation) callOperations.delete(peerId);
      else QP.toast('Llamada finalizada');
    } catch (e) {
      console.warn('Error hanging up', e);
      if (operation) operation.state = operation.ended ? 'failed' : priorPhase;
      if ((voiceSignalVersions.get(peerId) || 0) === signalVersion) {
        if (previousCall && !activeCallsList().some(call => call.peerId === peerId)) voiceStatus.activeVoiceCalls.push(previousCall);
        if (previousStateCall && !voiceState.activeCalls?.some(call => call.peerId === peerId)) (voiceState.activeCalls ||= []).push(previousStateCall);
        if (previousLogical && !voiceState.logicalCalls?.some(call => call.peerId === peerId)) (voiceState.logicalCalls ||= []).push(previousLogical);
        QP.toast('No se pudo colgar. Puedes volver a intentarlo: ' + e.message, 'error');
      }
    }
    renderVoice();
    if (restoreFocus && !callOperations.has(peerId)) document.getElementById('voiceStartCallBtn')?.focus({preventScroll:true});
    refreshVoice();
  }

  async function hangupAll() {
    const calls = roomCallsList();
    const ids = new Set([
      ...calls.map(c => c.peerId),
      ...callOperations.keys(),
      ...(voiceState.activeCalls || []).map(c => c.peerId)
    ]);
    if (ids.size === 0) return;
    for (const peerId of ids) {
      await hangup(peerId);
    }
    if (nativeSharing || screenStream || voiceState.isScreenSharing) {
      stopScreenShare();
    }
  }

  async function toggleMute() {
    try {
      const res = await QP.api('/api/voice/mute', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ muted: !voiceState.isMuted })
      });
      voiceState.isMuted = res.isMuted;
      renderVoice();
      QP.toast(voiceState.isMuted ? 'Micrófono silenciado' : 'Micrófono activado');
    } catch (e) {
      QP.toast(e.message, 'error');
    }
  }

  async function toggleDeafen() {
    try {
      const res = await QP.api('/api/voice/deafen', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ deafened: !voiceState.isDeafened })
      });
      voiceState.isDeafened = res.isDeafened;
      renderVoice();
      QP.toast(voiceState.isDeafened ? 'Audio de la llamada silenciado' : 'Audio de la llamada activado');
    } catch (e) {
      QP.toast(e.message, 'error');
    }
  }

  async function setMasterVolume(val) {
    voiceState.masterVolume = val;
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ masterVolume: val })
      });
    } catch { }
  }

  async function setPeerVolume(peerId, volume) {
    localPeerVolumes.set(peerId, volume);
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, volume })
      });
    } catch { }
  }

  async function togglePeerMute(peerId) {
    const current = localPeerMutes.get(peerId) || false;
    const next = !current;
    localPeerMutes.set(peerId, next);
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, muted: next })
      });
      renderVoice();
      QP.toast(next ? 'Audio del contacto silenciado' : 'Audio del contacto activado');
    } catch (e) {
      QP.toast(e.message, 'error');
    }
  }

  async function toggleOutboundMute(peerId) {
    const current = localOutboundMutes.get(peerId) || false;
    const next = !current;
    localOutboundMutes.set(peerId, next);
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, outboundMuted: next })
      });
      renderVoice();
      const peerName = resolvePeerName(peerId);
      QP.toast(next ? `Tu micrófono está silenciado para ${peerName}` : `Tu micrófono está activado para ${peerName}`);
    } catch (e) {
      QP.toast(e.message, 'error');
    }
  }

  async function togglePeerScreenShare(peerId) {
    const current = localScreenAllowed.get(peerId) !== false;
    const next = !current;
    localScreenAllowed.set(peerId, next);
    try {
      await QP.api('/api/voice/screen-share/peer-toggle', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, allowed: next })
      });
      renderVoice();
      const peerName = resolvePeerName(peerId);
      QP.toast(next ? `Pantalla compartida habilitada para ${peerName}` : `Pantalla compartida bloqueada para ${peerName}`);
    } catch (e) {
      localScreenAllowed.set(peerId, current);
      renderVoice();
      QP.toast(e.message, 'error');
    }
  }

  async function requestPeerScreenShare(peerId) {
    try {
      QP.toast('Solicitud de pantalla enviada. En Android, confirma la captura cuando aparezca el diálogo del sistema.');
      const reply = await QP.api('/api/voice/screen-share/request', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId })
      });
      if (!reply.Success && reply.Code !== 'ConsentRequired') throw new Error(reply.Error || reply.Code);
      if (reply.Code === 'Requested') QP.toast('Solicitud enviada al cliente anterior; espera su respuesta.');
      else if (reply.Success) QP.toast('El peer ha iniciado su pantalla.', 'success');
      else QP.toast(reply.Error, 'error');
    } catch (e) { QP.toast(e.message, 'error'); }
  }

  async function toggleTestMic() {
    if (micTestPending || (!voiceState.isTestLoopback && roomCallsList().length)) return;
    const revision = ++micTestRevision;
    const enabled = !voiceState.isTestLoopback;
    micTestPending = true;
    audioDeviceFeedback = '';
    renderVoice();
    try {
      if (enabled) await ensureMicrophonePermission();
      if (revision !== micTestRevision) return;
      await setMicTest(enabled);
      micTestOwned = enabled && voiceState.isTestLoopback;
      if (revision !== micTestRevision) stopOwnedMicTest();
    } catch (e) {
      audioDeviceFeedback = e.message;
    } finally {
      micTestPending = false;
      renderVoice();
    }
  }

  async function setMicTest(enabled, keepalive = false) {
    const result = await QP.api('/api/voice/test-mic', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled }), keepalive
    });
    voiceState.isTestLoopback = result.isTestLoopback;
  }

  function stopOwnedMicTest(keepalive = false) {
    micTestRevision++;
    if (!micTestOwned) return;
    micTestOwned = false;
    if (voiceState.isTestLoopback)
      void setMicTest(false, keepalive).then(renderVoice).catch(error => {
        audioDeviceFeedback = error.message;
        renderVoice();
      });
  }

  function syncOpusPreference() {
    const select = document.getElementById('opusBitrateSelect');
    const requestedBitrate = voiceState.requestedOpusBitrate ?? voiceState.opusBitrate;
    if (select && requestedBitrate) select.value = String(requestedBitrate);
  }

  function openOpusModal() {
    syncOpusPreference();
    if (document.getElementById('screenShareSettingsModal')) openScreenSettingsModal('audio');
  }

  async function saveOpusModal() {
    const select = document.getElementById('opusBitrateSelect');
    const bitrate = select ? parseInt(select.value, 10) : 96000;
    try {
      const res = await QP.api('/api/voice/codec-settings', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ bitrate })
      });
      voiceState.opusBitrate = res.bitrate;
      voiceState.requestedOpusBitrate = res.requestedBitrate ?? bitrate;
      syncOpusPreference();
      QP.toast(`Calidad de audio guardada: ${Math.round(bitrate / 1000)} kbps`, 'success');
    } catch (e) {
      QP.toast(e.message, 'error');
    }
  }

  // --- Screen Sharing Settings Modal & Persistence ---

  const screenCodecDefinitions = [
    { name: 'h264', id: 1, label: 'H.264 / AVC' },
    { name: 'hevc', id: 5, label: 'H.265 / HEVC' },
    { name: 'vp9', id: 3, label: 'VP9' },
    { name: 'av1', id: 4, label: 'AV1' }
  ];
  let screenCodecProbeVersion = 0;

  function codecMaskBit(codecId) {
    return 1 << codecId;
  }

  function updateRemoteScreenCodecCapabilities(call) {
    if (!call || !call.peerId) return;
    const peerId = normalizePeerId(call.peerId);
    const encoderCodecMask = Number(call.encoderCodecMask ?? call.screenEncoderCodecMask ?? 0);
    const decoderCodecMask = Number(call.decoderCodecMask ?? call.screenDecoderCodecMask ?? 0);
    if ((call.capabilitiesReceived ?? Object.hasOwn(call, 'decoderCodecMask')) || call.screenCapabilitiesReceived || encoderCodecMask || decoderCodecMask) {
      remoteScreenCodecCapabilities.set(peerId, { encoderCodecMask, decoderCodecMask,
        decoderHardwarePreferenceMask: call.decoderHardwarePreferenceMask ?? call.screenDecoderHardwarePreferenceMask ?? null });
    }
    else if (call.capabilitiesReceived === false) remoteScreenCodecCapabilities.delete(peerId);
  }

  function onScreenCodecCapabilities(data) {
    updateRemoteScreenCodecCapabilities(data);
    updateScreenCodecOptions();
    void refreshMediaEvidence();
  }

  function pickLevel(load, levels, frameSize = 0, bitrate = 0) {
    for (const level of levels) {
      if (load <= level.max && frameSize <= level.frame && bitrate <= level.bitrate) return level.value;
    }
    return levels[levels.length - 1].value;
  }

  function getCodecCandidates(codecId, width, height, fps) {
    const area = width * height, pixelRate = area * fps;
    const bitrate = Number(screenShareConfig.bitrate || 12000000);
    // A valid level must fit one complete frame as well as the sample rate.
    // Rate-only selection incorrectly rejects large screens at low FPS.
    if (codecId === 1) {
      const macroblocks = Math.ceil(width / 16) * Math.ceil(height / 16);
      const level = pickLevel(macroblocks * fps, [
        { max: 108000, frame: 3600, bitrate: 14000000, value: '1F' },
        { max: 216000, frame: 5120, bitrate: 20000000, value: '20' },
        { max: 245760, frame: 8192, bitrate: 20000000, value: '28' },
        { max: 245760, frame: 8192, bitrate: 50000000, value: '29' },
        { max: 522240, frame: 8704, bitrate: 50000000, value: '2A' },
        { max: 589824, frame: 22080, bitrate: 135000000, value: '32' },
        { max: 983040, frame: 36864, bitrate: 240000000, value: '33' },
        { max: 2073600, frame: 36864, bitrate: 240000000, value: '34' },
        { max: 4177920, frame: 139264, bitrate: 240000000, value: '3C' },
        { max: 8355840, frame: 139264, bitrate: 480000000, value: '3D' },
        { max: Infinity, frame: Infinity, bitrate: Infinity, value: '3E' }
      ], macroblocks, bitrate);
      return [`avc1.6400${level}`, `avc1.4D00${level}`, `avc1.4200${level}`];
    }
    if (codecId === 5) {
      const level = pickLevel(pixelRate, [
        { max: 33177600, frame: 983040, bitrate: 10000000, value: '93' },
        { max: 66846720, frame: 2228224, bitrate: 12000000, value: '120' },
        { max: 133693440, frame: 2228224, bitrate: 20000000, value: '123' },
        { max: 267386880, frame: 8912896, bitrate: 25000000, value: '150' },
        { max: 534773760, frame: 8912896, bitrate: 40000000, value: '153' },
        { max: 1069547520, frame: 8912896, bitrate: 60000000, value: '156' },
        { max: 1069547520, frame: 35651584, bitrate: 60000000, value: '180' },
        { max: 2139095040, frame: 35651584, bitrate: 120000000, value: '183' },
        { max: Infinity, frame: Infinity, bitrate: Infinity, value: '186' }
      ], area, bitrate);
      return [`hvc1.1.6.L${level}`, `hvc1.1.6.L${level}.B0`, `hev1.1.6.L${level}`, `hev1.1.6.L${level}.B0`];
    }
    if (codecId === 3) {
      const level = pickLevel(pixelRate, [
        { max: 36864000, frame: 983040, bitrate: 12000000, value: '31' },
        { max: 83558400, frame: 2228224, bitrate: 18000000, value: '40' },
        { max: 160432128, frame: 2228224, bitrate: 30000000, value: '41' },
        { max: 311951360, frame: 8912896, bitrate: 60000000, value: '50' },
        { max: 588251136, frame: 8912896, bitrate: 120000000, value: '51' },
        { max: 1176502272, frame: 8912896, bitrate: 180000000, value: '52' },
        { max: 1176502272, frame: 35651584, bitrate: 180000000, value: '60' },
        { max: 2353004544, frame: 35651584, bitrate: 240000000, value: '61' },
        { max: Infinity, frame: Infinity, bitrate: Infinity, value: '62' }
      ], area, bitrate);
      return [`vp09.00.${level}.08.00`];
    }
    if (codecId === 4) {
      const level = pickLevel(pixelRate, [
        { max: 70778880, frame: 2359296, bitrate: 12000000, value: '08' },
        { max: 141557760, frame: 2359296, bitrate: 20000000, value: '09' },
        { max: 267386880, frame: 8912896, bitrate: 30000000, value: '12' },
        { max: 534773760, frame: 8912896, bitrate: 40000000, value: '13' },
        { max: 1069547520, frame: 8912896, bitrate: 60000000, value: '14' },
        { max: 1069547520, frame: 35651584, bitrate: 60000000, value: '16' },
        { max: 2139095040, frame: 35651584, bitrate: 100000000, value: '17' },
        { max: Infinity, frame: Infinity, bitrate: Infinity, value: '18' }
      ], area, bitrate);
      return [`av01.0.${level}M.08`];
    }
    return [];
  }

  function getScreenProbeProfile() {
    const camera = localVideoKind === 'camera';
    const resolution = (!camera && document.getElementById('screenResolutionSelect')?.value) || screenShareConfig.resolution;
    const fps = Number((!camera && document.getElementById('screenFpsSelect')?.value) || screenShareConfig.fps || 60);
    const bitrate = Number((!camera && document.getElementById('screenBitrateSelect')?.value) || screenShareConfig.bitrate || 12000000);
    return { ...dimensionsForResolution(qualityBounds('settings'), resolution), fps, bitrate };
  }

  function dimensionsForResolution(bounds, resolution) {
    let width = bounds?.width || 1280, height = bounds?.height || 720;
    if (resolution !== 'native' && Number(resolution) > 0) {
      const scale = Math.min(1, Number(resolution) / height, Number(resolution) * 16 / 9 / width);
      width *= scale; height *= scale;
    }
    const scale = Math.min(1, 7680 / width, 4320 / height);
    return { width: Math.max(2, Math.floor(width * scale / 2) * 2), height: Math.max(2, Math.floor(height * scale / 2) * 2) };
  }

  function qualityControls(surface) {
    const prefix = surface === 'picker' ? 'screenCapture' : 'screen';
    return ['Resolution', 'Fps', 'Content'].map(suffix => document.getElementById(prefix + suffix + 'Select'));
  }

  function qualityBounds(surface) {
    const source = surface === 'picker' || settingsReturnToPicker ? capturePickerSource : null;
    return source?.Width && source?.Height ? { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true } : captureBounds();
  }

  function fillQualityControls(surface) {
    const [resolution, fps, content] = qualityControls(surface);
    if (!resolution || !fps || !content) return;
    const bounds = qualityBounds(surface);
    const original = bounds?.exact ? `Original · ${bounds.width}×${bounds.height}` : 'Original';
    const heights = [360, 480, 720, 1080, 1440, 2160, 4320].filter(value => !bounds?.exact || value <= Math.max(bounds.width, bounds.height));
    const rates = [15, 24, 30, 60, 90, 120, 144].filter(value => !androidCapture || value <= 60);
    replaceOptions(resolution, [[original, 'native'], ...heights.map(value => [`${value}p`, String(value)])], screenShareConfig.resolution, 'native');
    replaceOptions(fps, rates.map(value => [`${value} FPS`, String(value)]), screenShareConfig.fps, '30');
    content.value = screenShareConfig.content;

    function replaceOptions(select, options, value, fallback) {
      if (options.length !== select.options.length || options.some(([label, key], i) => select.options[i].value !== key || select.options[i].text !== label))
        select.replaceChildren(...options.map(([label, key]) => new Option(label, key)));
      select.value = options.some(([, key]) => key === String(value)) ? String(value) : fallback;
    }
  }

  function selectQuality(surface, manual = false) {
    const [resolution, fps, content] = qualityControls(surface);
    if (!resolution?.value || !fps?.value) return;
    if (manual && content.value === 'auto') content.value = 'detail';
    Object.assign(screenShareConfig, { resolution: resolution.value, fps: Number(fps.value), content: content.value });
    fillQualityControls(surface === 'picker' ? 'settings' : 'picker');
    renderScreenQuality();
  }

  function currentReception(peer) {
    const current = screenReception.get(peer);
    if (!current) return null;
    return current.status.recent !== false && performance.now() - current.at > 7000
      ? { ...current.status, recent: false } : current.status;
  }

  function refreshMediaEvidence() {
    if (mediaEvidencePromise) return mediaEvidencePromise;
    const requested = performance.now();
    mediaEvidencePromise = QuicNetNativeVideo.refresh().then(snapshot => {
      mediaEvidence = snapshot;
      for (const peer of snapshot.peers || []) {
        const id = normalizePeerId(peer.peerId);
        if ((screenReception.get(id)?.at || 0) > requested) continue;
        if (peer.reception) screenReception.set(id, { status: peer.reception, at: performance.now() });
        else screenReception.delete(id);
      }
    }).catch(() => {}).finally(() => { mediaEvidencePromise = null; renderScreenQuality(); });
    return mediaEvidencePromise;
  }

  function formatOutput(profile) {
    if (!profile) return '';
    const width = profile.Width ?? profile.width, height = profile.Height ?? profile.height, fps = profile.Fps ?? profile.fps;
    return width && height && fps ? `${width}×${height} · ${fps} FPS` : '';
  }

  function screenQualityParticipants(target, codec, outputGeneration) {
    return (voiceState.activeCalls?.length ? voiceState.activeCalls : activeCallsList()).flatMap(call => {
      const id = normalizePeerId(call.peerId);
      if ((target && id !== target) || call.screenShareAllowed === false || localScreenAllowed.get(call.peerId) === false) return [];
      const info = mediaEvidence?.peers?.find(peer => normalizePeerId(peer.peerId) === id);
      const received = currentReception(id);
      const reception = received?.sample?.generation === outputGeneration ? received : null;
      const verified = received?.verifiedProfiles || info?.verifiedProfiles || [];
      const profiles = [...(info?.capabilities?.profiles || []), ...verified].filter(profile => profile.codecId === codec);
      const mask = info?.capabilities?.decoderMask ?? remoteScreenCodecCapabilities.get(id)?.decoderCodecMask ?? call.screenDecoderCodecMask;
      return [{ name: info?.name || call.peerName || resolvePeerName(id), profiles, reception,
        incompatible: Number(mask) > 0 && !(Number(mask) & codecMaskBit(codec)), advertised: !!(Number(mask) & codecMaskBit(codec)),
        canReport: info?.capabilities?.receiveReportVersion === 1 }];
    });
  }

  function recommendScreenQuality(surface, bounds, participants) {
    const [resolution, fps, content] = qualityControls(surface);
    const motion = content.value === 'motion';
    const views = participants.map(peer => peer.reception?.recent ? peer.reception.sample.view : null);
    const viewLimit = motion && views.length && views.every(view => view && !view.fullScreen)
      ? Math.max(720, ...views.map(view => Math.min(view.width, view.height) * 1.25)) : 1080;
    const maxHeight = Math.min(1080, viewLimit);
    const maxFps = Math.min(motion ? 60 : 30, bounds?.fps || 144);
    const candidates = [...resolution.options].flatMap(option => [...fps.options].map(rate => ({
      ...dimensionsForResolution(bounds, option.value), resolution: option.value, fps: Number(rate.value)
    }))).filter(profile => Math.min(profile.width, profile.height) <= maxHeight && profile.fps <= maxFps)
      .sort((a, b) => motion ? b.fps - a.fps || b.width * b.height - a.width * a.height : b.width * b.height - a.width * a.height || b.fps - a.fps);
    const covers = (peer, candidate) => !peer.incompatible && (peer.profiles.length
      ? peer.profiles.some(profile => profile.fps >= candidate.fps && Math.min(profile.width, profile.height) >= Math.min(candidate.width, candidate.height) &&
          Math.max(profile.width, profile.height) >= Math.max(candidate.width, candidate.height))
      : candidate.fps <= 30 && Math.min(candidate.width, candidate.height) <= 720 && Math.max(candidate.width, candidate.height) <= 1280);
    const recommended = participants.length ? candidates.find(candidate => participants.every(peer => covers(peer, candidate))) : null;
    const binding = recommended && candidates[0] ? participants.filter(peer => !covers(peer, candidates[0])) : [];
    return { recommended, binding };
  }

  function automaticScreenEncoder(target) {
    if (screenShareConfig.codecExplicit) return null;
    const encoders = (nativeCapabilities?.nativeEncoders || []).filter(encoder => encoder.Available);
    const unsupported = encoder => screenQualityParticipants(target, getCodecId(encoder.Codec)).filter(peer => peer.incompatible).length;
    return encoders.sort((a, b) => unsupported(a) - unsupported(b) ||
      Number(b.Codec === 'h264') - Number(a.Codec === 'h264') ||
      Number(encoderHardware(b)) - Number(encoderHardware(a)))[0] || null;
  }

  function screenTransmissionConfig(surface, peerId, bounds = qualityBounds(surface)) {
    const config = { ...screenShareConfig, ...dimensionsForResolution(bounds, screenShareConfig.resolution) };
    const target = normalizePeerId(peerId);
    const encoder = automaticScreenEncoder(target);
    if (encoder) Object.assign(config, {
      codec: encoder.Codec, encoder: encoder.Id, encoderPreset: config.encoder === encoder.Id ? config.encoderPreset : '',
      acceleration: encoderHardware(encoder) ? 'gpu' : 'cpu'
    });
    if (config.content !== 'auto') return config;
    const participants = screenQualityParticipants(target, getCodecId(config.codec));
    const { recommended } = recommendScreenQuality(surface, bounds, participants);
    const profile = recommended || { ...dimensionsForResolution(bounds, '720'), resolution: '720', fps: Math.min(30, bounds?.fps || 30) };
    return { ...config, ...profile, bitrate: automaticScreenBitrate(config.bitrate, profile) };
  }

  function automaticScreenBitrate(ceiling, profile) {
    return Math.min(ceiling, profile.width * profile.height <= 1280 * 720 ? 4_000_000 : 8_000_000);
  }

  function renderScreenQuality() {
    document.getElementById('screenAutomaticCodec')?.setAttribute('aria-pressed', String(!screenShareConfig.codecExplicit));
    const output = voiceState.isScreenSharing ? voiceState.nativeEncoder || mediaEvidence?.output : null;
    const outputGeneration = output?.Generation ?? output?.generation;
    const metricsProfile = mediaEvidence?.output;
    const measured = outputGeneration && outputGeneration === (metricsProfile?.Generation ?? metricsProfile?.generation)
      ? mediaEvidence.capture?.submittedFps : null;
    const live = formatOutput(output);
    const outputText = live && (Number.isFinite(measured) ? `${live} objetivo · ${Math.round(measured)} FPS enviados` : `${live} objetivo · midiendo el envío…`);
    for (const host of document.querySelectorAll('[data-screen-quality]')) {
      if (!host.firstElementChild) host.append(document.getElementById('screenQualitySummary').content.cloneNode(true));
      const surface = host.dataset.screenQuality;
      const [resolution, fps, content] = qualityControls(surface);
      if (!resolution?.value || !fps?.value) continue;
      const bounds = qualityBounds(surface);
      const target = normalizePeerId(surface === 'picker' || settingsReturnToPicker ? codecPreviewTarget : activeScreenTargetPeerId);
      const encoder = automaticScreenEncoder(target);
      const codec = getCodecId(encoder?.Codec || screenShareConfig.codec);
      const participants = screenQualityParticipants(target, codec, outputGeneration);
      const selected = { ...dimensionsForResolution(bounds, resolution.value), fps: Number(fps.value) };
      const { recommended, binding } = recommendScreenQuality(surface, bounds, participants);
      const automatic = content.value === 'auto';
      if (surface === 'picker') {
        const bitrate = automatic ? automaticScreenBitrate(screenShareConfig.bitrate, recommended || { width: 1280, height: 720 }) : screenShareConfig.bitrate;
        QP.setText('screenCaptureEncodingSummary', `${getCodecNameFromId(codec)} · Hasta ${bitrate / 1000000} Mb/s`);
      }
      const above = !automatic && recommended && (selected.width > recommended.width || selected.height > recommended.height || selected.fps > recommended.fps);
      const summary = host.firstElementChild;
      const set = (selector, value) => {
        const node = summary.querySelector(selector);
        if (node.textContent !== value) node.textContent = value;
      };
      set('[data-quality-selected]', automatic ? 'Automática' : bounds?.exact ? formatOutput(selected) : `${resolution.value === 'native' ? 'Original' : resolution.value + 'p'} · ${selected.fps} FPS`);
      const loading = participants.length && !mediaEvidence && mediaEvidencePromise;
      set('[data-quality-recommended]', loading ? 'Cargando capacidades…' : recommended ? formatOutput(recommended) :
        !participants.length ? 'Disponible al añadir destinatarios' : 'Sin perfil común para este códec');
      set('[data-quality-message]', loading ? '' : [
        automatic ? 'Automática usa el perfil recomendado al iniciar la transmisión.' : '',
        recommended && participants.some(peer => !peer.profiles.length) ? 'Estimación inicial.' : '',
        binding.length ? `La recomendación tiene en cuenta a ${binding.map(peer => peer.name).join(', ')}.` : '',
        above ? 'Tu selección supera la recomendación. Puedes compartir con ese perfil.' : ''
      ].filter(Boolean).join(' '));
      const outputRow = summary.querySelector('[data-quality-output]');
      outputRow.hidden = !outputText;
      set('[data-quality-output] dd', outputText || '');
      const button = summary.querySelector('[data-quality-apply]');
      button.hidden = !!loading || !recommended || (resolution.value === recommended.resolution && selected.fps === recommended.fps);
      button.onclick = recommended ? () => {
        resolution.value = recommended.resolution;
        fps.value = String(recommended.fps);
        selectQuality(surface, true);
        resolution.focus({ preventScroll: true });
      } : null;
      const details = summary.querySelector('[data-quality-people]');
      details.hidden = !participants.length;
      const rows = participants.map(peer => {
        const lines = peer.profiles.map(profile => `${formatOutput(profile)} ${profile.source === 'playback' ? 'comprobado en reproducción' : 'anunciado por MediaCodec'} (${profile.mode === 'hardware' ? 'GPU' : 'CPU'})`);
        if (!lines.length) lines.push(peer.incompatible ? 'No anuncia compatibilidad con este códec' : peer.advertised ? 'Códec anunciado · resolución y FPS por comprobar' : 'Capacidad pendiente de comprobar');
        const sample = peer.reception?.sample;
        if (sample && peer.reception.recent !== false) {
          const bottleneck = { delivery: 'Pérdidas de entrega', decoding: 'Decodificación por debajo de la recepción', presentation: 'Presentación por debajo de la decodificación' }[peer.reception.bottleneck];
          const rate = sample.ingressBitrate > 0 ? `${(sample.ingressBitrate / 1e6).toLocaleString('es', { maximumFractionDigits: 2 })} Mb/s recibidos` : null;
          const sustained = peer.reception.sustainedIngressBitrate;
          lines.unshift(['Reproduciendo', sample.presentedFps > 0 ? `${Math.round(sample.presentedFps)} FPS presentados` : null, rate, bottleneck].filter(Boolean).join(' · '));
          if (sustained > 0) lines.push(`${(sustained / 1e6).toLocaleString('es', { maximumFractionDigits: 2 })} Mb/s sostenidos en las últimas muestras`);
        } else if (sample) lines.unshift('Primer fotograma confirmado · sin mediciones recientes');
        else if (live) lines.unshift(peer.canReport ? 'Esperando confirmación de reproducción' : 'Sin informe de reproducción disponible');
        return [peer.name, lines];
      });
      const list = details.querySelector('ul');
      const signature = JSON.stringify(rows);
      if (list.dataset.rows !== signature) {
        list.dataset.rows = signature;
        list.replaceChildren(...rows.map(([name, lines]) => {
          const item = QP.el('li'); item.append(QP.el('strong', '', name), ...lines.map(line => QP.el('span', '', line))); return item;
        }));
      }
    }
  }

  function fitScreenOutput(width, height, bounds = getScreenProbeProfile()) {
    const scale = Math.min(1, bounds.width / width, bounds.height / height);
    return { width: Math.max(2, Math.floor(width * scale / 2) * 2), height: Math.max(2, Math.floor(height * scale / 2) * 2) };
  }





  async function refreshScreenCodecCapabilities(force=false){
  if(screenCodecCapabilityPromise)return screenCodecCapabilityPromise;
  screenCodecCapabilityPromise=(async()=>{
    const [capture,receive]=await Promise.all([loadNativeCapabilities(force),QuicNetNativeVideo.refresh(force)]);
    localScreenEncoderCodecMask=0;
    for(const item of capture.nativeEncoders||[])if(item.Available)localScreenEncoderCodecMask|=codecMaskBit(getCodecId(item.Codec));

    localScreenDecoderCodecMask=receive.local.decoderMask||0;
    updateScreenCodecOptions();syncMediaControls();
    await QP.api('/api/voice/screen-share/capabilities',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({encoderCodecMask:localScreenEncoderCodecMask})});
    return {encoderMask:localScreenEncoderCodecMask,decoderMask:localScreenDecoderCodecMask};
  })();try{return await screenCodecCapabilityPromise;}finally{screenCodecCapabilityPromise=null;}
}

  function updateScreenCodecOptions() {
    const select = document.getElementById('screenCodecSelect');
    if (!select) return;
    select.replaceChildren();
    const calls = Array.isArray(voiceState.activeCalls) ? voiceState.activeCalls : [];
    let unknownPeers = 0;
    const browser = usesBrowserCapture();
    for (const acceleration of browser ? ['gpu', 'cpu', 'browser'] : ['gpu', 'cpu']) {
      const group = document.createElement('optgroup');
      group.label = acceleration === 'browser' ? 'FFmpeg nativo · preferencia del navegador' : (browser ? 'FFmpeg nativo · ' : 'FFmpeg · ') + (acceleration === 'gpu' ? 'GPU · codificación por hardware' : 'CPU · codificación por software');
      for (const definition of screenCodecDefinitions) {
        if (acceleration === 'browser' && !localScreenCodecDetails.get(definition.id)?.browser?.supported) continue;
        const bit = codecMaskBit(definition.id);
        const detail = localScreenCodecDetails.get(definition.id)?.[acceleration];
        const localSupported = usesBrowserCapture() ? detail?.supported : nativeCanEncode(definition.name, acceleration);
        const incompatible = [], unknown = [];
        for (const call of calls) {
          const reported = remoteScreenCodecCapabilities.get(normalizePeerId(call.peerId));
          const mask = reported ? Number(reported.decoderCodecMask || 0) : Number(call.screenDecoderCodecMask || 0);
          if (!mask) unknown.push(call.peerName || 'Contacto');
          else if ((mask & bit) === 0) incompatible.push(call.peerName || 'Contacto');
        }
        unknownPeers = Math.max(unknownPeers, unknown.length);
        const nativeMatches = (nativeCapabilities?.nativeEncoders || []).filter(e => e.Codec === definition.name && encoderHardware(e) === (acceleration === 'gpu'));
        const reason = !localSupported ? (browser ? 'No expuesto por este navegador para el perfil solicitado' : 'No disponible en este equipo') : 'Codificación verificada';
        const receiver = incompatible.length ? ' · Recepción no anunciada por ' + incompatible.join(', ') :
          unknown.length ? ' · Recepción pendiente' : '';
        const option = new Option(definition.label + ' · ' + (acceleration === 'gpu' ? 'GPU' : acceleration === 'cpu' ? 'CPU' : 'Automático') + (localSupported ? '' : ' · No disponible'), definition.name + ':' + acceleration);
        option.disabled = !localSupported;
        option.title = (browser ? (detail?.probe
          ? detail.probe.codecString + ' · ' + detail.probe.hardwarePreference + ' · el navegador puede ignorar la preferencia de aceleración'
          : detail?.reason || reason) : nativeMatches.map(e => e.Id + ': ' + (e.Available ? 'codificación verificada' : e.Reason || 'no disponible')).join(' · ') || reason) + receiver;
        group.append(option);
      }
      select.append(group);
    }
    select.value = codecSelection();
    // Keep the actual encoder and its acceleration label in sync with the validated option.
    syncMediaControls();
    renderCodecMatrix();
    renderCodecCompatibility();
    const help = document.getElementById('screenCodecCompatibility');
    if (help) {
      const profile = getScreenProbeProfile();
      help.textContent = profile.width + '×' + profile.height + ' · ' + profile.fps + ' FPS. ' +
        'El perfil se confirma al reproducir. Abre el resumen de un códec para ver cada receptor.';
    }
    renderCaptureSetup();
  }

  function resolveCompatibleScreenCodec(requestedCodec) {
    const requested = screenCodecDefinitions.find(definition => definition.name === requestedCodec);
    const isCompatible = definition => (localScreenEncoderCodecMask & codecMaskBit(definition.id)) !== 0;
    const choice = document.getElementById('screenCodecSelect');
    const selected = choice && Array.from(choice.options).find(option => option.value === codecSelection());
    if (requested && isCompatible(requested) && !selected?.disabled) return requested;
    return null;
  }

  function updateScreenSettingsSubtitle() {
    const subEl = document.getElementById('voiceScreenSettingsSub');
    if (subEl) {
      const resStr = screenShareConfig.resolution === 'native' ? 'Original' : screenShareConfig.resolution + 'p';
      subEl.textContent = `${screenShareConfig.fps} FPS · ${resStr} · ${(screenShareConfig.codec || 'H264').toUpperCase()}`;
    }
  }

  function loadScreenShareSettings() {
    try {
      const saved = localStorage.getItem('qp_screen_config');
      if (saved) {
        const parsed = JSON.parse(saved);
        if (parsed && typeof parsed === 'object') {
          screenShareConfig = Object.assign(screenShareConfig, parsed);
          if (!['auto', 'detail', 'motion'].includes(parsed.content)) screenShareConfig.content = 'detail';
          if (parsed.codecExplicit == null) screenShareConfig.codecExplicit = screenShareConfig.content !== 'auto';
        }
      }
    } catch { }

    screenShareConfig.backend='ffmpeg';
    if (!screenCodecDefinitions.some(definition => definition.name === screenShareConfig.codec)) {
      screenShareConfig.codec = 'h264';
    }

    const codecSelect = document.getElementById('screenCodecSelect');
    if (codecSelect && screenShareConfig.codec) codecSelect.value = codecSelection();

    const resSelect = document.getElementById('screenResolutionSelect');
    if (resSelect && screenShareConfig.resolution) resSelect.value = screenShareConfig.resolution;

    const fpsSelect = document.getElementById('screenFpsSelect');
    if (fpsSelect && screenShareConfig.fps) fpsSelect.value = String(screenShareConfig.fps);

    const brSelect = document.getElementById('screenBitrateSelect');
    if (brSelect && screenShareConfig.bitrate) brSelect.value = String(screenShareConfig.bitrate);

    for (const [id, key] of [['screenEncoderSelect','encoder'],
      ['screenEncoderPresetSelect','encoderPreset'], ['screenPresetSelect','preset'], ['screenRateControlSelect','rateControl'],
      ['screenGopInput','keyFrameIntervalMs'], ['screenBufferInput','bufferMs'], ['screenQualityInput','quality']]) {
      const el = document.getElementById(id);
      if (el) el.value = String(screenShareConfig[key]);
    }
    updateScreenSettingsSubtitle();
  }

  function selectMediaTab(tab) {
    if (tab !== 'audio') stopOwnedMicTest();

    for (const name of ['Video', 'Audio']) {
      const active = name.toLowerCase() === tab;
      document.getElementById(`media${name}Panel`)?.classList.toggle('hidden', !active);
      const button = document.getElementById(`media${name}Tab`);
      if (button) { button.classList.toggle('active', active); button.setAttribute('aria-selected', String(active)); button.tabIndex = active ? 0 : -1; }
    }
    document.getElementById('saveScreenModalBtn')?.parentElement?.classList.toggle('hidden', tab !== 'video');
    if (tab === 'video' && !pendingScreenStart) void refreshMediaEvidence();
  }

  let playbackSettingsOpener = null;
  function openScreenSettingsModal(tab = 'video', playbackOnly = false) {
    if (!['video','audio'].includes(tab)) tab = 'video';

    const videoTab = document.getElementById('mediaVideoTab');
    if (videoTab) { videoTab.disabled = false; videoTab.setAttribute('aria-disabled', 'false'); }
    if (!pendingScreenStart && !settingsReturnToPicker && !nativeSharing && !screenSettingsOriginal) loadScreenShareSettings();
    screenSettingsOriginal ||= { ...screenShareConfig };
    syncOpusPreference();
    if (tab === 'audio') { void loadAudioDevices(); void updateOutgoingTone(); }
    QP.setText('screenQualitySaveStatus', '');
    selectMediaTab(tab);
    syncEncoderTuning();
    // Refresh inventory on every opening; GPU probes remain cached on the server.
    if (!pendingScreenStart) void refreshScreenCodecCapabilities().catch(error => QP.setText('mediaDetectionStatus', error.message));
    const modal = document.getElementById('screenShareSettingsModal');
    setVoiceDrawer(false); renderCodecCompatibility();
    if (modal) {
      modal.toggleAttribute('data-capture-recovery', !!pendingScreenStart);
      modal.toggleAttribute('data-playback-only', playbackOnly);
      QP.setText('mediaSettingsTitle', playbackOnly ? 'Ajustes de reproducción' : pendingScreenStart ? 'Compartir pantalla' : 'Ajustes de la llamada');
      document.getElementById('closeScreenModalBtn')?.setAttribute('aria-label', pendingScreenStart ? 'Cerrar ayuda de captura' : 'Cerrar ajustes');
      if (fullscreenTile && !fullscreenTile.contains(modal)) {
        localSettingsAnchor = document.createComment('Ajustes de transmisión');
        modal.before(localSettingsAnchor);
        fullscreenTile.append(modal);
      }
      modal.classList.remove('hidden');
      if (playbackOnly) {
        playbackSettingsOpener = document.activeElement;
        document.getElementById('nativePlaybackSettings')?.scrollIntoView({block:'nearest'});
        document.getElementById('nativePlaybackPreset')?.focus({ preventScroll: true });
      } else if (localSettingsAnchor) document.getElementById('closeScreenModalBtn')?.focus({ preventScroll: true });
    }
    fillQualityControls('settings');
    renderVoice();
    renderCaptureSetup();
    if (pendingScreenStart) requestAnimationFrame(() => document.getElementById('captureSetupTitle')?.focus());
  }

  function closeScreenSettingsModal() {
    stopOwnedMicTest();
    if (document.body.dataset.page === 'voice') setVoiceDrawer(false);
    const modal = document.getElementById('screenShareSettingsModal');
    if (modal) {
      modal.classList.add('hidden');
      modal.removeAttribute('data-capture-recovery');
      modal.removeAttribute('data-playback-only');
    }
    pendingScreenStart = null;
    captureSetupMessage = '';
    if (screenSettingsOriginal) {
      screenShareConfig = screenSettingsOriginal;
      screenSettingsOriginal = null;
      syncMediaControls();
    }
    if (localSettingsAnchor) {
      localSettingsAnchor.replaceWith(modal);
      localSettingsAnchor = null;
      fullscreenTile?.querySelector('.screen-transmission-btn')?.focus({ preventScroll: true });
    }
    playbackSettingsOpener?.focus({ preventScroll: true });
    playbackSettingsOpener = null;
    if (settingsReturnToPicker) {
      settingsReturnToPicker = false;
      updateCaptureEncodingSummary();
      document.getElementById('screenNativeCaptureModal')?.classList.remove('hidden');
      fillQualityControls('picker');
      requestAnimationFrame(() => document.getElementById('screenCaptureEncodingBtn')?.focus());
    }
  }

  async function saveScreenSettingsModal(applyNow) {
    // Settings opened from the source picker remain editable before capture starts.
    if (videoSettingsPending || videoStopPending || (videoStartPending && !cancelNativeSourcePicker)) return;
    videoSettingsPending = true;
    renderVoice();
    selectQuality('settings');
    readNativeControls();
    const choice = document.getElementById('screenCodecSelect').value;
    if (choice) readCodecSelection(choice);
    if (!applyNow) {
      try {
        localStorage.setItem('qp_screen_config', JSON.stringify(screenShareConfig));
        screenSettingsOriginal = null;
        if (!nativeSharing || settingsReturnToPicker) {
          closeScreenSettingsModal();
          QP.toast('Preferencia guardada.', 'success');
        } else QP.setText('screenQualitySaveStatus', 'Preferencia guardada para la próxima vez.');
      } catch (error) { QP.setText('screenQualitySaveStatus', 'No se pudo guardar la preferencia: ' + error.message); }
      finally { videoSettingsPending = false; renderVoice(); }
      return;
    }

    QP.setText('screenQualitySaveStatus', 'Aplicando los ajustes a la transmisión…');
    const previous = voiceState.nativeEncoder;
    try {
      if (!nativeSharing || !previous) throw new Error('La transmisión ya ha terminado.');
      const active = voiceState.nativeSettings;
      const source = active?.Source ?? active?.source ?? screenShareConfig.source;
      if (!source) throw new Error('La fuente activa no está disponible.');
      const config = source.startsWith('camera:') ? {
        ...screenShareConfig, ...dimensionsForResolution(captureBounds(source), screenShareConfig.resolution)
      } : screenTransmissionConfig('settings', activeScreenTargetPeerId, captureBounds(source));
      const result = await QP.api('/api/voice/screen-share/' + (androidCapture ? 'platform-start' : 'native-start'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...config, source, targetPeerId: activeScreenTargetPeerId,
          expectedGeneration: previous.Generation ?? previous.generation,
          ...(androidCapture ? { encoder: 'auto', encoderPreset: null, shareAudio: !!(active?.ShareAudio ?? active?.shareAudio) } : {}) })
      });
      const profile = result.profile;
      voiceState.nativeEncoder = profile;
      const name = source.startsWith('camera:') ? 'Cámara' : 'Pantalla';
      createOrUpdateScreenTile('local', 'Tú · ' + name, profile.Width ?? profile.width, profile.Height ?? profile.height,
        profile.CodecId ?? profile.codecId, profile.Fps ?? profile.fps, true, source.startsWith('camera:') ? 'camera' : 'screen');
      QP.setText('screenQualitySaveStatus', 'Perfil activo · ' + formatOutput(profile));
    } catch (error) {
      await refreshVoice();
      const profile = voiceState.isNativeScreenSharing ? voiceState.nativeEncoder : null;
      const current = formatOutput(profile);
      const restored = current && current === formatOutput(previous) &&
        (profile.Generation ?? profile.generation) !== (previous.Generation ?? previous.generation);
      const outcome = current ? `${restored ? 'Perfil anterior restaurado' : 'Perfil activo'} · ${current}` : 'La transmisión se ha detenido.';
      QP.setText('screenQualitySaveStatus', `${error.message} ${outcome}`);
    } finally {
      videoSettingsPending = false;
      renderVoice();
      void refreshMediaEvidence();
    }
}

  function getCodecId(codecName) {
    switch ((codecName || '').toLowerCase()) {
      case 'h264': return 1;
      case 'vp9': return 3;
      case 'av1': return 4;
      case 'hevc': return 5;
      default: return 0; // Invalid for new senders; codec 0 is legacy receive-only JPEG.
    }
  }

  function getCodecNameFromId(codecId) {
    switch (codecId) {
      case 1: return 'H.264 / AVC';
      case 3: return 'VP9';
      case 4: return 'AV1';
      case 5: return 'H.265 / HEVC';
      default: return 'JPEG';
    }
  }

  function getCodecKeyFromId(codecId) {
    const definition = screenCodecDefinitions.find(item => item.id === codecId);
    return definition ? definition.name : 'h264';
  }

  // --- High-Quality Screen Sharing Implementation ---

  async function toggleScreenShare() {
    if (localVideoKind === 'camera') { await stopScreenShare(); await startScreenShare(); return; }
    if (nativeSharing || screenStream || voiceState.isScreenSharing) {
      await stopScreenShare();
    } else {
      await startScreenShare();
    }
  }

  function askAndroidScreenAudio() {
    const dialog = document.getElementById('androidScreenSharePicker');
    const checkbox = document.getElementById('androidShareScreenAudio');
    checkbox.checked = false;
    dialog.returnValue = 'cancel';
    return new Promise(resolve => {
      dialog.addEventListener('close', () => resolve(dialog.returnValue === 'share' ? checkbox.checked : null), { once: true });
      dialog.showModal();
    });
  }

  async function startScreenShare(targetPeerId = null, forControl = false) {
    if (nativeStartPending || videoStartPending || videoStopPending || videoSettingsPending) return;
    if (!activeCallsList().length) { QP.toast('Inicia una llamada antes de compartir.', 'warning'); return; }
    if (targetPeerId && !activeCallsList().some(call => normalizePeerId(call.peerId) === normalizePeerId(targetPeerId))) {
      QP.toast('La llamada con ese contacto ya ha terminado.', 'warning');
      return;
    }
    videoStartPending = true;
    const operation = ++videoOperation;
    const cancelled = () => operation !== videoOperation || !activeCallsList().length;
    try {
      localVideoKind = 'screen';
      screenShareConfig.backend = 'ffmpeg';
      renderVoice();
      const inventory = await loadNativeCapabilities();
      if (cancelled()) return;
      if (captureIssue(inventory)) { showSetup(); return; }
      void refreshMediaEvidence();
      if (!androidCapture) {
        const portal = inventory.ffmpeg?.captureBackend === 'wayland';
        if (portal && forControl) { QP.toast('En Wayland puedes compartir pantalla. El control remoto requiere X11.', 'warning'); return; }
        await startNativeScreenShare(targetPeerId, cancelled, portal);
        return;
      }
      const shareAudio = await askAndroidScreenAudio();
      if (shareAudio === null || cancelled()) return;
      const profile = screenTransmissionConfig('settings', targetPeerId);
      const source = forControl || document.getElementById('androidRemoteScreenCapture')?.checked ? 'remote-desktop' : 'desktop';
      const result = await QP.api('/api/voice/screen-share/platform-start', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...profile, encoder: 'auto', encoderPreset: null, source,
          fps: Math.min(60, profile.fps), targetPeerId, shareAudio })
      });
      if (cancelled()) { await stopScreenShare(); return; }
      const video = result.profile;
      nativeSharing = true;
      voiceState.isScreenSharing = true;
      voiceState.nativeEncoder = video;
      activeScreenTargetPeerId = targetPeerId;
      createOrUpdateScreenTile('local', 'Tú · Pantalla', video.Width ?? video.width, video.Height ?? video.height,
        video.CodecId ?? video.codecId, video.Fps ?? video.fps, true);
    } catch (error) {
      if (!cancelled()) showSetup(error.message);
    } finally {
      videoStartPending = false;
      renderVoice();
    }

    function showSetup(failure = '') {
      pendingScreenStart = { targetPeerId, forControl, failure };
      captureSetupMessage = '';
      openScreenSettingsModal('video');
    }
  }

  async function toggleCamera(){if(localVideoKind==='camera'&&nativeSharing)await stopScreenShare();else await chooseCamera();}

  function readCameraChoice(value) {
    if (value === 'facing:user' || value === 'facing:environment') {
      cameraFacing = value.slice(7); cameraDeviceId = '';
    } else cameraDeviceId = value;
  }

  async function refreshCameraChoices(selectId,selected=cameraDeviceId){const devices=await QP.api('/api/voice/cameras');const select=document.getElementById(selectId);if(!select)return;select.replaceChildren(...devices.map(d=>new Option(d.name,d.id)));if(devices.some(d=>d.id===selected))select.value=selected;}

  async function chooseCamera() {
    if (videoStartPending || videoSettingsPending || videoStopPending || cameraPickerPending || !activeCallsList().length) return;
    const dialog = document.getElementById('voiceCameraPicker');
    if (dialog.open) return;
    cameraPickerPending = true; renderVoice();
    try {
      await refreshCameraChoices('voiceCameraPickerSelect');
      if (!activeCallsList().length) return;
      dialog.showModal(); document.getElementById('voiceCameraPickerSelect').focus();
    } catch (error) { QP.toast('No se pudieron consultar las cámaras: ' + error.message, 'error'); }
    finally { cameraPickerPending = false; renderVoice(); }
  }



  async function startCamera(){
  if(videoStartPending||videoStopPending||!activeCallsList().length)return;
  const source=cameraDeviceId||document.getElementById('voiceCameraPickerSelect')?.value;if(!source){QP.toast('Elige una cámara nativa.','warning');return;}
  if(nativeSharing||voiceState.isScreenSharing)await stopScreenShare();
  videoStartPending=true;const operation=++videoOperation;
  try{localVideoKind='camera';const p=getScreenProbeProfile();const settings={...screenShareConfig,source,width:p.width,height:p.height,fps:Math.min(60,p.fps),targetPeerId:null};if(androidCapture)Object.assign(settings,{encoder:'auto',encoderPreset:null});
    const result=await QP.api('/api/voice/screen-share/'+(androidCapture?'platform-start':'native-start'),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(settings)});
    if(operation!==videoOperation||!activeCallsList().length){await stopScreenShare();return;}
    const value=result.profile;nativeSharing=true;voiceState.isScreenSharing=true;voiceState.nativeEncoder=value;cameraDeviceId=source;
    createOrUpdateScreenTile('local','Tú · Cámara',value.Width||value.width,value.Height||value.height,value.CodecId||value.codecId,value.Fps||value.fps,true);
    await refreshCameraChoices('voiceCameraSelect',source);
  }catch(error){QP.toast('No se pudo activar la cámara: '+error.message,'error');}finally{videoStartPending=false;cameraSwitchPending=false;renderVoice();}
}

  const verifiedEncoderProfiles = new Map();





  // Browser timers require their Window receiver; calling a detached timer as
  // timing.schedule(...) raises "Illegal invocation" in Chromium/WebView2.






  function stopCanvasFrameExtraction(){screenCaptureActive=false;screenTransmissionReady=false;return Promise.resolve();}

  function stopScreenShare() {
    ++videoOperation;
    cancelNativeSourcePicker?.();
    if (document.getElementById('androidScreenSharePicker')?.open) document.getElementById('androidScreenSharePicker').close();
    if (videoStopPending) return videoStopPending;
    const stopping = stopScreenShareCore();
    videoStopPending = stopping; renderVoice();
    const finished = () => { if (videoStopPending === stopping) videoStopPending = null; renderVoice(); };
    stopping.then(finished, finished);
    return stopping;
  }

  async function stopScreenShareCore() {
    clearDecoderWarnings(true);
    const wasSharing = !!screenStream || nativeSharing || !!voiceState.isScreenSharing;
    const wasCamera = localVideoKind === 'camera';
    localVideoKind = 'screen';
    if (beforeCameraConfig) { screenShareConfig = beforeCameraConfig; beforeCameraConfig = null; }
    nativeSharing = false;
    browserCaptureSelected = false;
    browserSourceBounds = null;
    stopScreenAudioCapture();
    const captureStopped = stopCanvasFrameExtraction();

    if (screenStream) {
      screenStream.getTracks().forEach(t => {
        try { t.onended = null; t.stop(); } catch { }
      });
      screenStream = null;
    }
    removeScreenTile('local');
    await captureStopped;

    try {
      const requestId = crypto.randomUUID();
      localVideoStopRequests.add(requestId);
      if (localVideoStopRequests.size > 64) localVideoStopRequests.delete(localVideoStopRequests.values().next().value);
      await QP.api('/api/voice/screen-share/stop', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ requestId })
      });
    } catch { }

    voiceState.isScreenSharing = false;
    activeScreenTargetPeerId = null;
    renderVoice();

    removeScreenTile('local');
    if (wasSharing && !cameraSwitchPending) QP.toast(wasCamera ? 'Cámara desactivada' : 'Has dejado de compartir la pantalla');
  }

  // --- Dynamic Multi-User Stream Grid Manager ---

  function initScreenViewer(entry, body, infoButton, resetButton) {
    const pointers = new Map();
    let tap;
    let zoom = 1, x = 0, y = 0;
    const canUseViewerGestures = () => entry.cardEl === fullscreenTile && !entry.remoteInput?.driving;
    const headerIsVisible = () => getComputedStyle(entry.headerEl).visibility === 'visible';
    const toggleHeader = visible => {
      if (visible) {
        entry.cardEl.classList.add('has-hidden-stream-header');
        for (const details of entry.headerEl.querySelectorAll('details[open]')) details.open = false;
      } else revealMediaLabels();
    };
    const setInfo = visible => {
      entry.cardEl.classList.toggle('show-stream-info', visible);
      infoButton.setAttribute('aria-expanded', String(visible));
    };
    setInfo(true);
    infoButton.addEventListener('click', () => setInfo(!entry.cardEl.classList.contains('show-stream-info')));
    resetButton.hidden = true;
    body.tabIndex = -1;
    body.setAttribute('role', 'img');
    body.setAttribute('aria-label', 'Vídeo');

    function constrainedOffsets(box, width, height) {
      const limitX = Math.max(0, (width - box.width) / 2), limitY = Math.max(0, (height - box.height) / 2);
      return { x: Math.max(-limitX, Math.min(limitX, x)), y: Math.max(-limitY, Math.min(limitY, y)) };
    }
    function frameRect(box, frame) {
      const width = frame.width * zoom, height = frame.height * zoom;
      const offset = constrainedOffsets(box, width, height);
      body.classList.toggle('is-zoomed', zoom > 1);
      if (resetButton.hidden !== (zoom === 1)) resetButton.hidden = zoom === 1;
      const label = Math.round(zoom * 100) + '%';
      if (resetButton.textContent !== label) resetButton.textContent = label;
      return new DOMRect(frame.x + offset.x - (width - frame.width) / 2, frame.y + offset.y - (height - frame.height) / 2, width, height);
    }
    function adjust(box, from, to, factor) {
      const frame = QuicNetNativeVideo.fitEntry(box, entry);
      const previousZoom = zoom;
      const nextZoom = Math.max(1, zoom * factor);
      // Keep coordinate calculations well within the integer precision of a double.
      const monitor = entry.remoteInput?.monitor;
      if (!Number.isFinite(nextZoom) || nextZoom * Math.max(frame.width / (monitor?.width ?? 1), frame.height / (monitor?.height ?? 1)) > 1e11) return;
      ({ x, y } = constrainedOffsets(box, frame.width * previousZoom, frame.height * previousZoom));
      zoom = nextZoom;
      const scale = zoom / previousZoom;
      const cx = box.left + box.width / 2, cy = box.top + box.height / 2;
      x = (x + cx - from.x) * scale + to.x - cx;
      y = (y + cy - from.y) * scale + to.y - cy;
      ({ x, y } = constrainedOffsets(box, frame.width * zoom, frame.height * zoom));
      QuicNetNativeVideo.schedule();
    }
    function reset() {
      zoom = 1; x = 0; y = 0;
      for (const id of pointers.keys()) if (body.hasPointerCapture(id)) body.releasePointerCapture(id);
      pointers.clear();
      tap = null;
      QuicNetNativeVideo.schedule();
    }
    resetButton.addEventListener('click', () => { body.focus({ preventScroll: true }); reset(); });
    body.addEventListener('wheel', event => {
      if (!canUseViewerGestures() || !event.deltaY) return;
      event.preventDefault();
      const box = body.getBoundingClientRect();
      const units = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? box.height : 1;
      const anchor = { x: event.clientX, y: event.clientY };
      adjust(box, anchor, anchor, Math.exp(-event.deltaY * units * 0.002));
    }, { passive: false });
    body.addEventListener('pointerdown', event => {
      if (!canUseViewerGestures() || event.button !== 0 || pointers.size >= 2) return;
      tap = pointers.size ? null : { id: event.pointerId, x: event.clientX, y: event.clientY, visible: headerIsVisible() };
      body.focus({ preventScroll: true });
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      body.setPointerCapture(event.pointerId);
    });
    body.addEventListener('pointermove', event => {
      const previous = pointers.get(event.pointerId);
      if (!previous) return;
      const current = { x: event.clientX, y: event.clientY };
      if (tap && Math.hypot(current.x - tap.x, current.y - tap.y) > 6) tap = null;
      pointers.set(event.pointerId, current);
      if (pointers.size === 1) {
        if (zoom > 1) adjust(body.getBoundingClientRect(), previous, current, 1);
        return;
      }
      const [first, second] = pointers.values();
      const other = first === current ? second : first;
      const midpoint = point => ({ x: (point.x + other.x) / 2, y: (point.y + other.y) / 2 });
      const distance = point => Math.max(1, Math.hypot(point.x - other.x, point.y - other.y));
      adjust(body.getBoundingClientRect(), midpoint(previous), midpoint(current), distance(current) / distance(previous));
    });
    for (const event of ['pointerup', 'pointercancel', 'lostpointercapture']) {
      body.addEventListener(event, pointer => {
        pointers.delete(pointer.pointerId);
        if (tap?.id !== pointer.pointerId) return;
        if (event === 'pointerup' && canUseViewerGestures() &&
            Math.hypot(pointer.clientX - tap.x, pointer.clientY - tap.y) <= 6) toggleHeader(tap.visible);
        tap = null;
      });
    }
    body.addEventListener('keydown', event => {
      if (!canUseViewerGestures() || event.altKey || event.ctrlKey || event.metaKey) return;
      const direction = { ArrowUp: [0, 1], ArrowDown: [0, -1], ArrowLeft: [1, 0], ArrowRight: [-1, 0] };
      if (event.key === ' ' || event.key === 'Enter') {
        if (!event.repeat) toggleHeader(headerIsVisible());
      } else if (event.key === '0') reset();
      else if (['+', '=', '-'].includes(event.key) || Object.hasOwn(direction, event.key)) {
        const box = body.getBoundingClientRect();
        const center = { x: box.left + box.width / 2, y: box.top + box.height / 2 };
        const [dx, dy] = direction[event.key] || [0, 0];
        const factor = event.key === '-' ? 1 / 1.25 : dx || dy ? 1 : 1.25;
        adjust(box, center, { x: center.x + dx * 40, y: center.y + dy * 40 }, factor);
      } else return;
      event.preventDefault();
    });
    return { reset, setInfo, frameRect, get zoom() { return zoom; } };
  }

  function getOrInitScreenGrid() {
    const section = document.getElementById('screenShareGridSection');
    const grid = document.getElementById('screenShareGrid');
    return { section, grid };
  }

  function updateGridState() {
    const { section, grid } = getOrInitScreenGrid();
    if (!section || !grid) return;

    const host = document.getElementById('activeCalls');
    const pending = document.getElementById('voicePendingCalls');
    const inCall = roomCallsList().length > 0;
    // Reuse participant nodes and menus so volume/focus and media survive updates.
    for (const [id, participant] of participantCards) {
      const stream = activeScreenStreams.get(normalizePeerId(id));
      participant.card.classList.toggle('hidden', !!stream);
      const parent = inCall && participant.card.classList.contains('is-outgoing') ? pending : activeScreenStreams.size && !stream ? grid : host;
      if (parent && participant.card.parentElement !== parent) parent.append(participant.card);
      const menuParent = stream?.cardEl.querySelector('.screen-tile-actions') || participant.card;
      if (participant.menu.parentElement !== menuParent) menuParent.append(participant.menu);
      stream?.cardEl.classList.toggle('is-speaking', talkingPeers.has(id));
    }
    const self = document.querySelector('.voice-self-tile');
    if (self) {
      const local = [...activeScreenStreams.values()].find(entry => entry.isLocal);
      self.classList.toggle('hidden', !!local);
      const parent = activeScreenStreams.size && !local ? grid : host;
      if (parent && self.parentElement !== parent) parent.append(self);
      local?.cardEl.classList.toggle('is-speaking', localSpeaking);
    }
    host?.classList.toggle('hidden', !!activeScreenStreams.size || (!inCall && !callOperations.size));
    if (pending) pending.hidden = pending.childElementCount === 0;
    const count = grid.querySelectorAll(':scope > :not(.hidden)').length;
    document.querySelector('.voice-stage')?.classList.toggle('has-video', count > 0);
    if (count === 0) {
      section.classList.add('hidden');
      grid.classList.remove('single-stream', 'theater-mode');
    } else {
      section.classList.remove('hidden');
      for (const name of ['grid-1', 'grid-2', 'grid-4', 'grid-many']) grid.classList.remove(name);
      grid.classList.add(count === 1 ? 'grid-1' : count === 2 ? 'grid-2' : count <= 4 ? 'grid-4' : 'grid-many');
    }
  }

  function paintScreenAvatar(entry) {
    const snapshot = voiceStatus || QP.state?.status;
    const peer = entry.isLocal ? snapshot?.node :
      (snapshot?.peers || []).find(peer => normalizePeerId(peer.id) === entry.peerId) ||
      (snapshot?.savedPeers || []).find(peer => normalizePeerId(peer.id) === entry.peerId);
    QP.paintAvatar?.(entry.avatarEl, peer || {id: entry.isLocal ? '' : entry.peerId, name: entry.peerName}, snapshot, 'voice-stream');
  }

  function createOrUpdateScreenTile(peerId, peerName, width, height, codecId, fps, isLocal, kind = 'screen') {
    const { grid } = getOrInitScreenGrid();
    if (!grid) return null;

    const normId = normalizePeerId(peerId);
    let entry = activeScreenStreams.get(normId);
    const resolvedName = peerName || resolvePeerName(normId);

    if (!entry) {
      const card = QP.el('div', 'screen-tile');
      card.dataset.streamPeerId = normId;
      card.setAttribute('role', 'group'); card.setAttribute('aria-label', resolvedName);
      if (isLocal) card.classList.add('is-local-stream');

      // Keep the stream identity with its controls.
      const header = QP.el('div', 'screen-tile-header');
      const userBox = QP.el('div', 'screen-tile-user');

      const avatar = QP.el('div', 'avatar', isLocal ? 'TÚ' : QP.initials(resolvedName));
      const metaBox = QP.el('div', 'screen-tile-meta');
      const nameEl = QP.el('span', 'screen-tile-name', resolvedName);
      const codecBadge = QP.el('span', 'screen-tile-codec',
        `Preparando ${isLocal ? 'envío' : 'recepción'} · ${getCodecNameFromId(codecId)}…`);
      metaBox.append(nameEl, codecBadge);
      userBox.append(avatar, metaBox);

      const actions = QP.el('div', 'screen-tile-actions');
      const infoButton = QP.el('button', 'btn ghost sm screen-info-btn');
      infoButton.append(voiceIcon('info'));
      infoButton.type = 'button'; infoButton.title = 'Información del vídeo';
      infoButton.setAttribute('aria-label', infoButton.title);
      codecBadge.id = `stream-info-${normId}`; infoButton.setAttribute('aria-controls', codecBadge.id);
      const resetButton = QP.el('button', 'btn ghost sm screen-zoom-reset', '100%');
      resetButton.type = 'button'; resetButton.title = 'Ajustar imagen completa';
      resetButton.setAttribute('aria-label', resetButton.title);
      actions.append(infoButton, resetButton);
      const transmissionBtn = document.createElement('button');
      transmissionBtn.className = 'btn ghost sm icon-only-btn screen-transmission-btn';
      transmissionBtn.type = 'button';
      transmissionBtn.title = isLocal ? 'Ajustes de mi transmisión' : 'Ajustes de reproducción';
      transmissionBtn.setAttribute('aria-label', transmissionBtn.title);
      transmissionBtn.setAttribute('aria-haspopup', 'dialog');
      transmissionBtn.append(voiceIcon('settings'));
      transmissionBtn.addEventListener('click', () => openScreenSettingsModal('video', !isLocal));
      actions.append(transmissionBtn);

      let muteBtn = null;
      let volSlider = null;
      let volGroup = null;
      let volumeToggle = null;

      if (!isLocal) {
        volGroup = QP.el('details', 'screen-tile-vol-group');
        volumeToggle = QP.el('summary', 'btn ghost sm icon-only-btn screen-volume-btn');
        volumeToggle.title = 'Audio de la transmisión'; volumeToggle.setAttribute('aria-label', volumeToggle.title);
        volumeToggle.append(voiceIcon('volume'));
        muteBtn = document.createElement('button');
        muteBtn.type = 'button';
        muteBtn.className = 'btn ghost sm icon-only-btn screen-mute-btn';
        muteBtn.replaceChildren(voiceIcon('volume'));
        muteBtn.title = 'Silenciar audio del vídeo'; muteBtn.setAttribute('aria-label', muteBtn.title);

        volSlider = document.createElement('input');
        volSlider.type = 'range';
        volSlider.min = '0';
        volSlider.max = '100';
        volSlider.value = '100';
        volSlider.className = 'screen-tile-volume';
        volSlider.title = 'Volumen del vídeo'; volSlider.setAttribute('aria-label', volSlider.title);

        const volumePanel = QP.el('div', 'screen-tile-volume-panel');
        volumePanel.append(muteBtn, volSlider);
        volGroup.append(volumeToggle, volumePanel);
        volGroup.addEventListener('keydown', event => {
          if (event.key !== 'Escape' || !volGroup.open) return;
          event.preventDefault(); event.stopPropagation();
          volGroup.open = false;
          volumeToggle.focus();
        });
      }

      const theaterBtn = document.createElement('button');
      theaterBtn.className = 'btn ghost sm icon-only-btn screen-theater-btn';
      theaterBtn.append(voiceIcon('focus'));
      theaterBtn.title = 'Destacar este vídeo'; theaterBtn.setAttribute('aria-label', theaterBtn.title);
      theaterBtn.addEventListener('click', () => toggleTheaterStream(normId));

      const fullscreenBtn = document.createElement('button');
      fullscreenBtn.className = 'btn ghost sm icon-only-btn screen-fullscreen-btn';
      fullscreenBtn.type = 'button';
      fullscreenBtn.setAttribute('aria-pressed', 'false');
      fullscreenBtn.append(voiceIcon('expand'));
      fullscreenBtn.title = 'Pantalla completa'; fullscreenBtn.setAttribute('aria-label', fullscreenBtn.title);
      fullscreenBtn.addEventListener('click', () => toggleTileFullscreen(card));

      if (volGroup) {
        actions.append(volGroup, theaterBtn, fullscreenBtn);
      } else {
        actions.append(theaterBtn, fullscreenBtn);
      }

      if (isLocal) {
        const stopBtn = document.createElement('button');
        stopBtn.className = 'btn sm danger';
        stopBtn.append(voiceIcon('stop'));
        stopBtn.title = 'Detener mi vídeo'; stopBtn.setAttribute('aria-label', stopBtn.title);
        stopBtn.addEventListener('click', stopScreenShare);
        actions.append(stopBtn);
      }

      header.append(userBox, actions);

      // Native presentation viewport; the WebView contains only controls.
      const body = QP.el('div', 'screen-tile-body');
      const videoEl = document.createElement('div');

      // Hidden compatibility placeholders contain no decoded pixels.
      const canvasEl = document.createElement('div');
      canvasEl.className = 'hidden';
      const canvasCtx = null;

      const loadingEl = QP.el('div', 'screen-tile-loading', 'Conectando vídeo…');
      loadingEl.setAttribute('role', 'status');

      // Encoded pixel dimensions must never determine the viewer's layout size.
      const media = QP.el('div', 'screen-tile-media');
      media.append(videoEl, canvasEl);
      body.append(media, loadingEl);
      card.append(header, body);
      grid.appendChild(card);

      const mediaSource=null, sourceBuffer=null, bufferQueue=[]; let isAppending=false;
      entry = {
        peerId: normId,
        peerName: resolvedName,
        width,
        height,
        codecId,
        fps,
        mediaSource,
        getSourceBuffer: () => sourceBuffer,
        bufferQueue,
        isAppendingRef: () => isAppending,
        setIsAppending: (val) => { isAppending = val; },
        videoEl,
        canvasEl,
        canvasCtx,
        loadingEl,
        cardEl: card,
        headerEl: header,
        codecBadge,
        nameEl,
        avatarEl: avatar,
        isLocal,
        kind,
        audioContext: null,
        gainNode: null,
        audioVolume: 1.0,
        audioMuted: false,
        audioPlayer: null,
        audioPending: [],
        audioPendingFrames: 0,
        audioSetup: null,
        audioFailed: false,
        volSlider,
        muteBtn
      };
      entry.viewer = initScreenViewer(entry, body, infoButton, resetButton);
      entry.remoteInput = globalThis.QuicNetRemoteInput?.attach(entry, body, actions, () => toggleTileFullscreen(card), () => {
        const box = body.getBoundingClientRect();
        return QuicNetNativeVideo.frameGeometry(entry, box);
      });
      QuicNetNativeVideo.attach(entry, body);

      if (muteBtn && volSlider) {
        const updateVolumeIcons = () => {
          const silent = entry.audioMuted || entry.audioVolume === 0;
          volumeToggle.replaceChildren(voiceIcon('volume', silent));
          muteBtn.replaceChildren(voiceIcon('volume', silent));
        };
        muteBtn.addEventListener('click', (e) => {
          e.stopPropagation();
          entry.audioMuted = !entry.audioMuted;
          resetScreenAudioPlayback(entry);
          updateVolumeIcons();
          muteBtn.title = entry.audioMuted ? 'Reactivar audio del vídeo' : 'Silenciar audio del vídeo';
          muteBtn.setAttribute('aria-label', muteBtn.title);
          muteBtn.classList.toggle('is-muted', entry.audioMuted);
          updateScreenAudioGain(entry);
          if (entry.audioContext && entry.audioContext.state === 'suspended') {
            entry.audioContext.resume().catch(() => {});
          }
        });

        volSlider.addEventListener('input', (e) => {
          e.stopPropagation();
          const val = parseFloat(volSlider.value) / 100;
          entry.audioVolume = val;
          if (val === 0) resetScreenAudioPlayback(entry);
          updateScreenAudioGain(entry);
          updateVolumeIcons();
          if (entry.audioContext && entry.audioContext.state === 'suspended') {
            entry.audioContext.resume().catch(() => {});
          }
        });
      }

      card.addEventListener('click', () => {
        if (entry && entry.audioContext && entry.audioContext.state === 'suspended') {
          entry.audioContext.resume().catch(() => {});
        }
      });

      activeScreenStreams.set(normId, entry);

      updateGridState();
    } else {
      // Update metadata
      entry.width = width;
      entry.height = height;
      entry.codecId = codecId;
      entry.fps = fps;
      entry.kind = kind;
      entry.remoteInput?.render();
      QuicNetNativeVideo.schedule();
      if (entry.nameEl && resolvedName) {
        entry.peerName = resolvedName;
        entry.nameEl.textContent = resolvedName;
        entry.cardEl.setAttribute('aria-label', resolvedName);
      }
      if (entry.codecBadge && !entry.nativeStats) {
        entry.codecBadge.textContent = `Preparando ${isLocal ? 'envío' : 'recepción'} · ${getCodecNameFromId(codecId)}…`;
      }
      if (isLocal && screenStream && entry.videoEl && !entry.videoEl.srcObject) {
        entry.videoEl.srcObject = screenStream;
        entry.videoEl.play().catch(() => {});
        entry.videoEl.classList.remove('hidden');
        if (entry.canvasEl) entry.canvasEl.classList.add('hidden');
      }
    }

    paintScreenAvatar(entry);
    updateDecoderWarningForStream(entry);
    return entry;
  }

  function removeScreenTile(peerId) {
    QuicNetNativeVideo.detach(normalizePeerId(peerId));
    if (!peerId) return;
    const normId = normalizePeerId(peerId);
    let entry = activeScreenStreams.get(normId);

    if (!entry) {
      for (const [k, v] of activeScreenStreams.entries()) {
        if (k.includes(normId) || normId.includes(k)) {
          entry = v;
          break;
        }
      }
    }

    if (!entry) return;

    entry.remoteInput?.destroy();
    for (const participant of participantCards.values()) {
      if (entry.cardEl.contains(participant.menu)) participant.card.append(participant.menu);
    }
    if (entry.cardEl === fullscreenTile) exitTileFullscreen();
    if (entry.cardEl && entry.cardEl.parentNode) {
      entry.cardEl.parentNode.removeChild(entry.cardEl);
    }
    if (entry.videoEl) {
      try {
        if (entry.videoFrameCallbackId != null) entry.videoEl.cancelVideoFrameCallback?.(entry.videoFrameCallbackId);
        entry.videoEl.pause?.();
        entry.videoEl.src = '';
        entry.videoEl.srcObject = null;
      } catch { }
    }
    if (entry.videoDecoder) {
      try { entry.videoDecoder.close(); } catch { }
      entry.videoDecoder = null;
    }
    resetScreenAudioPlayback(entry);
    entry.audioPlayer?.destroy(); entry.audioPlayer = null;
    if (entry.audioContext) {
      entry.audioContext.onstatechange = null;
      try { entry.audioContext.close(); } catch { }
      entry.audioContext = null;
      entry.gainNode = null;
    }
    activeScreenStreams.delete(entry.peerId);
    updateGridState();
  }

  function toggleTheaterStream(peerId) {
    const { grid } = getOrInitScreenGrid();
    if (!grid) return;

    const normId = normalizePeerId(peerId);
    const isTheater = grid.classList.contains('theater-mode');
    if (isTheater) {
      grid.classList.remove('theater-mode');
      grid.querySelectorAll('.screen-tile').forEach(t => t.classList.remove('theater-focused'));
    } else {
      grid.classList.add('theater-mode');
      grid.querySelectorAll('.screen-tile').forEach(t => {
        if (normalizePeerId(t.dataset.streamPeerId) === normId) {
          t.classList.add('theater-focused');
          grid.prepend(t);
        } else {
          t.classList.remove('theater-focused');
        }
      });
    }
  }

  function currentFullscreenElement() {
    return document.fullscreenElement || document.webkitFullscreenElement;
  }

  function clearTileFullscreen() {
    ++tileFullscreenRevision;
    const tile = fullscreenTile;
    if (tileFullscreenMode === 'desktop') setDesktopVideoFullscreen(false);
    if (localSettingsAnchor) closeScreenSettingsModal();
    fullscreenTile = null; tileFullscreenMode = '';
    if (!tile) return;
    tile.querySelector('#remoteScreenSettingsModal')?.remove();
    const toastHost = tile.querySelector('.toast-host');
    if (toastHost) document.body.append(toastHost);
    tile.classList.remove('is-tile-fullscreen', 'has-hidden-stream-header');
    const body = tile.querySelector('.screen-tile-body');
    body.tabIndex = -1;
    body.removeAttribute('aria-description');
    const entry = activeScreenStreams.get(tile.dataset.streamPeerId);
    entry?.remoteInput?.pause();
    entry?.viewer?.setInfo(tilePreviousInfo);
    entry?.viewer?.reset();
    const button = tile.querySelector('.screen-fullscreen-btn');
    if (button) {
      button.disabled = false;
      button.title = 'Pantalla completa'; button.setAttribute('aria-label', button.title);
      button.setAttribute('aria-pressed', 'false'); button.replaceChildren(voiceIcon('expand'));
      if (tile.isConnected && document.body.dataset.page === 'voice') button.focus({ preventScroll: true });
    }
  }

  async function exitTileFullscreen() {
    const nativeTile = fullscreenTile && currentFullscreenElement() === fullscreenTile;
    clearTileFullscreen();
    if (nativeTile) {
      try {
        if (document.exitFullscreen) await document.exitFullscreen();
        else document.webkitExitFullscreen?.();
      } catch (error) { console.warn('No se pudo salir de pantalla completa:', error); }
    }
  }

  async function toggleTileFullscreen(tile) {
    if (fullscreenTile === tile) { await exitTileFullscreen(); return; }
    if (fullscreenTile) await exitTileFullscreen();
    if (!tile.isConnected) return;
    const revision = ++tileFullscreenRevision;
    fullscreenTile = tile; tileFullscreenMode = 'fallback';
    tile.classList.add('is-tile-fullscreen');
    const toastHost = document.querySelector('.toast-host');
    if (toastHost) tile.append(toastHost);
    const viewer = activeScreenStreams.get(tile.dataset.streamPeerId)?.viewer;
    tilePreviousInfo = tile.classList.contains('show-stream-info');
    viewer?.setInfo(false); viewer?.reset();
    const body = tile.querySelector('.screen-tile-body');
    body.tabIndex = 0;
    body.setAttribute('aria-description', 'Usa + y − para ampliar, las flechas para mover la imagen y 0 para ajustarla.');
    const button = tile.querySelector('.screen-fullscreen-btn');
    button.title = 'Salir de pantalla completa'; button.setAttribute('aria-label', button.title);
    button.setAttribute('aria-pressed', 'true'); button.replaceChildren(voiceIcon('close'));
    body.focus({ preventScroll: true });
    revealMediaLabels();
    if (setDesktopVideoFullscreen(true)) { tileFullscreenMode = 'desktop'; return; }
    if (globalThis.QuicNetRemoteInput?.isHosting) return;
    try {
      if (tile.requestFullscreen && document.fullscreenEnabled !== false) {
        button.disabled = true; await tile.requestFullscreen();
      } else if (tile.webkitRequestFullscreen) {
        tile.webkitRequestFullscreen();
      }
    } catch (error) { console.info('Vídeo ampliado dentro de la aplicación:', error.message); }
    finally { button.disabled = false; }
    if (revision !== tileFullscreenRevision && currentFullscreenElement() === tile) {
      try {
        if (document.exitFullscreen) await document.exitFullscreen();
        else document.webkitExitFullscreen?.();
      } catch { /* The stream may already have been removed. */ }
    }
  }

  const screenAudioCapture = QuicNetMedia.createScreenAudioCapture({
    api: (...args) => QP.api(...args), sendBinary: packet => QP.sendBinary(packet),
    toast: (...args) => QP.toast(...args), getCapabilities: () => nativeCapabilities
  });
  const {start: startScreenAudioCapture, stop: stopScreenAudioCapture} = screenAudioCapture;
  const {play: playScreenAudioChunk, reset: resetScreenAudioPlayback, updateGain: updateScreenAudioGain, configure: configureScreenAudioPlayback} =
    QuicNetMedia.createScreenAudioPlayback({getStreams: () => activeScreenStreams, normalizePeerId, toast: (...args) => QP.toast(...args)});
  function recordScreenFrameRendered(entry) {
    if (activeScreenStreams.get(entry.peerId) !== entry) return;
    entry.renderedFrameCount = (entry.renderedFrameCount || 0) + 1;
    entry.playbackCountUnavailable = false;
    entry.loadingEl?.classList.add('hidden');
  }

  // --- WebSocket Stream Chunk Delivery ---

  function onWsBinaryReceived(arrayBuffer){if(!arrayBuffer||arrayBuffer.byteLength<17)return;const view=new Uint8Array(arrayBuffer);if(view[0]===4)playScreenAudioChunk(parseGuidFromBytes(view,1),view.subarray(17));}

  function onScreenShareStarted(data) {
    if (!data) return;
    const isLocal = data.peerId === 'local' || data.peerId === 'me';
    const normId = normalizePeerId(data.peerId);
    let peerName = data.peerName;
    if (isLocal && data.kind === 'camera') localVideoKind = 'camera';
    if (!peerName || peerName === 'Contacto' || peerName === 'Peer') {
      peerName = resolvePeerName(normId);
    }
    createOrUpdateScreenTile(normId, (isLocal ? 'Tú' : peerName) + (data.kind === 'camera' ? ' · Cámara' : ' · Pantalla'), data.width || 1280, data.height || 720, data.codecId ?? 1, data.fps || 30, isLocal, data.kind);
  }

  function onScreenShareDetenido(data) {
    if (!data) return;
    const normId = normalizePeerId(data.peerId);
    if (normId === 'local' || normId === 'me') {
      // This stop was already applied locally. Its delayed server acknowledgement
      // must not stop a new capture that has since taken over the camera.
      if (data.requestId && localVideoStopRequests.has(data.requestId)) return;
      clearDecoderWarnings(true);
      ++videoOperation;
      cancelNativeSourcePicker?.();
      localVideoKind = 'screen';
      if (beforeCameraConfig) { screenShareConfig = beforeCameraConfig; beforeCameraConfig = null; }
      nativeSharing = false;
      browserCaptureSelected = false;
      browserSourceBounds = null;
      voiceState.isScreenSharing = false;
      stopCanvasFrameExtraction();
      stopScreenAudioCapture();
      screenStream?.getTracks().forEach(track => track.stop());
      screenStream = null;
      renderVoice();
    }
    clearDecoderWarnings(false, normId);
    const peerName = resolvePeerName(normId);
    removeScreenTile(normId);
    QP.toast(`${peerName || 'A participant'} stopped screen sharing`);
  }

  function onScreenFrameReceived(data) {
    // Handled primarily via high-efficiency WebSocket binary stream
  }
})();
