// The Compartir panel: everything a call carries, by kind and by direction, and the requests to hear this computer or use its clipboard.
// roomState fields: voiceState, voiceStatus, fullscreenTile. localVideo() says what this device sends and whether it is changing.
(globalThis.QuicNetMedia ??= {}).createCallShares = function({
  roomState, voiceIcon, normalizePeerId, resolvePeerName, activeCallsList, activeScreenStreams, localPeerMutes, localOutboundMutes,
  localScreenAllowed, localVideo, exitTileFullscreen, renderVoice, toggleMute, togglePeerMute, toggleOutboundMute, toggleCamera,
  toggleScreenShare, toggleVideoReception, openRemoteScreen
}) {
  const endpoint = '/api/voice/shares';
  const kinds = [['mic', 'mic', 'Micrófono'], ['audio', 'volume', 'Sonido del equipo'], ['camera', 'camera', 'Cámara'],
    ['screen', 'screen', 'Pantalla'], ['clipboard', 'clipboard', 'Portapapeles'], ['input', 'pointer', 'Ratón y teclado']];
  const rows = new Map(), busy = new Set();
  let shares = { revision: -1, peers: [] }, remoteInput = null, target = '', known = '';
  const byId = id => document.getElementById(id);
  const list = names => names.length < 2 ? names.join('') : names.slice(0, -1).join(', ') + ' y ' + names.at(-1);
  const shareOf = id => shares.peers.find(peer => peer.peerId === id);
  const requests = ['audio.listen', 'clipboard.read', 'clipboard.write'];

  function update(data, restart = false) {
    if (!Number.isInteger(data?.revision) || !Array.isArray(data.peers) || !restart && data.revision < shares.revision) return;
    shares = data;
    renderVoice();
  }

  // After a restart the program counts again from zero.
  async function refresh(restart = false) {
    try { update(await QP.api(endpoint), restart); } catch { }
    if (!restart) return;
    try { remoteInput = (await QP.api('/api/voice/remote-input'))?.session ?? null; } catch { }
    render();
  }

  async function act(key, work) {
    if (busy.has(key)) return;
    busy.add(key); render();
    try { await work(); }
    catch (error) { QP.toast(error.message, 'error'); }
    finally { busy.delete(key); render(); }
  }
  const post = async body => update(await QP.api(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ kind: 'audio', ...body }) }));

  const calls = () => activeCallsList().filter(call => !call.reconnecting);
  const people = () => target ? [target] : calls().map(call => call.peerId);
  const isOn = (label, note, run) => ({ label, note, run, on: true });
  const isOff = (label, note, run) => ({ label, note: note || '', run });
  const cannot = (label, issue) => ({ label, note: issue, issue });

  const sent = {
    mic() {
      const { isMuted, captureError, captureRunning } = roomState.voiceState;
      if (captureError || captureRunning === false) return cannot('Enviar', 'No está disponible. Revísalo en Ajustes.');
      if (isMuted) return isOff('Enviar', 'Silenciado para todos', toggleMute);
      if (!target) return isOn('Silenciar', 'Te oyen', toggleMute);
      return localOutboundMutes.get(target) ? isOff('Enviar', 'No te oye', () => toggleOutboundMute(target)) : isOn('Silenciar', 'Te oye', () => toggleOutboundMute(target));
    },
    audio() {
      const ids = people(), on = ids.filter(id => shareOf(id)?.audio.sending === 'active'), screen = ids.filter(id => shareOf(id)?.audio.sending === 'screen');
      const names = found => list(found.map(resolvePeerName));
      const stop = found => () => act('audio-out', async () => { for (const peerId of found) await post({ peerId, direction: 'out', action: 'stop' }); });
      if (on.length) return isOn('Dejar de enviar', (on.length > 1 ? 'Lo oyen ' : 'Lo oye ') + names(on) +
        (on.some(id => shareOf(id).audio.automatic) ? ', con el permiso que le diste' : ''), stop(on));
      if (screen.length) return isOn('Dejar de enviar', 'Va con la pantalla', stop(screen.slice(0, 1)));
      if (shares.audioUnavailable) return cannot('Enviar', shares.audioUnavailable);
      const able = ids.filter(id => shareOf(id)?.supported);
      if (!able.length) return cannot('Enviar', ids.length === 1 ? `${resolvePeerName(ids[0])} tiene que actualizar QuicNet.` : 'Tienen que actualizar QuicNet.');
      return isOff('Enviar', 'Lo que suena aquí, sin la llamada', () => act('audio-out', async () => {
        for (const peerId of able) await post({ peerId, direction: 'out', action: 'start' });
      }));
    },
    camera() {
      const { camera, busy: changing } = localVideo();
      return { ...camera ? isOn('Apagar', videoReach(), toggleCamera) : isOff('Encender', '', leave(toggleCamera)), busy: changing };
    },
    screen() {
      const { screen, busy: changing } = localVideo();
      return { ...screen ? isOn('Dejar de compartir', videoReach(), toggleScreenShare) : isOff('Compartir', '', leave(toggleScreenShare)), busy: changing };
    },
    clipboard() {
      const ids = people(), on = ids.filter(id => shareOf(id)?.clipboard.sending === 'active');
      const stop = found => () => act('clipboard-out', async () => { for (const peerId of found) await post({ kind: 'clipboard', peerId, direction: 'out', action: 'stop' }); });
      if (!target) return on.length ? isOn('Dejar de enviar', `${list(on.map(resolvePeerName))} ${on.length > 1 ? 'reciben' : 'recibe'} lo que copias`, stop(on))
        : cannot('Enviar', 'Elige a una persona para compartirlo.');
      const clipboard = shareOf(target)?.clipboard, issue = shares.clipboardUnavailable || clipboard?.unavailable;
      if (on.length) return { ...isOn('Dejar de enviar', issue ? 'En pausa. ' + issue : clipboard.sendReason || (shares.clipboardManual ? 'Recibe lo que envíes con el botón'
        : 'Recibe el texto que copies' + (clipboard.sendAutomatic ? ', con el permiso que le diste' : '')), stop(on)),
        extra: issue ? null : ['Enviar lo copiado', () => act('clipboard-out', async () => {
          await post({ kind: 'clipboard', peerId: target, direction: 'out', action: 'send' });
          QP.toast('Enviado lo que tenías copiado.', 'success');
        })] };
      if (clipboard?.sending === 'waiting') return { ...isOff('Cancelar', `Esperando a ${resolvePeerName(target)}…`, stop([target])), waiting: true };
      if (!clipboard || issue) return cannot('Enviar', issue || `${resolvePeerName(target)} tiene que actualizar QuicNet.`);
      return isOff('Enviar', clipboard.sendReason || 'El texto que copies desde ahora', () => act('clipboard-out', () => post({ kind: 'clipboard', peerId: target, direction: 'out', action: 'start' })));
    },
    input() {
      const mine = remoteInput?.incoming && (!target || remoteInput.peerId === target) ? remoteInput : null;
      if (mine?.active) return isOn('Retirar', `${mine.peerName} controla este equipo`, () => stopInput(mine));
      if (mine) return isOn('Rechazar', `${mine.peerName} lo ha pedido`, () => stopInput(mine));
      return cannot('Permitir', 'Se pide desde el otro equipo');
    }
  };

  const received = {
    mic: id => localPeerMutes.get(id) ? isOff('Oír', 'Silenciado para ti', () => togglePeerMute(id)) : isOn('Silenciar', 'Le oyes', () => togglePeerMute(id)),
    audio(id) {
      const peer = shareOf(id), name = resolvePeerName(id);
      const stop = () => act('audio-in', () => post({ peerId: id, direction: 'in', action: 'stop' }));
      if (!peer?.supported) return cannot('Pedir', `${name} tiene que actualizar QuicNet.`);
      if (peer.audio.receiving === 'active') return { ...isOn('Dejar de oír', roomState.voiceState.isDeafened ? 'El audio de la llamada está silenciado' : 'Lo estás oyendo', stop),
        // With its picture in the window, the sound has the volume of that picture.
        volume: activeScreenStreams.get(normalizePeerId(id))?.kind === 'screen' ? null : peer.audio.volume };
      if (peer.audio.receiving === 'waiting') return { ...isOff('Cancelar', `Esperando a ${name}…`, stop), waiting: true };
      if (peer.audio.unavailable) return cannot('Pedir', peer.audio.unavailable);
      return isOff('Pedir', peer.audio.reason, () => act('audio-in', () => post({ peerId: id, direction: 'in', action: 'request' })));
    },
    clipboard(id) {
      const clipboard = shareOf(id)?.clipboard, name = resolvePeerName(id), issue = shares.clipboardUnavailable || clipboard?.unavailable;
      const stop = () => act('clipboard-in', () => post({ kind: 'clipboard', peerId: id, direction: 'in', action: 'stop' }));
      if (clipboard?.receiving === 'active') return isOn('Dejar de recibir', issue ? 'En pausa. ' + issue : clipboard.reason ||
        (clipboard.manual ? 'Podrás pegar aquí lo que envíe con su botón' : 'Puedes pegar aquí lo que copie') + (clipboard.receiveAutomatic ? ', con el permiso que le diste' : ''), stop);
      if (clipboard?.receiving === 'waiting') return { ...isOff('Cancelar', `Esperando a ${name}…`, stop), waiting: true };
      if (!clipboard || issue) return cannot('Pedir', issue || `${name} tiene que actualizar QuicNet.`);
      return isOff('Pedir', clipboard.reason, () => act('clipboard-in', () => post({ kind: 'clipboard', peerId: id, direction: 'in', action: 'request' })));
    },
    camera: id => video(id, 'camera') ?? cannot('Ver', 'No la tiene encendida'),
    screen: id => video(id, 'screen') ?? isOff('Pedir', '', leave(() => openRemoteScreen(id))),
    input(id) {
      const mine = remoteInput && !remoteInput.incoming && remoteInput.peerId === id ? remoteInput : null;
      if (mine) return isOn(mine.active ? 'Dejar de controlar' : 'Cancelar', mine.active ? 'Controlas su equipo' : 'Esperando su respuesta…', () => stopInput(mine));
      const remote = activeScreenStreams.get(normalizePeerId(id));
      if (!remote?.remoteInput || remote.kind === 'camera') return cannot('Pedir', 'Primero tienes que ver su pantalla');
      return remote.remoteInput.issue ? cannot('Pedir', remote.remoteInput.issue) : isOff('Pedir', '', leave(() => remote.remoteInput.request()));
    }
  };

  function videoReach() {
    if (target && localScreenAllowed.get(target) === false) return `${resolvePeerName(target)} no lo ve`;
    const only = roomState.activeScreenTargetPeerId;
    return only ? 'Solo para ' + resolvePeerName(only) : 'Para toda la llamada';
  }

  function video(id, kind) {
    const call = roomState.voiceState.activeCalls?.find(item => item.peerId === id), stream = activeScreenStreams.get(normalizePeerId(id));
    if (stream && (stream.kind === 'camera') === (kind === 'camera')) return isOn('Dejar de ver', 'La estás viendo', () => toggleVideoReception(id));
    if (call?.receiveVideo === false && call.unwatchedVideo === kind) return isOff('Ver', kind === 'camera' ? 'La tiene encendida' : 'La está compartiendo', () => toggleVideoReception(id));
    return null;
  }

  const stopInput = session => act('input', () => QP.api('/api/voice/remote-input', { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ action: session.incoming && !session.active ? 'decline' : 'stop', id: session.id }) }));
  // What opens a window of its own takes the place of the panel.
  const leave = run => () => { close(); return run(); };

  function build() {
    const body = byId('callShareRows');
    for (const [key, icon, name] of kinds) {
      const row = QP.el('div', 'call-share-row'), title = QP.el('strong', 'call-share-name');
      row.setAttribute('role', 'group'); row.setAttribute('aria-label', name); row.dataset.kind = key;
      title.append(voiceIcon(icon), QP.el('span', '', name));
      row.append(title);
      const cells = {};
      for (const direction of ['out', 'in']) {
        const cell = QP.el('div', 'call-share-cell'), button = QP.el('button', 'call-share-btn'), note = QP.el('small', 'call-share-note');
        cell.dataset.direction = direction;
        button.type = 'button';
        // The same control that the bar had before this panel.
        if (key === 'screen' && direction === 'out') button.id = 'voicePanelScreenBtn';
        note.id = `callShare-${key}-${direction}`;
        button.setAttribute('aria-describedby', note.id);
        const entry = { cell, button, note, run: null, issue: null };
        button.addEventListener('click', () => entry.issue ? QP.toast(entry.issue, 'warning') : entry.run?.());
        cell.append(button, note);
        if (key === 'clipboard' && direction === 'out') {
          entry.extra = QP.el('button', 'call-share-btn call-share-extra');
          entry.extra.type = 'button';
          entry.extra.addEventListener('click', () => entry.runExtra?.());
          cell.insertBefore(entry.extra, button);
        }
        if (key === 'audio' && direction === 'in') {
          entry.volume = QP.el('input', 'call-share-volume');
          Object.assign(entry.volume, { type: 'range', min: '0', max: '200', step: '5' });
          entry.volume.addEventListener('change', () => void act('volume', () => post({ peerId: target || people()[0], direction: 'in', action: 'volume', volume: entry.volume.value / 100 })));
          cell.append(entry.volume);
        }
        row.append(cell);
        cells[direction] = entry;
      }
      rows.set(key, cells);
      body.append(row);
    }
  }

  function paint(entry, state, name, who) {
    entry.run = state.run; entry.issue = state.issue;
    const { button, note, cell } = entry, waits = !!state.busy || [...busy].some(key => key !== 'volume' && cell.closest('.call-share-row').dataset.kind === key.split('-')[0] && (!key.includes('-') || key.endsWith(cell.dataset.direction)));
    if (button.textContent !== state.label) button.textContent = state.label;
    button.setAttribute('aria-label', `${state.label} · ${name} · ${who}`);
    button.setAttribute('aria-disabled', String(!!state.issue));
    button.disabled = waits;
    cell.classList.toggle('is-on', !!state.on); cell.classList.toggle('is-waiting', !!state.waiting);
    if (note.textContent !== state.note) note.textContent = state.note;
    if (entry.extra) {
      const [label, run] = state.extra || [];
      entry.extra.hidden = !run; entry.runExtra = run; entry.extra.disabled = waits;
      if (label && entry.extra.textContent !== label) entry.extra.textContent = label;
    }
    if (!entry.volume) return;
    entry.volume.hidden = !(state.volume >= 0);
    if (entry.volume.hidden || entry.volume === document.activeElement) return;
    entry.volume.value = String(Math.round(state.volume * 100));
    entry.volume.setAttribute('aria-label', 'Volumen del sonido del equipo de ' + resolvePeerName(target || people()[0]));
  }

  /** What leaves this device besides the voice; the bar says it also with the panel closed. */
  function outgoing() {
    const hears = shares.peers.filter(peer => peer.audio.sending !== 'off').map(peer => resolvePeerName(peer.peerId)), { camera, screen } = localVideo();
    const reads = shares.peers.filter(peer => peer.clipboard?.sending === 'active').map(peer => resolvePeerName(peer.peerId));
    return { hears, reads, kinds: [camera && 'cámara', screen && 'pantalla', hears.length && 'sonido del equipo', reads.length && 'portapapeles', remoteInput?.incoming && remoteInput.active && 'control'].filter(Boolean) };
  }

  function render() {
    const panel = byId('callSharePanel');
    if (!panel) return;
    renderRequests();
    const current = calls(), ids = current.map(call => call.peerId);
    if (known !== ids.join()) { known = ids.join(); if (ids.length) void refresh(); }
    if (!ids.length) { shares = { revision: -1, peers: [] }; if (!panel.hidden) close(); }
    if (target && !ids.includes(target)) target = '';
    if (panel.hidden) return;
    if (ids.length === 1) target = ids[0];
    const select = byId('callShareTarget'), options = [...(ids.length > 1 ? [['', 'Todos']] : []), ...ids.map(id => [id, resolvePeerName(id)])];
    if (select.dataset.options !== JSON.stringify(options)) {
      select.dataset.options = JSON.stringify(options);
      select.replaceChildren(...options.map(([value, text]) => new Option(text, value)));
    }
    select.value = target;
    select.closest('label').hidden = ids.length < 2;
    panel.classList.toggle('for-all', !target);
    const who = target ? resolvePeerName(target) : 'todos';
    QP.setText('callShareOutTitle', 'Yo → ' + who);
    QP.setText('callShareInTitle', target ? who + ' → yo' : 'Hacia mí');
    for (const [key, , name] of kinds) {
      paint(rows.get(key).out, sent[key](), name, 'Yo → ' + who);
      if (target) paint(rows.get(key).in, received[key](target), name, who + ' → yo');
    }
    const { kinds: extra } = outgoing(), voice = !roomState.voiceState.isMuted && roomState.voiceState.captureRunning !== false && !roomState.voiceState.captureError;
    const all = [voice && 'micrófono', ...extra].filter(Boolean);
    QP.setText('callShareSummary', all.length ? 'Ahora sale de este equipo: ' + list(all) + '.' : 'Ahora no sale nada de este equipo.');
  }

  // The question is answered where the person is: the home page shows the same row.
  function renderRequests() {
    const host = byId('voiceShareRequests');
    if (!host || !globalThis.createRequestRow) return;
    const snapshot = roomState.voiceStatus || QP.state?.status;
    const items = (snapshot?.pendingPetitions || []).filter(item => requests.includes(item.capability));
    for (const row of [...host.children]) if (!items.some(item => item.requestId === row.dataset.request)) row.remove();
    for (const item of items) if (![...host.children].some(row => row.dataset.request === item.requestId)) host.append(createRequestRow(item, snapshot));
    host.hidden = !items.length;
  }

  function selectTab(direction) {
    byId('callSharePanel').dataset.tab = direction;
    for (const tab of ['out', 'in']) byId(`callShare${tab === 'out' ? 'Out' : 'In'}Tab`).setAttribute('aria-pressed', String(tab === direction));
  }

  function open(peerId = '') {
    const panel = byId('callSharePanel');
    if (!calls().length) return;
    if (roomState.fullscreenTile) exitTileFullscreen();
    target = calls().some(call => call.peerId === peerId) ? peerId : calls().length === 1 ? calls()[0].peerId : '';
    panel.hidden = false;
    byId('voicePanelShareBtn').setAttribute('aria-expanded', 'true');
    render();
    void refresh();
    byId('callShareClose').focus({ preventScroll: true });
  }

  function close(restoreFocus = false) {
    const panel = byId('callSharePanel'), toggle = byId('voicePanelShareBtn');
    if (!panel || panel.hidden) return;
    const focused = panel.contains(document.activeElement);
    panel.hidden = true;
    toggle.setAttribute('aria-expanded', 'false');
    if (restoreFocus || focused) toggle.focus({ preventScroll: true });
  }

  function init() {
    const panel = byId('callSharePanel'), toggle = byId('voicePanelShareBtn');
    if (!panel || !toggle) return;
    build();
    selectTab('out');
    toggle.addEventListener('click', () => panel.hidden ? open() : close(true));
    byId('callShareClose').addEventListener('click', () => close(true));
    byId('callShareTarget').addEventListener('change', event => { target = event.target.value; render(); });
    byId('callShareOutTab').addEventListener('click', () => selectTab('out'));
    byId('callShareInTab').addEventListener('click', () => selectTab('in'));
    document.addEventListener('pointerdown', event => {
      if (!panel.hidden && !panel.contains(event.target) && !toggle.contains(event.target)) close();
    }, true);
    document.addEventListener('keydown', event => {
      if (event.key !== 'Escape' || event.defaultPrevented || panel.hidden || document.querySelector('dialog[open]')) return;
      close(true); event.preventDefault();
    });
    QP.on('shares', data => update(data));
    QP.on('remote_input_state', data => { remoteInput = data.session ?? null; renderVoice(); });
    QP.on('ws_status', data => { if (data?.connected && calls().length) void refresh(true); });
  }

  return { initCallShares: init, renderCallShares: render, openShares: open, closeShares: close, sharedOut: outgoing };
};
