// Where the delay of a shared screen comes from. It opens from the menu of the video and stays over it, because the
// measurements stop while the picture is hidden. Nothing is asked for until it is open.
// roomState fields: voiceState.
(globalThis.QuicNetMedia ??= {}).createVideoDelay = function({ roomState, activeScreenStreams, normalizePeerId }) {
  const milliseconds = value => `${Math.round(value)} ms`;
  let open = null;

  // Each stage: [name, milliseconds or null when nobody measures it, what to do when it is the slowest].
  function received(peer, stream, rtt) {
    const sent = peer?.receivedTiming, timing = stream?.timing, name = peer?.name || 'La otra persona';
    return { stages: [
      ['Preparar la imagen', sent?.encodeMs, 'Lo que más tarda es preparar la imagen en el otro equipo. Baja la resolución o los FPS.'],
      ['Esperar para salir', sent?.queueMs, 'La imagen espera en el otro equipo porque su conexión va llena. Baja el bitrate.'],
      ['Viajar por la red', sent?.networkMs ?? (rtt == null ? null : rtt / 2), 'Lo que más tarda es la conexión entre los dos equipos.'],
      ['Margen contra cortes', timing?.receiveQueue.p50Ms, 'Lo que más tarda es el margen que evita los cortes. Puedes bajarlo en los ajustes de lo que recibes.'],
      ['Mostrarla aquí', timing ? timing.decode.p50Ms + timing.presentation.p50Ms : null, 'Lo que más tarda es mostrar la imagen en este equipo. Baja la resolución o los FPS.']],
      missing: sent ? '' : `${name} no envía sus tiempos: falta lo que tarda su equipo.` };
  }
  function sent(peer, several) {
    const ours = peer?.sentTiming, sample = peer?.reception?.sample, name = peer?.name || 'la otra persona';
    return { stages: [
      ['Preparar la imagen', ours?.encodeMs, 'Lo que más tarda es preparar la imagen en este equipo. Baja la resolución o los FPS.'],
      ['Esperar para salir', ours?.queueMs, 'La imagen espera en este equipo porque la conexión va llena. Baja el bitrate.'],
      ['Viajar por la red', ours?.networkMs, 'Lo que más tarda es la conexión entre los dos equipos.'],
      ['Margen contra cortes', sample?.waitMs, `Lo que más tarda es el margen que evita los cortes. Lo elige ${name} en sus ajustes.`],
      ['Mostrarla allí', sample?.showMs, `Lo que más tarda es mostrar la imagen en el equipo de ${name}. Baja la resolución o los FPS.`]],
      missing: !ours ? 'Nadie está viendo este vídeo.' : sample?.showMs == null ? `${name} no envía sus tiempos: falta lo que tarda su equipo.` : '',
      about: ours && several ? `Con ${name}, a quien le llega más tarde` : '' };
  }
  const known = report => report.stages.filter(([, value]) => Number.isFinite(value));
  const total = report => known(report).reduce((sum, [, value]) => sum + value, 0);

  function measure(id, snapshot) {
    const peers = snapshot.peers || [];
    if (id === 'local') {
      const watching = peers.filter(peer => peer.sentTiming);
      return watching.map(peer => sent(peer, watching.length > 1)).sort((a, b) => total(b) - total(a))[0] ?? sent();
    }
    const call = (roomState.voiceState.activeCalls || []).find(item => normalizePeerId(item.peerId) === id);
    return received(peers.find(peer => normalizePeerId(peer.peerId) === id),
      (snapshot.streams || []).find(stream => normalizePeerId(stream.peerId) === id), call?.network?.rttMs);
  }

  function render(view, report) {
    const stages = known(report), sum = total(report), slowest = stages.reduce((a, b) => b[1] > a[1] ? b : a, ['', 0, '']);
    view.title.textContent = stages.length ? `Retardo: ${report.missing ? 'al menos ' : ''}${milliseconds(sum)}` : 'Retardo del vídeo';
    view.list.replaceChildren(...report.stages.flatMap(([name, value]) => {
      const text = QP.el('dd', '', Number.isFinite(value) ? milliseconds(value) : 'Sin medir'), bar = QP.el('span', 'video-delay-bar');
      bar.style.width = `${Number.isFinite(value) && sum ? value / sum * 100 : 0}%`;
      text.append(bar);
      return [QP.el('dt', '', name), text];
    }));
    // Under 60 ms there is nothing worth changing.
    view.note.textContent = [report.about && report.about + '.', report.missing, stages.length && !(report.missing && sum < 60) && (sum < 60 ? 'Va bien: casi no se nota.' : slowest[2])].filter(Boolean).join(' ');
    QuicNetNativeVideo.schedule();
  }

  async function update(view) {
    if (view !== open) return;
    if (!view.panel.isConnected) { close(); return; }
    if (!document.hidden) {
      try {
        const snapshot = await QP.api('/api/voice/native-video');
        if (view === open) render(view, measure(view.id, snapshot));
      } catch (error) { if (view === open) view.note.textContent = error.message; }
    }
    if (view === open) view.timer = setTimeout(update, 1000, view);
  }

  function close() {
    if (!open) return;
    clearTimeout(open.timer);
    open.panel.remove();
    open = null;
    QuicNetNativeVideo.schedule();
  }

  function toggle(peerId) {
    const id = normalizePeerId(peerId), entry = activeScreenStreams.get(id), same = open?.id === id;
    close();
    if (same || !entry) return;
    const panel = QP.el('section', 'video-delay-panel'), head = QP.el('header'), title = QP.el('strong', '', 'Retardo del vídeo');
    const leave = QP.el('button', 'video-delay-close', '×');
    leave.type = 'button'; leave.title = 'Cerrar'; leave.setAttribute('aria-label', 'Cerrar el retardo del vídeo');
    leave.addEventListener('click', close);
    panel.setAttribute('aria-label', 'Retardo del vídeo');
    const list = QP.el('dl'), note = QP.el('p', '', 'Midiendo…');
    head.append(title, leave); panel.append(head, list, note);
    // A click here is not for the computer under it.
    for (const type of ['pointerdown', 'mousedown', 'click', 'dblclick', 'wheel', 'touchstart', 'keydown']) panel.addEventListener(type, event => event.stopPropagation(), { passive: true });
    entry.cardEl.append(panel);
    open = { id, panel, title, list, note };
    void update(open);
  }

  return { toggle, isOpen: id => open?.id === normalizePeerId(id) && open.panel.isConnected };
};
