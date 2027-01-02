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
  let audioDeviceFeedback = '';
  let micTestPending = false;
  let micTestOwned = false;
  let micTestRevision = 0;
  let voiceStateRevision = 0;
  const participantCards = new Map();
  let codecPreviewTarget = null;

  let fullscreenTile = null;
  let tileFullscreenMode = '';
  let localSettingsAnchor = null;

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
      if (!room.querySelector('.voice-person-menu[open]')) room.classList.add('is-media-idle');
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
      positionRoomStatus();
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
    revealMediaLabels();
    document.getElementById('view-voice').addEventListener('keydown', event => {
      if (event.key === 'Escape' && !event.defaultPrevented && !drawer.hidden && !document.querySelector('dialog[open], .voice-person-menu[open], .modal-backdrop:not(.hidden):not(#screenShareSettingsModal)')) {
        setVoiceDrawer(false); toggle.focus({ preventScroll: true }); event.preventDefault();
      }
    });
  }

  function positionRoomStatus() {
    const stage = document.querySelector('.voice-stage');
    const status = stage?.querySelector('.voice-room-status');
    if (!status) return;
    const compact = stage.classList.contains('has-session-controls') && matchMedia('(pointer:coarse), (max-width:760px) and (hover:none)').matches;
    const destination = stage.querySelector(compact ? '.voice-room-media' : '.voice-dock');
    if (destination && status.parentElement !== destination) destination.prepend(status);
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
  const localVideoStopRequests = new Set();
  let cameraPickerPending = false;
  let cameraSwitchPending = false;
  let cameraFacing = 'user';
  let cameraDeviceId = '';
  try {
    cameraDeviceId = localStorage.getItem('quicnet.cameraDeviceId') || '';
    if (localStorage.getItem('quicnet.cameraFacing') === 'environment') cameraFacing = 'environment';
  } catch { }
  const androidCapture = /Android/i.test(navigator.userAgent);
  let pendingRemoteScreen = null;
  let activeScreenTargetPeerId = null;
  let screenCaptureActive = false;
  let screenTransmissionReady = false;

  const activeScreenStreams = new Map(); // peerId.toLowerCase() -> entry
  const videoReceptionPending = new Set();
  const remoteScreenCodecCapabilities = new Map();
  let screenCodecCapabilityPromise = null;
  let localScreenEncoderCodecMask = 0;
  let localScreenDecoderCodecMask = 0;

  let screenShareConfig = { ...QuicNetMedia.callCodecs.shareDefaults, shareAudio: false, allowControl: true };
  let remoteShare = null;

  let currentIncomingCall = null;
  let nativeCapabilities = null;
  let nativeCapabilitiesPromise = null;
  let pendingScreenStart = null;
  let captureSetupMessage = '';
  let nativeSharing = false;
  let nativeStartPending = false;
  let fallbackInProgress = false;
  let mediaEvidenceTimer = null;
  let roomDurationTimer = null;
  let roomStartedAt = null;
  let capturePickerSource = null;
  let mediaEvidence = null;
  let mediaEvidencePromise = null;
  const screenReception = new Map();

  // Fields that change during a call and are read by more than one call module.
  // Everything else reaches a module as an explicit dependency.
  const roomState = {
    get voiceState() { return voiceState; },
    get codecPreviewTarget() { return codecPreviewTarget; },
    get screenShareConfig() { return screenShareConfig; }, set screenShareConfig(value) { screenShareConfig = value; },
    get remoteShare() { return remoteShare; }, set remoteShare(value) { remoteShare = value; },
    get nativeSharing() { return nativeSharing; },
    get pickingSource() { return !!cancelNativeSourcePicker; },
    get capturePickerSource() { return capturePickerSource; },
    get mediaEvidencePromise() { return mediaEvidencePromise; }, set mediaEvidencePromise(value) { mediaEvidencePromise = value; },
    get mediaEvidence() { return mediaEvidence; }, set mediaEvidence(value) { mediaEvidence = value; },
    get nativeCapabilities() { return nativeCapabilities; },
    get activeScreenTargetPeerId() { return activeScreenTargetPeerId; },
    get pendingScreenStart() { return pendingScreenStart; },
    get captureSetupMessage() { return captureSetupMessage; }, set captureSetupMessage(value) { captureSetupMessage = value; },
    get nativeCapabilitiesPromise() { return nativeCapabilitiesPromise; },
    get tileFullscreenMode() { return tileFullscreenMode; }, set tileFullscreenMode(value) { tileFullscreenMode = value; },
    get fullscreenTile() { return fullscreenTile; }, set fullscreenTile(value) { fullscreenTile = value; },
    get localSpeaking() { return localSpeaking; },
    get voiceStatus() { return voiceStatus; },
    get screenStream() { return screenStream; },
    get localSettingsAnchor() { return localSettingsAnchor; },
    get audioDeviceFeedback() { return audioDeviceFeedback; }, set audioDeviceFeedback(value) { audioDeviceFeedback = value; },
    get voiceStateRevision() { return voiceStateRevision; }, set voiceStateRevision(value) { voiceStateRevision = value; },
    get currentIncomingCall() { return currentIncomingCall; }, set currentIncomingCall(value) { currentIncomingCall = value; }
  };
  const screenAudioCapture = QuicNetMedia.createScreenAudioCapture({
    api: (...args) => QP.api(...args), sendBinary: packet => QP.sendBinary(packet),
    toast: (...args) => QP.toast(...args), getCapabilities: () => nativeCapabilities
  });
  const {start: startScreenAudioCapture, stop: stopScreenAudioCapture} = screenAudioCapture;
  const {play: playScreenAudioChunk, reset: resetScreenAudioPlayback, updateGain: updateScreenAudioGain, configure: configureScreenAudioPlayback} =
    QuicNetMedia.createScreenAudioPlayback({getStreams: () => activeScreenStreams, normalizePeerId, toast: (...args) => QP.toast(...args)});
  const { screenCodecDefinitions, codecMaskBit, encoderHardware, formatOutput, getCodecId } = QuicNetMedia.callCodecs;
  const { codecReceiverState, codecReception, recordDecoderDiagnostic, syncCodecParticipants,
    decoderWarnings, renderDecoderWarnings, decoderDiagnostics, clearDecoderWarnings, updateDecoderWarningForStream } = QuicNetMedia.createCodecDiagnostics({
    roomState, normalizePeerId, remoteScreenCodecCapabilities, localScreenAllowed, resolvePeerName,
    openScreenSettingsModal, activeScreenStreams, renderMediaSettings
  });
  const screenQuality = QuicNetMedia.createScreenQuality({
    roomState, androidCapture, screenReception, normalizePeerId, activeCallsList, localScreenAllowed,
    remoteScreenCodecCapabilities, resolvePeerName, onEvidence: renderMediaSettings
  });
  const { screenTransmission, cameraTransmission, selectedEncoder, refreshMediaEvidence } = screenQuality;
  const { initCallSettings, renderCallSettings, connectionSummary, connectionState, loadCallPreferences } = QuicNetMedia.createCallSettings({
    roomState, androidCapture, captureBounds, quality: screenQuality, codecReceiverState, codecReception, onChange: renderMediaSettings, refreshVoice
  });
  const { renderCaptureSetup, checkCaptureSetup, captureIssue } = QuicNetMedia.createCaptureSetup({
    roomState, screenEncoderAvailable, continueScreenStart, loadNativeCapabilities, refreshScreenCodecCapabilities
  });
  const { createOrUpdateScreenTile, exitTileFullscreen, currentFullscreenElement, clearTileFullscreen,
    removeScreenTile, paintScreenAvatar, updateGridState } = QuicNetMedia.createScreenViewer({
    roomState, stopOwnedMicTest, revealMediaLabels, roomCallsList, participantCards, activeScreenStreams,
    normalizePeerId, talkingPeers, callOperations, resolvePeerName, voiceIcon, openScreenSettingsModal,
    stopScreenShare, resetScreenAudioPlayback, updateScreenAudioGain, updateDecoderWarningForStream,
    closeScreenSettingsModal, closeRemoteScreen
  });
  QP.videoDelay = QuicNetMedia.createVideoDelay({ roomState, activeScreenStreams, normalizePeerId });
  const { openRemoteScreen, remoteScreenState, installVirtualScreen, deviceScreen } = QuicNetMedia.createRemoteScreen({
    roomState, normalizePeerId, resolvePeerName, openPicker: openSourcePicker, planTransmission: screenQuality.planTransmission,
    requestScreen: requestPeerScreenShare
  });
  const { loadAudioDevices, setDevice, updateOutgoingTone, deviceRows, switching, confirmDevice } = QuicNetMedia.createCallDevices({
    roomState, renderVoice, activeCallsList, refreshVoice
  });
  const { initFloatingCall, renderFloatingCallSpeaker } = QuicNetMedia.createFloatingCall({
    roomState, talkingPeers
  });
  const { respondToIncomingCall, isIncomingVoiceCall, showIncomingCall, syncIncomingCall, hideIncomingCall } = QuicNetMedia.createIncomingCall({
    roomState, ensureMicrophonePermission, refreshVoice
  });
  const { initCallShares, renderCallShares, openShares, sharedOut } = QuicNetMedia.createCallShares({
    roomState, voiceIcon, normalizePeerId, resolvePeerName, activeCallsList, activeScreenStreams, localPeerMutes, localOutboundMutes,
    localScreenAllowed, localVideo, exitTileFullscreen, renderVoice, toggleMute, togglePeerMute, toggleOutboundMute, toggleCamera,
    toggleScreenShare, toggleVideoReception, openRemoteScreen
  });

  function localVideo() {
    const on = nativeSharing || !!voiceState.isScreenSharing || !!screenStream;
    return { camera: on && localVideoKind === 'camera', screen: on && localVideoKind !== 'camera',
      busy: videoStartPending || !!videoStopPending || cameraPickerPending };
  }

  function syncNativeScreenState(state) {
    if (state.isNativeScreenSharing) activeScreenTargetPeerId = state.screenShareTargetPeerId || null;
    else screenReception.clear();
    renderMediaSettings();
  }

  function renderMediaSettings() {
    renderCallSettings(videoStartPending || !!videoStopPending);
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

  function continueScreenStart(encoder) {
    const request = pendingScreenStart;
    if (encoder) Object.assign(screenShareConfig, { codec: encoder.Codec, codecExplicit: true, encoder: encoder.Id, encoderPreset: '' });
    if (request) closeScreenSettingsModal();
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
        renderCaptureSetup();
        const working = new Set((data.nativeEncoders || []).filter(item => item.Available && encoderHardware(item)).map(item => item.Codec));
        const accelerated = screenCodecDefinitions.filter(item => working.has(item.name)).map(item => item.label.split(' / ')[0]);
        if (status) status.textContent = data.nativeCaptureAvailable === false ? data.ffmpeg?.message || 'No hay codificadores disponibles.' :
          accelerated.length ? 'Codifica con la GPU ' + accelerated.join(', ') : 'Codifica con la CPU';
        return data;
      }).catch(error => {
        nativeCapabilities = null; // A temporary backend failure must be retryable.
        if (status) status.textContent = 'No se pudo consultar el equipo. Puedes volver a detectar desde los ajustes de vídeo.';
        renderCaptureSetup();
        return { nativeEncoders: [], error: error.message };
      }).finally(() => { nativeCapabilitiesPromise = null; });
    return nativeCapabilitiesPromise;
  }

  function captureBounds(sourceId = voiceState.nativeSettings?.Source ?? voiceState.nativeSettings?.source ?? screenShareConfig.source) {
    // Settings no longer choose a source. Until the share action confirms one,
    // use display limits rather than binding the choices to the last window.
    const displays = captureDisplays();
    if (!nativeSharing && !nativeStartPending) {
      if (displays.length) return { width: Math.max(...displays.map(d => d.Width)), height: Math.max(...displays.map(d => d.Height)), exact: false,
        fps: displays.length === 1 ? displays[0].RefreshRate || undefined : undefined };
      return null;
    }
    const source = nativeCapabilities?.sources?.find(item => item.Id === sourceId);
    if (source?.Width && source?.Height) return { width: source.Width, height: source.Height, exact: true, fps: source.RefreshRate };
    // A source without a known size (output 0, a desktop portal or a window opened later) is bounded by the largest display.
    if (!sourceId?.startsWith('camera:') && displays.length) {
      const largest = displays.reduce((a, b) => a.Width * a.Height >= b.Width * b.Height ? a : b);
      return { width: largest.Width, height: largest.Height, exact: false };
    }
    return null;
  }

  // Android does not list its display. Both sides are given in landscape, as the size limits are; it turns them when it captures.
  function captureDisplays() {
    if (!androidCapture) return nativeCapabilities?.displays || [];
    const sides = [screen.width, screen.height].map(side => Math.round(side * devicePixelRatio));
    return [{ Width: Math.max(...sides), Height: Math.min(...sides) }];
  }

  function screenEncoderAvailable() { return !!selectedEncoder(normalizePeerId(pendingScreenStart?.targetPeerId)) ||
    !screenShareConfig.codecExplicit && !!nativeCapabilities?.nativeEncoders?.some(encoder => encoder.Available); }

  function chooseNativeSource(targetPeerId = null) {
    codecPreviewTarget = targetPeerId;
    return openSourcePicker({
      initialSource: screenShareConfig.source,
      getSources: () => QP.api('/api/voice/screen-share/sources'),
      onSources: sources => { if (nativeCapabilities) nativeCapabilities.sources = sources; }
    });
  }

  // The same dialog chooses our screen and asks for a contact's. Over a full screen video it has to be part of its tile.
  async function openSourcePicker(options) {
    const modal = document.getElementById('screenNativeCaptureModal'), opener = document.activeElement;
    if (cancelNativeSourcePicker) return 'cancel';
    const panel = document.getElementById('mediaVideoPanel'), hidden = panel.classList.contains('hidden');
    const slot = document.createComment('Ajustes de vídeo');
    panel.before(slot);
    document.getElementById('screenCaptureQuality').append(panel);
    panel.classList.remove('hidden');
    panel.setAttribute('role', 'group');
    panel.removeAttribute('aria-labelledby');
    const anchor = document.createComment('Elegir pantalla');
    if (fullscreenTile) { modal.before(anchor); fullscreenTile.append(modal); }
    try {
      return await openNativeScreenSourcePicker({ ...options,
        onSelection: source => { capturePickerSource = source; renderMediaSettings(); },
        setCancel: cancel => {
          cancelNativeSourcePicker = cancel && (automatic => {
            // The old tile can disappear before the new encoder acknowledges Apply.
            if (!cancel(automatic) && anchor.isConnected) anchor.replaceWith(modal);
          });
        }
      });
    } finally {
      slot.replaceWith(panel);
      panel.classList.toggle('hidden', hidden);
      panel.setAttribute('role', 'tabpanel');
      panel.setAttribute('aria-labelledby', 'mediaVideoTab');
      if (anchor.isConnected) anchor.replaceWith(modal);
      if (remoteShare) capturePickerSource = null;
      if (opener?.isConnected) opener.focus({ preventScroll: true });
    }
  }
  // Changes what a contact is sending. Its encoder restarts, so the control that was in use has to be asked for again.
  function configureStream(peerId, switchTo = null) {
    const remote = activeScreenStreams.get(normalizePeerId(peerId))?.remoteInput;
    return openRemoteScreen(peerId, { live: true, switchTo, resumeControl: !!remote && (remote.mobile ? remote.driving : !!remote.approved) });
  }
  function closeRemoteScreen() { if (remoteShare) cancelNativeSourcePicker?.(true); }

  async function startNativeScreenShare(targetPeerId, cancelled, { usePortal = false, forControl = false } = {}) {
    nativeStartPending = true;
    try {
      const source = usePortal ? 'wayland-portal' : await chooseNativeSource(targetPeerId);
      if (cancelled()) return true;
      if (source === 'cancel') return true;
      if (!screenEncoderAvailable()) throw new Error('El códec elegido no está disponible en este equipo. Elige otro o usa Automático.');

      screenShareConfig.source = source;
      const chosen = capturePickerSource?.Id === source ? capturePickerSource : null;
      const profile = { ...screenTransmission(targetPeerId, chosen?.Width ? { width: chosen.Width, height: chosen.Height, fps: chosen.RefreshRate, exact: true } : captureBounds()),
        shareAudio: sharesSystemAudio(), allowControl: forControl || screenShareConfig.allowControl };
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

  function sharesSystemAudio() { return !!screenShareConfig.shareAudio && !!nativeCapabilities?.systemAudioExcludesCall; }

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

  document.addEventListener('DOMContentLoaded', () => {
    initVoiceDrawer();
    for (const row of document.querySelectorAll('#mediaVideoPanel [data-android]')) row.hidden = !androidCapture;
    document.getElementById('androidRemoteAccessibility')?.addEventListener('click', () =>
      QP.api('/api/voice/remote-input/accessibility', { method: 'POST' }).catch(error => QP.toast(error.message, 'error')));
    QP.dismissRemoteViewer = () => {
      if (closePeerMenu()) return true;
      if (closeCallDialog(remoteShare ? document : fullscreenTile)) return true;
      if (!fullscreenTile) return false;
      const remote = activeScreenStreams.get(fullscreenTile.dataset.streamPeerId)?.remoteInput;
      if (!remote?.back()) void exitTileFullscreen();
      return true;
    };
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
        if (closePeerMenu()) return;
        if (closeCallDialog(fullscreenTile)) return;
        if (remote?.back()) return;
        if (remote?.mobile || !remote?.pause()) exitTileFullscreen();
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

    initCallShares();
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
    document.addEventListener('pointerdown', event => {
      if (event.target.closest?.('.remote-menu-toggle')) return;
      document.querySelectorAll('.voice-person-menu[open]').forEach(menu => { if (!menu.contains(event.target)) menu.open = false; });
    }, true);
    document.addEventListener('keydown', event => {
      if (event.key !== 'Escape' || event.defaultPrevented) return;
      if (closePeerMenu()) event.preventDefault();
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
      if (document.getElementById('micSelect')?.checkVisibility()) void loadAudioDevices();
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
      document.getElementById('testSpeakerBtn').onclick = () => setDevice('test-output', speakerSelect.value);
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
        if (label) label.textContent = `${masterSlider.value} %`;
      });
    }

    // Test Mic Button
    const testBtn = document.getElementById('testMicBtn');
    if (testBtn) testBtn.addEventListener('click', toggleTestMic);

    const mediaTabs = [...document.querySelectorAll('.call-settings-tabs [role=tab]')];
    for (const [index, button] of mediaTabs.entries()) {
      button.addEventListener('click', () => selectMediaTab(mediaTabName(button)));
      button.addEventListener('keydown', event => {
        const step = { ArrowLeft: -1, ArrowUp: -1, ArrowRight: 1, ArrowDown: 1 }[event.key];
        const next = event.key === 'Home' ? mediaTabs[0] : event.key === 'End' ? mediaTabs.at(-1) : step && mediaTabs.at((index + step) % mediaTabs.length);
        if (!next) return;
        event.preventDefault(); selectMediaTab(mediaTabName(next)); next.focus();
      });
    }
    document.getElementById('refreshMediaCapabilitiesBtn')?.addEventListener('click', async event => {
      event.target.disabled = true;
      try { await checkCaptureSetup(false); }
      finally { event.target.disabled = false; }
    });

    document.getElementById('opusBitrateSelect')?.addEventListener('change', saveVoiceBitrate);
    document.getElementById('echoCancellation')?.addEventListener('change', saveEchoCancellation);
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
    const showInSettings = () => embedMediaSettings(QP.currentPage === 'settings' && !!document.getElementById('settings-media')?.checkVisibility());
    QP.on('settings_section_changed', showInSettings);
    QP.on('view_changed', showInSettings);
    setTimeout(showInSettings);
    if (screenSettingsBtn) screenSettingsBtn.addEventListener('click', () => openScreenSettingsModal('audio'));

    const closeScreenBtn = document.getElementById('closeScreenModalBtn');
    if (closeScreenBtn) closeScreenBtn.addEventListener('click', () => closeScreenSettingsModal());

    document.getElementById('openCallSounds')?.addEventListener('click', () => {
      if (settingsPageAnchor) embedMediaSettings(false);
      else closeScreenSettingsModal();
      QP.navigate('settings','/settings.html?section=notifications');
      document.getElementById('outgoingTonePreview').scrollIntoView({block:'center'});
    });
    QP.on('settings_section_changed', ({section}) => {
      if (section === 'notifications') void updateOutgoingTone();
    });
    if (document.getElementById('settings-notifications')?.checkVisibility()) void updateOutgoingTone();
    document.getElementById('outgoingToneEnabled')?.addEventListener('change', event => void updateOutgoingTone({ enabled: event.target.checked }));
    document.getElementById('outgoingTonePreview')?.addEventListener('click', () => void updateOutgoingTone({ preview: true }));

    document.getElementById('remoteScreenRequestStartBtn')?.addEventListener('click', () => {
      const request = pendingRemoteScreen;
      if (!request) return;
      pendingRemoteScreen = null;
      document.getElementById('remoteScreenRequestBanner')?.classList.add('hidden');
      void startScreenShare(request.peerId, request.forControl);
    });

    loadScreenShareSettings();
    QuicNetMedia.callChoices.onRestored('qp_screen_config', () => { loadScreenShareSettings(); renderMediaSettings(); });
    void QuicNetMedia.callChoices.restore();
    initCallSettings(applyScreenSettings);
    loadNativeCapabilities();

    // WebSocket Events
    if (window.QP && typeof QP.on === 'function') {
      QP.on('focus_voice_peer', data => {
        if (data?.peerId) startCall(data.peerId);
      });

      QP.on('screen_decoder_diagnostic', data => recordDecoderDiagnostic(data.peerId, {...data.config.diagnostic, supported:data.config.supported}, true));
      QP.on('screen_audio_error', data => {
        if (data.audioSessionId && screenAudioCapture.sessionId && data.audioSessionId !== screenAudioCapture.sessionId) return;
        stopScreenAudioCapture(); QP.toast(data.error || 'Se ha detenido el audio compartido.', 'error');
      });

      QP.on('screen_encoder_failed', async data => {
        if (androidCapture) { console.error('Captura Android detenida:', data.reason); QP.toast('La captura se ha detenido: ' + data.reason, 'error'); return; }
        if ((!nativeSharing && !nativeStartPending) || fallbackInProgress) return;
        nativeSharing = false;
        voiceState.isScreenSharing = false;
        fallbackInProgress = true;
        try { await stopScreenShare(); QP.toast('FFmpeg se ha detenido: ' + data.reason, 'error'); }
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
        QP.toast(`QuicNet ha aceptado automáticamente la solicitud de pantalla de ${data.peerName || 'tu contacto'}. Confirma la captura en Android.`));
      QP.on('screen_codec_capabilities', onScreenCodecCapabilities);
      QP.on('native_video_inventory', renderMediaSettings);
      QP.on('native_playback_changed', value => configureScreenAudioPlayback(value.bufferMs, value.peerId, value.inherit));
      QP.on('screen_reception', status => {
        if (!status?.peerId) return;
        screenReception.set(normalizePeerId(status.peerId), { status, at: performance.now() });
        renderMediaSettings();
      });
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
      if (!document.hidden && document.querySelector('#screenShareSettingsModal:not(.hidden) #mediaConnectionPanel:not(.hidden), .voice-person-menu[open], .screen-tile:not(.is-local-stream) .screen-tile-loading:not(.hidden)'))
        void refreshVoice();
    }, 2500);
    refreshVoice();
  });

  // The settings window and the source picker, whichever is on top.
  function closeCallDialog(scope) {
    const open = id => scope?.querySelector(`#${id}.modal-backdrop:not(.hidden)`);
    if (open('screenShareSettingsModal')) closeScreenSettingsModal();
    else if (open('screenNativeCaptureModal')) cancelNativeSourcePicker?.();
    else return false;
    return true;
  }

  function closePeerMenu() {
    const menu = document.querySelector('.voice-person-menu[open]');
    if (!menu) return false;
    menu.open = false;
    menu.querySelector('summary')?.focus({preventScroll:true});
    return true;
  }

  function syncRemoteVideos(calls) {
    if (!Array.isArray(calls)) return;
    const peers = new Map(calls.map(call => [normalizePeerId(call.peerId), call]));
    for (const [id, stream] of activeScreenStreams) {
      if (stream.isLocal) continue;
      const call = peers.get(id);
      if (!call || call.receiveVideo === false || call.isRemoteScreenSharing === false ||
          (call.receiveVideo === true && !call.remoteVideo)) removeScreenTile(id);
    }
    for (const [id, call] of peers) {
      if (call.receiveVideo === false || !call.remoteVideo) continue;
      if (activeScreenStreams.get(id)?.streamId !== call.remoteVideo.streamId)
        onScreenShareStarted({peerId:id, peerName:call.peerName, ...call.remoteVideo});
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
        syncRemoteVideos(state.activeCalls);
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
    syncRemoteVideos(state.activeCalls);
    for (const [type,row] of Object.entries(deviceRows)) {
      const selected = state[row.key + 'Device'];
      if (!switching.has(type) && selected && selected !== row.confirmed) {
        row.revision++;
        confirmDevice(row,selected);
      }
    }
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
  }

  function renderVoice() {
    const connected = activeCallsList().filter(call => !voiceState.logicalCalls?.some(logical => logical.peerId === call.peerId && logical.reconnecting));
    const calls = roomCallsList();
    for (const {peerId} of calls) {
      if (callOperations.get(peerId)?.state !== 'cancelling') callOperations.delete(peerId);
    }
    syncMediaSettingsVisibility(calls);
    const peers = QP.trusted(voiceStatus || QP.state?.status || {});
    const microphoneFailed = !!voiceState.captureError || (connected.length > 0 && voiceState.captureRunning === false);

    const audioStatus = document.getElementById('voiceAudioStatus');
    const audioStatusText = voiceState.captureError || voiceState.playbackError || audioDeviceFeedback ||
      (micTestPending ? 'Preparando la prueba de micrófono…' : voiceState.isTestLoopback ? 'Prueba activa. Habla para escucharte en tu dispositivo.' : '') ||
      (voiceState.captureRunning ? 'Micrófono abierto y capturando audio.' : 'El micrófono se abrirá al llamar o al iniciar una prueba.');
    if (audioStatus) audioStatus.dataset.error = String(!!(voiceState.captureError || voiceState.playbackError || audioDeviceFeedback));
    if (audioStatus && audioStatus.textContent !== audioStatusText) audioStatus.textContent = audioStatusText;
    // Badges & Top Actions
    QP.setText('voiceBadge', String(calls.length));
    const voiceBadge = document.getElementById('voiceBadge');
    if (voiceBadge) {
      if (calls.length > 0) voiceBadge.classList.remove('hidden');
      else voiceBadge.classList.add('hidden');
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
    const { camera: cameraActive, screen: screenActive } = localVideo();
    setVoiceControl('Mic', 'mic', 'Micrófono', microphoneFailed ? 'Micrófono no disponible: abre Ajustes para reintentarlo' : voiceState.isMuted ? 'Activar micrófono' : 'Silenciar micrófono', voiceState.isMuted || microphoneFailed ? 'is-muted' : '');
    setVoiceControl('Deafen', 'headphones', 'Audio', voiceState.isDeafened ? 'Activar audio de la llamada' : 'Silenciar audio de la llamada', voiceState.isDeafened ? 'is-muted' : '');
    setVoiceControl('Camera', 'camera', 'Cámara', cameraActive ? 'Desactivar cámara' : 'Activar cámara', cameraActive ? 'is-on' : '');
    const shared = sharedOut(), sharedKinds = shared.kinds.filter(kind => kind !== 'cámara');
    setVoiceControl('Share', 'share', 'Compartir', sharedKinds.length ? 'Compartir · sale: ' + sharedKinds.join(', ') : 'Compartir', sharedKinds.length ? 'is-on' : '');
    document.getElementById('voicePanelShareBtn')?.removeAttribute('aria-pressed');
    renderCallShares();
    for (const id of ['voicePanelCameraBtn', 'voicePanelShareBtn']) {
      const button = document.getElementById(id); if (button) button.disabled = !connected.length || id === 'voicePanelCameraBtn' && localVideo().busy;
      if (button && !connected.length) button.title = 'Disponible durante una llamada conectada';
    }
    const stage = document.querySelector('.voice-stage');
    stage?.classList.toggle('has-session-controls', calls.length > 0);
    positionRoomStatus();
    stage?.classList.toggle('has-outgoing-calls', callOperations.size > 0);
    const leave = document.getElementById('voiceLeaveBtn');
    if (leave) {
      const restoreFocus = leave === document.activeElement;
      leave.disabled = !calls.length;
      leave.parentElement.hidden = leave.disabled;
      if (leave.disabled && restoreFocus) document.getElementById('voiceStartCallBtn')?.focus({ preventScroll: true });
    }
    for (const id of ['voicePanelMicBtn', 'voicePanelDeafenBtn', 'voicePanelCameraBtn', 'voicePanelShareBtn']) {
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
    const dockHint = microphoneFailed ? 'El micrófono necesita atención. Abre Ajustes.' : shared.hears.length ? `${shared.hears.join(' y ')} ${shared.hears.length > 1 ? 'oyen' : 'oye'} el sonido de este equipo` :
      shared.reads.length ? `${shared.reads.join(' y ')} ${shared.reads.length > 1 ? 'reciben' : 'recibe'} lo que copias` :
      voiceState.isMuted ? 'Tu micrófono está silenciado' : '';
    QP.setText('voiceDockHint', dockHint);
    const dockHintElement = document.getElementById('voiceDockHint');
    dockHintElement?.classList.toggle('is-warning', !!microphoneFailed);
    if (dockHintElement) dockHintElement.hidden = !calls.length || !dockHint;

    const floatingCall = document.getElementById('floatingCall');
    if (floatingCall) {
      floatingCall.hidden = !calls.length || QP.currentPage === 'voice' || document.body.dataset.page === 'voice';
      if (!floatingCall.hidden) {
        updateGlobalCallControl('globalCallMicBtn', 'mic', voiceState.isMuted, voiceState.isMuted ? 'Activar micrófono' : 'Silenciar micrófono');
        updateGlobalCallControl('globalCallDeafenBtn', 'headphones', voiceState.isDeafened, voiceState.isDeafened ? 'Activar audio de la llamada' : 'Silenciar audio de la llamada');
      }
    }

    const outputTest = document.getElementById('testSpeakerBtn');
    if (outputTest) {
      outputTest.hidden = !!(calls.length || voiceState.isTestLoopback || micTestPending);
      outputTest.disabled = switching.has('output') || !document.getElementById('speakerSelect')?.options.length;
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
      testBtn.textContent = voiceState.isTestLoopback ? 'Detener' : 'Probar';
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
      if (label) label.textContent = `${pct} %`;
    }

    for (const id of talkingPeers) if (!calls.some(call => call.peerId === id)) talkingPeers.delete(id);
    renderActiveCalls(calls, peers);
    renderVoicePeers(peers, calls);
    renderMediaSettings();
    updateLocalSpeaking();
    renderFloatingCallSpeaker(calls);
    for (const entry of activeScreenStreams.values()) paintScreenAvatar(entry);
  }

  function renderActiveCalls(calls, peers) {
    const host = document.getElementById('activeCalls');
    if (!host) return;
    const ids = new Set([...calls.map(call => call.peerId), ...callOperations.keys()]);
    if (remoteShare && !ids.has(remoteShare.peerId)) closeRemoteScreen();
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
        const watch = QP.el('button', 'voice-participant-watch'); watch.type = 'button';
        watch.append(voiceIcon('screen'), QP.el('span'));
        watch.addEventListener('click', () => toggleVideoReception(peer.id));
        const meta = QP.el('span', 'voice-participant-meta');
        const flags = QP.el('div', 'voice-participant-flags');
        const menu = document.createElement('details'); menu.className = 'voice-person-menu';
        const summary = document.createElement('summary'); summary.title = 'Opciones de ' + peer.name; summary.setAttribute('aria-label', summary.title); summary.append(voiceIcon('more'));
        const panel = QP.el('div', 'voice-person-popover');
        const heading = QP.el('strong', 'voice-person-heading', peer.name), connection = QP.el('small', 'voice-person-connection'); panel.append(heading, connection);
        const sound = QP.el('div', 'voice-person-sound'), volume = QP.el('label', 'voice-person-volume'), value = QP.el('output', '', '100 %');
        const slider = document.createElement('input'); slider.type = 'range'; slider.min = '0'; slider.max = '200'; slider.step = '5'; slider.setAttribute('aria-label', 'Volumen de ' + peer.name);
        slider.addEventListener('input', () => { value.textContent = slider.value + ' %'; setPeerVolume(peer.id, Number(slider.value) / 100); });
        volume.append(voiceIcon('mic'), QP.el('span', '', 'Voz'), slider, value); sound.append(volume); panel.append(sound);
        const action = (icon, label, handler, toggle = false) => {
          const button = document.createElement('button'); button.type = 'button'; button.className = 'voice-menu-action';
          button.append(voiceIcon(icon), QP.el('span', '', label));
          if (toggle) button.setAttribute('aria-pressed', 'false');
          button.addEventListener('click', () => { if (!toggle) menu.open = false; handler?.(peer.id); }); panel.append(button); return button;
        };
        const mute = action('headphones', 'Silenciar a esta persona', togglePeerMute, true);
        const outbound = action('mic', 'Dejar de enviar mi voz', toggleOutboundMute, true);
        const screen = action('screen', 'Permitir que vea mi vídeo', togglePeerScreenShare, true);
        const shareWith = action('share', 'Compartir o pedir', openShares);
        shareWith.setAttribute('aria-haspopup', 'dialog');
        const divider = QP.el('div', 'voice-menu-divider'); panel.append(divider);
        const receive = action('screen-off', 'Dejar de ver su vídeo', toggleVideoReception);
        receive.hidden = true;
        if (androidCapture && QP.bindMicrophoneOffer) {
          const mic = action('mic', 'Enviar mi micrófono al PC');
          QP.bindMicrophoneOffer(mic, peer.id);
        }
        const devices = action('camera', 'Usar su cámara o micrófono', peerId => {
          summary.focus({preventScroll:true});
          QP.openVirtualDevices(peerId);
        });
        devices.setAttribute('aria-haspopup', 'dialog');
        devices.setAttribute('aria-controls', 'virtualDevicePicker');
        devices.dataset.peerId = peer.id;
        devices.hidden = true;
        const getStream = () => activeScreenStreams.get(normalizePeerId(peer.id));
        const details = action('info', 'Datos del vídeo', () => getStream()?.viewer?.toggleInfo());
        const streamInfo = QP.el('small', 'voice-person-connection video-info');
        streamInfo.hidden = true;
        const feature = action('focus', 'Destacar este vídeo', () => getStream()?.cardEl.querySelector('.screen-theater-btn')?.click());
        feature.hidden = true;
        const requestScreen = action('screen', 'Pedir que comparta pantalla', peerId =>
          openRemoteScreen(peerId));
        // There is nothing to control until the screen can be seen. The dialog above also offers to ask for both at once.
        const requestControl = action('pointer', 'Solicitar control remoto', () => getStream()?.remoteInput?.request());
        const playback = action('settings', 'Cómo veo su vídeo', () => { summary.focus(); openScreenSettingsModal('playback', normalizePeerId(peer.id)); });
        const configure = action('settings', 'Pantalla, resolución y códec', peerId => configureStream(peerId));
        configure.setAttribute('aria-label', 'Pantalla, resolución y códec · Cambiar lo que me envía');
        const zoom = QP.el('div', 'voice-zoom'), zoomKeys = QP.el('div', 'voice-stepper');
        const zoomKey = (text, label, apply) => {
          const button = QP.el('button', '', text); button.type = 'button'; button.setAttribute('aria-label', label);
          button.addEventListener('click', () => { const stream = getStream(); if (stream) { apply(stream); renderZoom(); } });
          zoomKeys.append(button); return button;
        };
        const zoomBy = factor => stream => {
          const box = stream.cardEl.querySelector('.screen-tile-body').getBoundingClientRect();
          const at = stream.remoteInput?.zoomPoint?.() ?? { x: box.left + box.width / 2, y: box.top + box.height / 2 };
          stream.viewer.adjust(at, at, factor);
        };
        const zoomOut = zoomKey('−', 'Alejar la imagen', zoomBy(1 / 1.25));
        const zoomReset = zoomKey('100 %', 'Ajustar imagen', stream => stream.viewer.reset());
        zoomKey('+', 'Ampliar la imagen', zoomBy(1.25));
        zoom.append(QP.el('span', '', 'Zoom de la imagen'), zoomKeys);
        const renderZoom = () => {
          const level = getStream()?.viewer?.zoom ?? 1, text = Math.round(level * 100) + ' %';
          zoomReset.textContent = text;
          zoomReset.setAttribute('aria-label', 'Ajustar imagen · ' + text);
          zoomOut.setAttribute('aria-disabled', String(level <= 1));
        };
        const videoVolume = QP.el('div', 'voice-person-volume'), videoLevel = QP.el('output', '');
        const videoLabel = QP.el('span', '', 'Pantalla');
        const showLevel = () => { const stream = getStream(); if (stream) videoLevel.textContent = stream.volSlider.value + ' %'; };
        videoVolume.addEventListener('input', showLevel, true); // The slider keeps its events to itself.
        sound.append(videoVolume);
        connection.after(streamInfo, zoom, configure, requestScreen, requestControl, playback, feature, details);
        videoVolume.hidden = zoom.hidden = requestControl.hidden = true;
        details.hidden = playback.hidden = configure.hidden = true;
        const hangupButton = action('hangup', 'Finalizar esta llamada', hangup); hangupButton.classList.add('is-danger');
        menu.append(summary, panel);
        let menuRevision = 0;
        const updateVideoActions = async () => {
          const revision = ++menuRevision;
          const stream = getStream();
          const remote = stream?.remoteInput;
          requestScreen.hidden = !!stream;
          requestControl.hidden = !remote || stream.kind === 'camera' || remote.driving;
          showControlIssue(remote?.issue);
          requestControl.querySelector('span').textContent = remote?.approved ? 'Controlar' : 'Solicitar control remoto';
          zoom.hidden = !remote?.mobile;
          renderZoom();
          // A camera sends no sound of its own.
          videoVolume.hidden = !stream || stream.kind === 'camera';
          videoVolume.replaceChildren(...(stream ? [stream.muteBtn, videoLabel, stream.volSlider, videoLevel] : []));
          showLevel();
          const paused = voiceState.activeCalls?.some(c => c.peerId === peer.id && c.receiveVideo === false);
          receive.hidden = !stream && !paused;
          receive.disabled = videoReceptionPending.has(peer.id);
          receive.querySelector('use').setAttribute('href', paused ? '#voice-icon-screen-in' : '#voice-icon-screen-off');
          receive.querySelector('span').textContent = paused ? 'Volver a recibir su vídeo' : 'Dejar de ver su vídeo';
          playback.hidden = !stream;
          details.hidden = !stream || !!remote?.mobile || stream.viewer.edgeBar.active;
          streamInfo.hidden = !remote?.mobile;
          feature.hidden = !remote?.mobile || !!fullscreenTile || activeScreenStreams.size < 2;
          if (!feature.hidden) feature.querySelector('span').textContent = stream.cardEl.closest('.theater-mode') ? 'Mostrar todos los vídeos' : 'Destacar este vídeo';
          if (!streamInfo.hidden) streamInfo.textContent = stream.codecBadge.textContent;
          configure.hidden = stream?.kind !== 'screen' || !remote;
          showManageIssue(remote?.manageIssue);
          if (!menu.open) return;
          positionPeerMenu(menu);
          if (stream?.kind !== 'screen') return;
          const { manageIssue, controlIssue, screens } = await remoteScreenState(peer.id);
          remote?.setIssue(controlIssue, manageIssue, screens);
          if (menu.open && menu.isConnected && revision === menuRevision && activeScreenStreams.get(normalizePeerId(peer.id)) === stream) {
            showManageIssue(manageIssue); showControlIssue(controlIssue);
            positionPeerMenu(menu);
          }
        };
        // Grey but still pressable, so that it can say why.
        const explain = (button, issue) => { button.setAttribute('aria-disabled', String(!!issue)); button.title = issue || ''; };
        const showControlIssue = issue => explain(requestControl, issue);
        // Typing the code is part of opening it, so a closed access is not an obstacle.
        const showManageIssue = issue => explain(configure, QP.adminGuard.locked(peer.id) ? '' : issue);
        menu.addEventListener('toggle', () => {
          if (!menu.open) return;
          QP.updateVirtualDeviceAction?.(devices);
          document.querySelectorAll('.voice-person-menu[open]').forEach(other => { if (other !== menu) other.open = false; });
          void updateVideoActions();
        });
        const callActions = QP.el('div', 'voice-outgoing-actions');
        const retry = QP.el('button', 'btn primary', 'Volver a llamar'); retry.type = 'button';
        const cancel = QP.el('button', 'btn', 'Cancelar llamada'); cancel.type = 'button';
        retry.addEventListener('click', () => { startCall(id); cancel.focus({preventScroll:true}); });
        cancel.addEventListener('click', () => void hangup(id, { restoreFocus: true }));
        callActions.append(retry, cancel);
        card.append(menu, avatar, name, status, watch, flags, meta, callActions); host.append(card);
        entry = { card, menu, updateVideoActions, avatar, name, status, watch, meta, flags, heading, connection, summary, mute, outbound, screen, slider, value, callActions, retry, cancel }; participantCards.set(peer.id, entry);
      }
      entry.name.textContent = peer.name; entry.heading.textContent = peer.name;
      QP.paintAvatar?.(entry.avatar, peer, voiceStatus, 'voice-call');
      const focusWasInActions = entry.callActions.contains(document.activeElement);
      entry.menu.hidden = entry.flags.hidden = entry.meta.hidden = !!operation;
      const current = voiceState.activeCalls?.find(item => item.peerId === peer.id);
      const unwatched = !operation && current?.receiveVideo === false ? current.unwatchedVideo : null;
      entry.card.classList.toggle('is-unwatched', !!unwatched);
      entry.watch.hidden = !unwatched;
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
      const network = current?.network;
      const connectionText = network ? connectionSummary(network) : Number.isFinite(peer.ping) ? `${Math.round(peer.ping)} ms` : '';
      if (entry.connection.textContent !== connectionText) entry.connection.textContent = connectionText;
      // The card only speaks about the connection when it can explain a problem.
      const trouble = connectionState(network)[0];
      entry.meta.dataset.state = trouble;
      entry.meta.textContent = ['error', 'pending'].includes(trouble) ? connectionText : '';
      entry.slider.setAttribute('aria-label', 'Volumen de ' + peer.name);
      const speaking = !call?.reconnecting && talkingPeers.has(peer.id);
      entry.avatar.classList.toggle('talking', speaking);
      entry.card.classList.toggle('is-speaking', speaking);
      const label = call?.reconnecting ? 'Reconectando…' : speaking ? 'Hablando' :
        unwatched ? unwatched === 'camera' ? 'Tiene la cámara encendida' : 'Está compartiendo pantalla' : 'En llamada';
      entry.watch.querySelector('span').textContent = unwatched === 'camera' ? 'Ver su cámara' : 'Ver su pantalla';
      if (entry.status.textContent !== label) entry.status.textContent = label;
      entry.mute.querySelector('span').textContent = (localPeerMutes.get(peer.id) ? 'Volver a oír a ' : 'Silenciar a ') + peer.name;
      entry.outbound.querySelector('span').textContent = (localOutboundMutes.get(peer.id) ? 'Enviar mi voz a ' : 'Dejar de enviar mi voz a ') + peer.name;
      entry.mute.setAttribute('aria-pressed', String(!!localPeerMutes.get(peer.id)));
      entry.outbound.setAttribute('aria-pressed', String(!!localOutboundMutes.get(peer.id)));
      entry.screen.hidden = !(nativeSharing || screenStream || voiceState.isScreenSharing) && localScreenAllowed.get(peer.id) !== false;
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
      entry.value.textContent = entry.slider.value + ' %';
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
        const capsule = QP.identity.createCapsule(peer, {snapshot: voiceStatus, slot: 'voice-peer'});
        const text = QP.el('span', 'voice-contact-text');
        text.append(capsule.querySelector('.ci-name'), QP.el('span', 'voice-contact-status'));
        capsule.querySelector('.ci-body').append(text);
        copy.append(capsule);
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

  // The page shows what really applies: a change the program rejects goes back to its previous value.
  async function setMasterVolume(val) {
    const previous = voiceState.masterVolume;
    voiceState.masterVolume = val;
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ masterVolume: val })
      });
    } catch (e) {
      if (voiceState.masterVolume === val) { voiceState.masterVolume = previous; renderVoice(); }
      QP.toast('No se pudo cambiar el volumen: ' + e.message, 'error');
    }
  }

  async function setPeerVolume(peerId, volume) {
    const previous = localPeerVolumes.get(peerId);
    localPeerVolumes.set(peerId, volume);
    try {
      await QP.api('/api/voice/volume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, volume })
      });
    } catch (e) {
      if (localPeerVolumes.get(peerId) === volume) {
        if (previous === undefined) localPeerVolumes.delete(peerId); else localPeerVolumes.set(peerId, previous);
        renderVoice();
      }
      QP.toast('No se pudo cambiar el volumen: ' + e.message, 'error');
    }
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
      localPeerMutes.set(peerId, current);
      renderVoice();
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
      localOutboundMutes.set(peerId, current);
      renderVoice();
      QP.toast((next ? 'Tu micrófono sigue activo para ' : 'Tu micrófono sigue silenciado para ') + resolvePeerName(peerId) + '. ' + e.message, 'error');
    }
  }

  async function toggleVideoReception(peerId) {
    if (videoReceptionPending.has(peerId)) return;
    const enabled = voiceState.activeCalls?.find(c => c.peerId === peerId)?.receiveVideo === false;
    videoReceptionPending.add(peerId);
    try {
      const result = await QP.api('/api/voice/screen-share/receive', {
        method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({peerId, enabled})
      });
      if (!enabled) {
        removeScreenTile(peerId);
        if (result.remoteSupported === false)
          QP.toast('Vídeo cerrado. El emisor necesita actualizar QuicNet para dejar de enviar datos.', 'warning');
      }
      await refreshVoice();
    } catch (error) {
      QP.toast('No se pudo cambiar la recepción de vídeo: ' + error.message, 'error');
    } finally {
      videoReceptionPending.delete(peerId);
      void participantCards.get(peerId)?.updateVideoActions();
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
      QP.toast('Pantalla solicitada. Android puede pedir que se confirme la captura en el dispositivo de origen.');
      const reply = await QP.api('/api/voice/screen-share/request', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId })
      });
      if (!reply.Success && reply.Code !== 'ConsentRequired') throw new Error(reply.Error || reply.Code);
      if (reply.Code === 'Requested') QP.toast('Solicitud enviada al cliente anterior; espera su respuesta.');
      else if (reply.Success) QP.toast('La otra persona ya comparte su pantalla.', 'success');
      else QP.toast(reply.Error);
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
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled }), signal:AbortSignal.timeout(8000), keepalive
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

  async function saveEchoCancellation(event) {
    const echoCancellation = event.target.checked;
    try {
      const result = await QP.api('/api/voice/codec-settings', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ echoCancellation })
      });
      voiceState.echoCancellation = result.echoCancellation;
    } catch (error) { QP.toast('No se pudo cambiar el eco y el ruido: ' + error.message, 'error'); }
    syncOpusPreference();
  }

  function syncOpusPreference() {
    const echo = document.getElementById('echoCancellation');
    if (echo) echo.checked = voiceState.echoCancellation !== false;
    const select = document.getElementById('opusBitrateSelect');
    const requestedBitrate = voiceState.requestedOpusBitrate ?? voiceState.opusBitrate;
    if (select && requestedBitrate) {
      if (select.options && ![...select.options].some(o => o.value === String(requestedBitrate))) {
        select.append(new Option((requestedBitrate / 1000) + ' kb/s', String(requestedBitrate)));
      }
      select.value = String(requestedBitrate);
    }
  }

  async function saveVoiceBitrate(event) {
    try {
      const bitrate = Number(event.target.value);
      const result = await QP.api('/api/voice/codec-settings', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ bitrate })
      });
      voiceState.opusBitrate = result.bitrate;
      voiceState.requestedOpusBitrate = result.requestedBitrate ?? bitrate;
      renderMediaSettings();
    } catch (error) { QP.toast('No se pudo guardar la calidad de voz: ' + error.message, 'error'); }
    syncOpusPreference();
  }

  // --- Screen Sharing Settings Modal & Persistence ---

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
    renderMediaSettings();
    void refreshMediaEvidence();
  }

  async function refreshScreenCodecCapabilities(force=false){
  if(screenCodecCapabilityPromise)return screenCodecCapabilityPromise;
  screenCodecCapabilityPromise=(async()=>{
    const [capture,receive]=await Promise.all([loadNativeCapabilities(force),QuicNetNativeVideo.refresh(force)]);
    localScreenEncoderCodecMask=0;
    for(const item of capture.nativeEncoders||[])if(item.Available)localScreenEncoderCodecMask|=codecMaskBit(getCodecId(item.Codec));

    localScreenDecoderCodecMask=receive.local.decoderMask||0;
    renderCaptureSetup();renderMediaSettings();
    await QP.api('/api/voice/screen-share/capabilities',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({encoderCodecMask:localScreenEncoderCodecMask})});
    return {encoderMask:localScreenEncoderCodecMask,decoderMask:localScreenDecoderCodecMask};
  })();try{return await screenCodecCapabilityPromise;}finally{screenCodecCapabilityPromise=null;}
}

  function loadScreenShareSettings() {
    try {
      const saved = QuicNetMedia.callChoices.read('qp_screen_config');
      if (!saved || typeof saved !== 'object') return;
      if (!(saved.version >= 2)) {
        // Until version 2, every manual choice was stored as sharpness or motion, and VBR meant constant quality.
        const manual = saved.content !== 'auto';
        Object.assign(saved, { content: manual ? 'custom' : 'auto', bitrateExplicit: manual,
          codecExplicit: saved.codecExplicit ?? manual, rateControl: saved.rateControl === 'vbr' ? 'crf' : 'vbr' });
        localStorage.removeItem('qp_screen_codec_tuning');
      }
      if (!(saved.version >= 3)) {
        // Until version 3 the defaults were fixed numbers. They now follow the recommendation; any other value was chosen.
        for (const [key, fixed] of Object.entries({ preset: 'balanced', quality: 23, keyFrameIntervalMs: 1000, bufferMs: 50 }))
          if (saved[key] === fixed) saved[key] = null;
        saved.version = 3;
      }
      for (const key of Object.keys(screenShareConfig)) if (saved[key] != null) screenShareConfig[key] = saved[key];
      if (!screenCodecDefinitions.some(definition => definition.name === screenShareConfig.codec)) screenShareConfig.codec = 'h264';
    } catch { }
  }

  function mediaTabName(button) { return button.id.slice(5, -3).toLowerCase(); }

  function selectMediaTab(tab) {
    if (tab !== 'audio') stopOwnedMicTest();
    for (const button of document.querySelectorAll('.call-settings-tabs [role=tab]')) {
      const active = mediaTabName(button) === tab;
      button.setAttribute('aria-selected', String(active)); button.tabIndex = active ? 0 : -1;
      document.getElementById(button.getAttribute('aria-controls')).classList.toggle('hidden', !active);
    }
    document.querySelector('.call-settings > .modal-body').scrollTop = 0;
    if (tab === 'audio') void loadAudioDevices();
    if (tab === 'video' && !pendingScreenStart) void refreshMediaEvidence();
    if (tab === 'connection') { void refreshVoice(); void loadCallPreferences(); }
    if (settingsPageAnchor) QP.embedVirtualDevices?.(tab === 'virtual' ? document.getElementById('virtualDeviceHost') : null);
  }

  // Settings > Voz y vídeo shows this same window as part of the page, so there is one set of controls.
  let settingsPageAnchor = null, settingsPageTab = 'audio';
  function embedMediaSettings(embed) {
    const modal = document.getElementById('screenShareSettingsModal'), host = document.getElementById('mediaSettingsHost');
    if (!modal || !host || embed === !!settingsPageAnchor) return;
    const virtualTab = document.getElementById('mediaVirtualTab');
    if (embed) {
      if (!modal.classList.contains('hidden')) return;
      settingsPageAnchor = document.createComment('Ajustes de la llamada');
      modal.replaceWith(settingsPageAnchor);
      modal.classList.replace('modal-backdrop', 'call-settings-page');
      modal.removeAttribute('role'); modal.removeAttribute('aria-modal');
      virtualTab.hidden = window.__qp_capabilities?.capabilities?.virtualDevices?.available !== true;
      host.append(modal);
      openScreenSettingsModal(settingsPageTab);
      return;
    }
    settingsPageTab = mediaTabName(modal.querySelector('.call-settings-tabs [aria-selected=true]'));
    QP.embedVirtualDevices?.(null);
    const anchor = settingsPageAnchor;
    settingsPageAnchor = null;
    stopOwnedMicTest();
    modal.classList.add('hidden');
    modal.classList.replace('call-settings-page', 'modal-backdrop');
    modal.setAttribute('role', 'dialog'); modal.setAttribute('aria-modal', 'true');
    virtualTab.hidden = true;
    anchor.replaceWith(modal);
  }

  let playbackSettingsOpener = null;
  // tab: audio, video, playback or connection. A participant limits the playback settings to that stream.
  function openScreenSettingsModal(tab = 'video', participant = '') {
    const target = activeScreenStreams.has(participant) ? participant : '';
    QP.selectPlaybackTarget?.(target, target ? resolvePeerName(target) : '');
    const modal = document.getElementById('screenShareSettingsModal');
    if (!modal) return;
    // Capture help and the source picker need the window on top, even from Settings.
    if (pendingScreenStart) embedMediaSettings(false);
    playbackSettingsOpener = settingsPageAnchor ? null : document.activeElement;
    syncOpusPreference();
    setVoiceDrawer(false);
    modal.toggleAttribute('data-capture-recovery', !!pendingScreenStart);
    modal.toggleAttribute('data-remote', !!remoteShare);
    QP.setText('mediaSettingsTitle', remoteShare ? `Pantalla de ${remoteShare.name}` : pendingScreenStart ? 'Compartir pantalla' : QP.currentPage === 'settings' ? 'Voz y vídeo' : 'Ajustes de la llamada');
    document.getElementById('closeScreenModalBtn')?.setAttribute('aria-label', pendingScreenStart ? 'Cerrar ayuda de captura' : 'Cerrar ajustes');
    if (fullscreenTile && !fullscreenTile.contains(modal)) {
      localSettingsAnchor = document.createComment('Ajustes de la llamada');
      modal.before(localSettingsAnchor);
      fullscreenTile.append(modal);
    }
    modal.classList.remove('hidden');
    selectMediaTab(tab);
    // Refresh inventory on every opening; GPU probes remain cached on the server.
    if (!pendingScreenStart) void refreshScreenCodecCapabilities().catch(error => QP.setText('mediaDetectionStatus', error.message));
    if (localSettingsAnchor) document.getElementById('closeScreenModalBtn')?.focus({ preventScroll: true });
    renderVoice();
    renderCaptureSetup();
    if (pendingScreenStart) requestAnimationFrame(() => document.getElementById('captureSetupTitle')?.focus());
  }

  function closeScreenSettingsModal() {
    stopOwnedMicTest();
    if (document.body.dataset.page === 'voice') setVoiceDrawer(false);
    const modal = document.getElementById('screenShareSettingsModal');
    modal?.classList.add('hidden');
    modal?.removeAttribute('data-capture-recovery');
    modal?.removeAttribute('data-remote');
    pendingScreenStart = null;
    captureSetupMessage = '';
    if (localSettingsAnchor) {
      localSettingsAnchor.replaceWith(modal);
      localSettingsAnchor = null;
    }
    if (playbackSettingsOpener?.isConnected) playbackSettingsOpener.focus({ preventScroll: true });
    playbackSettingsOpener = null;
    if (QP.currentPage === 'settings' && document.getElementById('settings-media')?.checkVisibility()) embedMediaSettings(true);
  }

  // Restarts what is being shared with the saved settings. The backend restores the previous profile if it fails.
  async function applyScreenSettings() {
    if (videoSettingsPending || videoStopPending || videoStartPending) return [false, 'Espera a que termine el cambio anterior.'];
    videoSettingsPending = true;
    renderVoice();
    const previous = voiceState.nativeEncoder;
    try {
      if (!nativeSharing || !previous) throw new Error('Ya no estás compartiendo.');
      const active = voiceState.nativeSettings;
      const source = active?.Source ?? active?.source ?? screenShareConfig.source;
      if (!source) throw new Error('La pantalla que compartías ya no está disponible.');
      const camera = source.startsWith('camera:');
      const config = camera ? cameraTransmission(captureBounds(source)) : screenTransmission(activeScreenTargetPeerId, captureBounds(source));
      const result = await QP.api('/api/voice/screen-share/' + (androidCapture ? 'platform-start' : 'native-start'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...config, source, targetPeerId: activeScreenTargetPeerId, shareAudio: !camera && sharesSystemAudio(), allowControl: screenShareConfig.allowControl,
          expectedGeneration: previous.Generation ?? previous.generation,
          ...(androidCapture ? { encoder: 'auto', encoderPreset: null, shareAudio: !!(active?.ShareAudio ?? active?.shareAudio) } : {}) })
      });
      const profile = result.profile;
      voiceState.nativeEncoder = profile;
      createOrUpdateScreenTile('local', 'Tú · ' + (camera ? 'Cámara' : 'Pantalla'), profile.Width ?? profile.width, profile.Height ?? profile.height,
        profile.CodecId ?? profile.codecId, profile.Fps ?? profile.fps, true, camera ? 'camera' : 'screen');
      await refreshVoice();
      return [true, 'Aplicado · ' + formatOutput(profile)];
    } catch (error) {
      await refreshVoice();
      const current = formatOutput(voiceState.isNativeScreenSharing ? voiceState.nativeEncoder : null);
      return [false, `${error.message} ${current ? 'Sigues compartiendo a ' + current + '.' : 'Se ha dejado de compartir.'}`];
    } finally {
      videoSettingsPending = false;
      renderVoice();
      void refreshMediaEvidence();
    }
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
    closeRemoteScreen();
    videoStartPending = true;
    const operation = ++videoOperation;
    const cancelled = () => operation !== videoOperation || !activeCallsList().length;
    try {
      localVideoKind = 'screen';
      renderVoice();
      const inventory = await loadNativeCapabilities();
      if (cancelled()) return;
      if (captureIssue(inventory)) { showSetup(); return; }
      void refreshMediaEvidence();
      if (!androidCapture) {
        const portal = inventory.ffmpeg?.captureBackend === 'wayland';
        if (portal && forControl && !inventory.waylandControl) { QP.toast('Este escritorio Wayland permite compartir la pantalla, pero no controlarla.', 'warning'); return; }
        await startNativeScreenShare(targetPeerId, cancelled, { usePortal: portal, forControl });
        return;
      }
      const shareAudio = await askAndroidScreenAudio();
      if (shareAudio === null || cancelled()) return;
      const profile = screenTransmission(targetPeerId, captureBounds());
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
  try{localVideoKind='camera';const settings={...cameraTransmission(),source,targetPeerId:null};if(androidCapture)Object.assign(settings,{encoder:'auto',encoderPreset:null});
    const result=await QP.api('/api/voice/screen-share/'+(androidCapture?'platform-start':'native-start'),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(settings)});
    if(operation!==videoOperation||!activeCallsList().length){await stopScreenShare();return;}
    const value=result.profile;nativeSharing=true;voiceState.isScreenSharing=true;voiceState.nativeEncoder=value;cameraDeviceId=source;
    createOrUpdateScreenTile('local','Tú · Cámara',value.Width||value.width,value.Height||value.height,value.CodecId||value.codecId,value.Fps||value.fps,true);
    await refreshCameraChoices('voiceCameraSelect',source);
  }catch(error){QP.toast('No se pudo activar la cámara: '+error.message,'error');}finally{videoStartPending=false;cameraSwitchPending=false;renderVoice();}
}

  // Browser timers require their Window receiver; calling a detached timer as
  // timing.schedule(...) raises "Illegal invocation" in Chromium/WebView2.

  function stopCanvasFrameExtraction(){screenCaptureActive=false;screenTransmissionReady=false;return Promise.resolve();}

  function stopScreenShare() {
    ++videoOperation;
    if (!remoteShare) cancelNativeSourcePicker?.();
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
    const wasCamera = localVideoKind === 'camera', previousKind = localVideoKind;
    const wasNative = nativeSharing, previousTarget = activeScreenTargetPeerId;
    localVideoKind = 'screen';
    nativeSharing = false;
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
    } catch (e) {
      // The capture may still be running outside this page: never say that it has stopped.
      if (wasNative) {
        nativeSharing = true; voiceState.isScreenSharing = true;
        localVideoKind = previousKind; activeScreenTargetPeerId = previousTarget;
      } else voiceState.isScreenSharing = false;
      renderVoice();
      if (wasSharing) QP.toast((wasCamera ? 'No se pudo apagar la cámara' : 'No se pudo dejar de compartir la pantalla') +
        (wasNative ? ' y es posible que se siga viendo. Vuelve a intentarlo o cuelga. ' : '. ') + e.message, 'error');
      try { await refreshVoice(); } catch { }
      return;
    }

    voiceState.isScreenSharing = false;
    activeScreenTargetPeerId = null;
    renderVoice();

    removeScreenTile('local');
    if (wasSharing && !cameraSwitchPending) QP.toast(wasCamera ? 'Cámara desactivada' : 'Has dejado de compartir la pantalla');
  }

  // --- Dynamic Multi-User Stream Grid Manager ---

  // --- WebSocket Stream Chunk Delivery ---

  function onWsBinaryReceived(arrayBuffer){if(!arrayBuffer||arrayBuffer.byteLength<17)return;const view=new Uint8Array(arrayBuffer);if(view[0]===4)playScreenAudioChunk(parseGuidFromBytes(view,1),view.subarray(17));}

  function onScreenShareStarted(data) {
    if (!data) return;
    voiceStateRevision++;
    const isLocal = data.peerId === 'local' || data.peerId === 'me';
    const normId = normalizePeerId(data.peerId);
    let peerName = data.peerName;
    if (isLocal && data.kind === 'camera') localVideoKind = 'camera';
    if (!peerName || peerName === 'Contacto' || peerName === 'Peer') {
      peerName = resolvePeerName(normId);
    }
    const previous = activeScreenStreams.get(normId);
    if (previous && !isLocal) {
      if (previous.streamId !== data.streamId) removeScreenTile(normId);
      else resetScreenAudioPlayback(previous);
    }
    const stream = createOrUpdateScreenTile(normId, (isLocal ? 'Tú' : peerName) + (data.kind === 'camera' ? ' · Cámara' : ' · Pantalla'), data.width || 1280, data.height || 720, data.codecId ?? 1, data.fps || 30, isLocal, data.kind);
    if (stream) stream.streamId = data.streamId;
    if (stream?.remoteInput && data.kind !== 'camera') {
      const remote = stream.remoteInput;
      remote.check = async () => { const state = await remoteScreenState(data.peerId); remote.setIssue(state.controlIssue, state.manageIssue, state.screens); };
      remote.configure = id => configureStream(data.peerId, id);
      remote.installScreen = () => installVirtualScreen(data.peerId);
      remote.deviceScreen = deviceScreen;
      void stream.remoteInput.check();
    }
    void participantCards.get(data.peerId)?.updateVideoActions();
  }

  function onScreenShareDetenido(data) {
    if (!data) return;
    voiceStateRevision++;
    const normId = normalizePeerId(data.peerId);
    if (normId === 'local' || normId === 'me') {
      // This stop was already applied locally. Its delayed server acknowledgement
      // must not stop a new capture that has since taken over the camera.
      if (data.requestId && localVideoStopRequests.has(data.requestId)) return;
      clearDecoderWarnings(true);
      ++videoOperation;
      if (!remoteShare) cancelNativeSourcePicker?.();
      localVideoKind = 'screen';
      nativeSharing = false;
      voiceState.isScreenSharing = false;
      stopCanvasFrameExtraction();
      stopScreenAudioCapture();
      screenStream?.getTracks().forEach(track => track.stop());
      screenStream = null;
      renderVoice();
    }
    if (!activeScreenStreams.has(normId)) return;
    if (remoteShare?.live && normalizePeerId(remoteShare.peerId) === normId) closeRemoteScreen();
    clearDecoderWarnings(false, normId);
    const peerName = resolvePeerName(normId);
    removeScreenTile(normId);
    void participantCards.get(data.peerId)?.updateVideoActions();
    QP.toast(`${peerName || 'Un participante'} ha dejado de compartir pantalla`);
  }
})();
