// Tiles of the received and local streams: layout, zoom gestures and full screen.
// roomState fields: tileFullscreenMode (written), fullscreenTile (written), localSpeaking, voiceStatus,
// screenStream, localSettingsAnchor.
(globalThis.QuicNetMedia ??= {}).createScreenViewer = function({
  roomState, stopOwnedMicTest, revealMediaLabels, roomCallsList, participantCards, activeScreenStreams,
  normalizePeerId, talkingPeers, callOperations, resolvePeerName, voiceIcon, openScreenSettingsModal,
  stopScreenShare, resetScreenAudioPlayback, updateScreenAudioGain, updateDecoderWarningForStream,
  closeScreenSettingsModal, closeRemoteScreen
}) {
  const { getCodecNameFromId } = QuicNetMedia.callCodecs;

  let tileFullscreenRevision = 0;
  let tilePreviousInfo = false;

  function setDesktopVideoFullscreen(enabled) {
    if (typeof window.external?.sendMessage !== 'function') return false;
    window.external.sendMessage('quicnet:video-fullscreen:' + (enabled ? 'on' : 'off'));
    return true;
  }
  globalThis.addEventListener?.('pagehide', () => {
    if (roomState.tileFullscreenMode === 'desktop') setDesktopVideoFullscreen(false);
    stopOwnedMicTest(true);
  });

  // Full screen with a mouse: moving over the picture shows nothing; the bar comes down from the top edge.
  function createEdgeBar(entry, body) {
    const { cardEl: tile, headerEl: bar } = entry;
    const fine = matchMedia('(hover:hover) and (pointer:fine)');
    let timer, next = null, dueAt = 0, active = false;
    const cancel = () => { clearTimeout(timer); next = null; };
    const shown = () => tile.classList.contains('show-edge-bar');
    function show(visible) {
      cancel();
      // Clicking a button leaves the focus in the bar, which would keep it open.
      if (!visible && bar.contains(document.activeElement)) body.focus({ preventScroll: true });
      tile.classList.toggle('show-edge-bar', visible);
    }
    function plan(visible, delay) {
      const due = performance.now() + delay;
      // Reaching the edge shortens a wait to show that had already started; leaving never cuts the one to hide.
      if (next === visible && (!visible || due >= dueAt)) return;
      cancel();
      next = visible; dueAt = due;
      timer = setTimeout(() => {
        next = null;
        if (!visible && (bar.matches(':hover') || bar.querySelector('details[open]') ||
            document.activeElement?.matches('input,select') && bar.contains(document.activeElement))) return;
        show(visible);
      }, delay);
    }
    tile.addEventListener('pointermove', event => {
      if (!active || event.pointerType !== 'mouse') return;
      const near = event.clientY <= 12 || shown() && bar.contains(event.target);
      if (near === shown()) cancel();
      else if (!near) plan(false, 700);
      // The wait ignores a pointer on its way to a screen above; a pressed button is a drag.
      // While controlling, the top of the picture belongs to the other computer: short of the edge, it takes staying there.
      else if (!event.buttons) plan(true, entry.remoteInput?.driving && event.clientY > 2 ? 600 : 120);
    });
    tile.addEventListener('pointerleave', event => {
      if (!active || event.pointerType !== 'mouse') return;
      if (shown()) plan(false, 700); else cancel();
    });
    bar.addEventListener('toggle', event => { if (active && !event.target.open && !bar.querySelector(':focus-visible')) plan(false, 700); }, true);
    return {
      get active() { return active; },
      show,
      // Long enough to read it, and to learn where it is.
      announce() { if (active) { show(true); plan(false, 2500); } },
      start() {
        active = fine.matches && !entry.remoteInput?.mobile;
        tile.classList.toggle('has-edge-bar', active);
        this.announce();
      },
      stop() { cancel(); active = false; tile.classList.remove('has-edge-bar', 'show-edge-bar'); }
    };
  }

  function initScreenViewer(entry, body, infoButton, resetButton) {
    const edgeBar = createEdgeBar(entry, body);
    const pointers = new Map();
    let tap;
    let zoom = 1, x = 0, y = 0;
    const canUseViewerGestures = () => !entry.remoteInput?.driving;
    const headerIsVisible = () => getComputedStyle(entry.headerEl).visibility === 'visible';
    const toggleHeader = visible => {
      if (edgeBar.active) edgeBar.show(!visible);
      else if (visible) {
        entry.cardEl.classList.add('has-hidden-stream-header');
        for (const details of entry.headerEl.querySelectorAll('details[open]')) details.open = false;
      } else revealMediaLabels();
    };
    const setInfo = visible => {
      entry.cardEl.classList.toggle('show-stream-info', visible);
      infoButton.setAttribute('aria-expanded', String(visible));
    };
    const toggleInfo = () => setInfo(!entry.cardEl.classList.contains('show-stream-info'));
    setInfo(false);
    infoButton.addEventListener('click', toggleInfo);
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
      tap = pointers.size || entry.cardEl !== roomState.fullscreenTile || edgeBar.active && event.pointerType === 'mouse' ? null :
        { id: event.pointerId, x: event.clientX, y: event.clientY, visible: headerIsVisible() };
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
        else if (event.pointerType === 'touch' && entry.cardEl !== roomState.fullscreenTile)
          body.closest('.voice-room-media')?.scrollBy(0, previous.y - current.y);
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
        if (entry.cardEl !== roomState.fullscreenTile) return;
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
    return { edgeBar, reset, setInfo, toggleInfo, frameRect, adjust: (from, to, factor) => adjust(body.getBoundingClientRect(), from, to, factor), get zoom() { return zoom; } };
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
      stream?.remoteInput?.bindMenu(participant.menu);
      stream?.cardEl.classList.toggle('is-speaking', talkingPeers.has(id));
    }
    const self = document.querySelector('.voice-self-tile');
    if (self) {
      const local = [...activeScreenStreams.values()].find(entry => entry.isLocal);
      self.classList.toggle('hidden', !!local);
      const parent = activeScreenStreams.size && !local ? grid : host;
      if (parent && self.parentElement !== parent) parent.append(self);
      local?.cardEl.classList.toggle('is-speaking', roomState.localSpeaking);
    }
    host?.classList.toggle('hidden', !!activeScreenStreams.size || (!inCall && !callOperations.size));
    if (pending) pending.hidden = pending.childElementCount === 0;
    const count = grid.querySelectorAll(':scope > :not(.hidden)').length;
    document.querySelector('.voice-stage')?.classList.toggle('has-video', count > 0);
    // With a single video there is nothing to put aside.
    const alone = activeScreenStreams.size < 2;
    for (const stream of activeScreenStreams.values()) {
      stream.theaterBtn.hidden = alone;
      if (alone) stream.cardEl.classList.remove('theater-focused');
    }
    if (alone) grid.classList.remove('theater-mode');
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
    const snapshot = roomState.voiceStatus || QP.state?.status;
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
      transmissionBtn.title = isLocal ? 'Ajustes de lo que envío' : 'Ajustes de lo que recibo';
      transmissionBtn.setAttribute('aria-label', transmissionBtn.title);
      transmissionBtn.setAttribute('aria-haspopup', 'dialog');
      transmissionBtn.append(voiceIcon('settings'));
      transmissionBtn.addEventListener('click', () => openScreenSettingsModal(isLocal ? 'video' : 'playback', isLocal ? '' : normId));
      actions.append(transmissionBtn);

      // The sound of the video is set in the menu of whoever sends it, next to their voice.
      let muteBtn = null, volSlider = null;
      if (!isLocal) {
        muteBtn = QP.el('button', 'screen-mute-btn');
        muteBtn.type = 'button';
        muteBtn.append(voiceIcon('volume'));
        muteBtn.title = 'Silenciar audio del vídeo'; muteBtn.setAttribute('aria-label', muteBtn.title);
        volSlider = document.createElement('input');
        volSlider.type = 'range';
        volSlider.min = '0'; volSlider.max = '100'; volSlider.value = '100';
        volSlider.setAttribute('aria-label', 'Volumen del vídeo');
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

      actions.append(theaterBtn, fullscreenBtn);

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
        muteBtn,
        theaterBtn
      };
      entry.viewer = initScreenViewer(entry, body, infoButton, resetButton);
      entry.remoteInput = globalThis.QuicNetRemoteInput?.attach(entry, body, actions, () => toggleTileFullscreen(card), () => {
        const box = body.getBoundingClientRect();
        return QuicNetNativeVideo.frameGeometry(entry, box);
      }, voiceIcon);
      QuicNetNativeVideo.attach(entry, body);

      if (muteBtn && volSlider) {
        const updateVolumeIcons = () => {
          muteBtn.replaceChildren(voiceIcon('volume', entry.audioMuted || entry.audioVolume === 0));
        };
        muteBtn.addEventListener('click', (e) => {
          e.stopPropagation();
          entry.audioMuted = !entry.audioMuted;
          resetScreenAudioPlayback(entry);
          updateVolumeIcons();
          muteBtn.title = entry.audioMuted ? 'Reactivar audio del vídeo' : 'Silenciar audio del vídeo';
          muteBtn.setAttribute('aria-label', muteBtn.title);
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
      if (isLocal && roomState.screenStream && entry.videoEl && !entry.videoEl.srcObject) {
        entry.videoEl.srcObject = roomState.screenStream;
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
    if (!peerId) return;
    const normId = normalizePeerId(peerId);
    const entry = activeScreenStreams.get(normId);
    if (!entry) return;

    QP.forgetPlaybackTarget?.(normId);
    QuicNetNativeVideo.detach(normId);
    for (const menu of entry.cardEl.querySelectorAll('details[open]')) menu.open = false;
    entry.remoteInput?.destroy();
    for (const participant of participantCards.values()) {
      if (entry.cardEl.contains(participant.menu)) participant.card.append(participant.menu);
    }
    if (entry.cardEl === roomState.fullscreenTile) exitTileFullscreen();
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
    const tile = roomState.fullscreenTile;
    if (roomState.tileFullscreenMode === 'desktop') setDesktopVideoFullscreen(false);
    if (roomState.localSettingsAnchor) closeScreenSettingsModal();
    roomState.fullscreenTile = null; roomState.tileFullscreenMode = '';
    if (!tile) return;
    closeRemoteScreen();
    const toastHost = tile.querySelector('.toast-host');
    if (toastHost) document.body.append(toastHost);
    tile.classList.remove('is-tile-fullscreen', 'has-hidden-stream-header');
    const body = tile.querySelector('.screen-tile-body');
    body.tabIndex = -1;
    body.removeAttribute('aria-description');
    const entry = activeScreenStreams.get(tile.dataset.streamPeerId);
    entry?.remoteInput?.pause();
    entry?.viewer?.edgeBar.stop();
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
    const nativeTile = roomState.fullscreenTile && currentFullscreenElement() === roomState.fullscreenTile;
    clearTileFullscreen();
    if (nativeTile) {
      try {
        if (document.exitFullscreen) await document.exitFullscreen();
        else document.webkitExitFullscreen?.();
      } catch (error) { console.warn('No se pudo salir de pantalla completa:', error); }
    }
  }

  async function toggleTileFullscreen(tile) {
    if (roomState.fullscreenTile === tile) { await exitTileFullscreen(); return; }
    if (roomState.fullscreenTile) await exitTileFullscreen();
    if (!tile.isConnected) return;
    const revision = ++tileFullscreenRevision;
    roomState.fullscreenTile = tile; roomState.tileFullscreenMode = 'fallback';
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
    viewer?.edgeBar.start();
    revealMediaLabels();
    if (setDesktopVideoFullscreen(true)) { roomState.tileFullscreenMode = 'desktop'; return; }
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

  return { createOrUpdateScreenTile, exitTileFullscreen, currentFullscreenElement, clearTileFullscreen,
    removeScreenTile, paintScreenAvatar, updateGridState };
};
