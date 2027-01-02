// Settings window of the call: what is sent, what is received and the connection of each person.
// Every change is saved at once. While something is being shared, one bar offers to apply it.
// The controls of "what is sent" edit currentShare(): our own screen, or the one we are asking a contact for.
// roomState fields: screenShareConfig (written), voiceState, nativeCapabilities, nativeSharing, capturePickerSource,
// codecPreviewTarget, pickingSource, activeScreenTargetPeerId, mediaEvidence.
(globalThis.QuicNetMedia ??= {}).createCallSettings = function({
  roomState, androidCapture, captureBounds, quality, codecReceiverState, codecReception, onChange, refreshVoice
}) {
  const { bitrates, gopSteps, bufferSteps, efforts, nearestStep, currentShare, planTransmission, planWarnings, encoderAdvice, encodersFor } = quality;
  const { screenCodecDefinitions, encoderHardware, encoderLabel, automaticPreset } = QuicNetMedia.callCodecs;
  // null follows the recommendation for the codec, size and rate in use.
  const defaults = { codecExplicit: false, encoder: '', encoderPreset: '', preset: null, rateControl: 'vbr', quality: null,
    keyFrameIntervalMs: null, bufferMs: null };
  const contentNotes = {
    auto: 'Se ajusta al equipo que envía y a quien lo recibe. Pasa de 60 FPS si todos los equipos y sus pantallas pueden.',
    detail: 'Tamaño original a 30 FPS. Para texto, documentos y código.',
    motion: '1080p a 60 FPS. Para juegos y vídeo.',
    custom: 'Tú decides el tamaño, los FPS y los datos.'
  };
  const rateNotes = {
    cbr: 'Manda el bitrate: gasta siempre el máximo que has puesto, aunque la imagen no se mueva.',
    vbr: 'Manda el bitrate: apunta al máximo que has puesto y gasta menos con la imagen quieta. La calidad sale de ahí, no se elige. Recomendado.',
    crf: 'Manda la calidad: mantiene el CRF que elijas y gasta lo que haga falta, sin pasar del bitrate máximo.'
  };
  const presetNotes = { speed: 'Rápido', balanced: 'Equilibrado', quality: 'Mejor imagen' };
  const number = (value, digits = 1) => value.toLocaleString('es', { maximumFractionDigits: digits });
  const gopText = value => value ? `${number(value / 1000, 2)} s` : 'Solo si hace falta';
  const megabits = value => `${number(value / 1e6)} Mb/s`;
  const element = id => document.getElementById(id);
  const controls = key => document.querySelectorAll(`[data-media="${key}"]`);
  const openDetails = new Set();
  let baseline = null, applying = '', codecSignature = '', screenAudio = null, redundancy = null;

  // --- One plan per surface ---
  function surfacePlan(surface) {
    const picking = surface === 'picker' || roomState.pickingSource;
    const source = picking ? roomState.capturePickerSource : null;
    const share = currentShare();
    const bounds = source?.Width && source?.Height ? { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true }
      : share.remote ? share.bounds : captureBounds();
    return { bounds, plan: planTransmission(picking ? roomState.codecPreviewTarget : roomState.activeScreenTargetPeerId, bounds) };
  }

  function planText({ encoder, profile, resolution }, bounds) {
    const codec = screenCodecDefinitions.find(item => item.name === profile.codec)?.label.split(' / ')[0] || profile.codec;
    return [bounds?.estimated && resolution === 'native' ? 'Tamaño original' : `${profile.width}×${profile.height}`, `${profile.fps} FPS`,
      encoder ? `${codec} con ${currentShare().remote ? 'su' : 'tu'} ${encoderHardware(encoder) ? 'GPU' : 'CPU'}` : codec,
      `hasta ${megabits(profile.bitrate)}`].join(' · ');
  }

  const presetText = value => value.replace(/^p(?=\d$)/, 'P');
  // The three levels of an older computer hide which preset it uses, so it is said next to them.
  function effortText(value, encoder) {
    const real = presetNotes[value] && encoder ? automaticPreset(encoder.Id, value) : '';
    return !presetNotes[value] ? presetText(value) : real && !presetNotes[real] ? `${presetNotes[value]} (${presetText(real)})` : presetNotes[value];
  }
  function effortValues(plan) { return plan.presets.length ? plan.presets : efforts; }

  // --- Changes ---
  function change(key, value, surface) {
    const { config } = currentShare(), { plan } = surfacePlan(surface);
    if (roomState.nativeSharing && !roomState.pickingSource) baseline ??= { ...config };
    if (['resolution', 'fps', 'bitrate'].includes(key) || key === 'content' && value === 'custom') {
      if (config.content !== 'custom')
        Object.assign(config, { content: 'custom', resolution: plan.resolution, fps: plan.profile.fps, bitrateExplicit: false });
    }
    switch (key) {
      case 'content': config.content = value; break;
      case 'fps': config.fps = Number(value); break;
      case 'bitrate': Object.assign(config, { bitrate: bitrates[value], bitrateExplicit: true }); break;
      case 'codec': Object.assign(config, value === 'auto' ? { codecExplicit: false } : { codecExplicit: true, codec: value, encoder: '' }, { encoderPreset: '' }); break;
      case 'encoder': Object.assign(config, { codecExplicit: true, codec: plan.codec, encoder: value, encoderPreset: '' }); break;
      case 'effort': Object.assign(config, plan.presets.length ? { encoderPreset: plan.presets[value] } : { preset: effortValues(plan)[value] }); break;
      case 'keyFrameIntervalMs': config.keyFrameIntervalMs = gopSteps[value]; break;
      case 'bufferMs': config.bufferMs = bufferSteps[value]; break;
      case 'quality': config.quality = Number(value); break;
      default: config[key] = value;
    }
    saved();
  }

  function saved() {
    QP.setText('screenApplyStatus', '');
    const share = currentShare();
    QuicNetMedia.callChoices.write(share.remote ? 'qp_remote_screen_config' : 'qp_screen_config', share.config);
    onChange();
  }

  function restoreEncoder() {
    if (roomState.nativeSharing && !roomState.pickingSource) baseline ??= { ...roomState.screenShareConfig };
    Object.assign(currentShare().config, defaults);
    saved();
  }

  function discard() {
    if (!baseline) return;
    roomState.screenShareConfig = baseline; baseline = null;
    saved();
  }

  // The stream keeps its own settings. Ask only after a change made here that differs from them.
  function pendingChanges() {
    const active = roomState.voiceState.nativeSettings;
    if (!baseline || !roomState.nativeSharing || !active || roomState.pickingSource) return false;
    const { plan } = surfacePlan('settings');
    const read = key => active[key[0].toUpperCase() + key.slice(1)] ?? active[key];
    return ['codec', 'width', 'height', 'fps', 'bitrate', 'rateControl', 'keyFrameIntervalMs', 'bufferMs']
      .some(key => read(key) !== undefined && read(key) !== plan.profile[key]) ||
      (!androidCapture && ((read('encoder') || '') !== plan.profile.encoder || (read('encoderPreset') || '') !== plan.profile.encoderPreset ||
        (read('preset') || 'balanced') !== plan.profile.preset || !!read('shareAudio') !== !!roomState.screenShareConfig.shareAudio ||
        (read('allowControl') ?? true) !== roomState.screenShareConfig.allowControl)) ||
      (plan.profile.rateControl === 'crf' && read('quality') !== plan.profile.quality);
  }

  // --- Controls ---
  function setOptions(select, options, value) {
    if (options.length !== select.options.length || options.some(([key, label], index) => select.options[index].value !== key || select.options[index].text !== label))
      select.replaceChildren(...options.map(([key, label]) => new Option(label, key)));
    if (select.value !== value) select.value = value;
  }
  function setSteps(input, steps, value, text) {
    setRange(input, 0, steps.length - 1, nearestStep(steps, value), text);
  }
  function setRange(input, min, max, value, text) {
    if (input.dataset.dragging) return;
    input.min = min; input.max = max; input.value = value;
    input.setAttribute('aria-valuetext', text);
    const output = input.parentElement.querySelector('output');
    if (output.textContent !== text) output.textContent = text;
  }
  function setSegments(key, value, disabled = () => '') {
    for (const input of controls(key)) {
      const reason = disabled(input.value);
      input.checked = input.value === value; input.disabled = !!reason; input.parentElement.title = reason;
    }
  }
  const setNote = (id, text) => { if (element(id)) QP.setText(id, text); };

  function renderQuality(surface) {
    const { bounds, plan } = surfacePlan(surface), share = currentShare(), { config, heights, rates } = share;
    const scope = element(surface === 'picker' ? 'screenCaptureQuality' : 'mediaVideoPanel');
    if (!scope) return plan;
    scope.toggleAttribute('data-simple', !!share.simple);
    for (const node of scope.querySelectorAll('[data-share]')) node.hidden = (node.dataset.share === 'remote') !== !!share.remote || node.dataset.share === 'remote' && !!share.live;
    const field = key => scope.querySelector(`[data-media="${key}"]`);
    const refresh = Math.max(60, bounds?.fps || 0, ...(share.remote ? [] : roomState.nativeCapabilities?.displays || []).map(display => display.RefreshRate || 0));
    // A size that would not shrink the source is the original.
    const shrinks = value => !bounds || value < bounds.height || value * 16 / 9 < bounds.width;
    const original = bounds?.exact ? `Original · ${bounds.width}×${bounds.height}` : 'Original';
    const resolution = bounds?.exact && !shrinks(Number(plan.resolution)) ? 'native' : plan.resolution;
    setOptions(field('resolution'), [['native', original], ...heights.filter(value => String(value) === resolution || shrinks(value))
      .map(value => [String(value), value + 'p'])], resolution);
    setOptions(field('fps'), rates.filter(value => value === plan.profile.fps || value <= (share.android ? 60 : refresh + 1))
      .map(value => [String(value), value + ' FPS']), String(plan.profile.fps));
    for (const input of scope.querySelectorAll('[data-media=content]')) input.checked = input.value === config.content;
    const summary = scope.querySelector('[data-plan]');
    if (summary && summary.textContent !== planText(plan, bounds)) summary.textContent = planText(plan, bounds);
    const names = peers => peers.map(peer => peer.name).join(', ');
    const reason = plan.lossy.length ? `Reducido porque la conexión con ${names(plan.lossy)} pierde paquetes.` :
      plan.limitedBy.length ? `Ajustado a lo que puede recibir ${names(plan.limitedBy)}.` : '';
    const warnings = planWarnings(plan), note = scope.querySelector('[data-plan-note]');
    const text = [...warnings, warnings.length ? '' : reason].filter(Boolean).join(' ');
    note.classList.toggle('is-warning', warnings.length > 0);
    if (note.textContent !== text) note.textContent = text;
    return plan;
  }

  function renderCodecs(plan) {
    const host = element('screenCodecOptions'), share = currentShare(), { config } = share;
    const target = roomState.pickingSource ? roomState.codecPreviewTarget : null;
    const rows = screenCodecDefinitions.map(({ name, label, note }) => {
      const encoder = encodersFor(name)[0];
      return { name, label, note, own: encoder ? encoderHardware(encoder) ? 'GPU' : 'CPU' : '',
        peers: share.remote ? share.reception(name) : codecReceiverState(name, target) };
    });
    const value = config.codecExplicit ? config.codec : 'auto', people = rows.some(row => row.peers.length);
    const chosen = plan.encoder ? `Ahora elige ${rows.find(row => row.name === plan.codec)?.label} con ${share.remote ? 'su' : 'tu'} ${encoderHardware(plan.encoder) ? 'GPU' : 'CPU'}` : 'Elige el más adecuado para la llamada';
    const signature = JSON.stringify([rows, value, chosen, share.name]);
    if (signature === codecSignature) return;
    codecSignature = signature;
    const focused = host.contains(document.activeElement) ? document.activeElement.dataset.focus : '';
    for (const chip of host.querySelectorAll('.codec-chip[aria-expanded]')) openDetails[chip.getAttribute('aria-expanded') === 'true' ? 'add' : 'delete'](chip.dataset.focus);
    const head = QP.el('div', 'codec-head');
    head.setAttribute('aria-hidden', 'true');
    const receivers = !people ? '' : !share.remote ? 'Ellos reciben' : rows[0].peers.length > 1 ? 'Reciben' : 'Tú recibes';
    head.append(QP.el('span', '', 'Códec'), QP.el('span', '', share.remote ? 'Envía' : 'Tú envías'), QP.el('span', '', receivers));
    host.replaceChildren(head, codecRow({ name: 'auto', label: 'Automático', note: chosen, own: null }));
    for (const row of rows) host.append(codecRow(row));
    if (focused) host.querySelector(`[data-focus="${focused}"]`)?.focus({ preventScroll: true });

    function codecRow({ name, label, note, own, peers }) {
      const row = QP.el('div', 'codec-row'), option = QP.el('label', 'codec-option'), radio = document.createElement('input');
      Object.assign(radio, { type: 'radio', name: 'screenCodec', value: name, checked: value === name, disabled: own === '' });
      radio.dataset.media = 'codec'; radio.dataset.focus = name;
      const copy = QP.el('span', 'set-copy');
      copy.append(QP.el('strong', '', label), QP.el('small', '', own === '' ? share.remote ? 'No está disponible entre los dos equipos' : 'Tu equipo no puede codificarlo' : note));
      option.append(radio, copy); row.append(option);
      if (own === null) return row;
      const mine = QP.el('span', 'codec-chip', own || '—');
      mine.dataset.support = own === 'GPU' ? 'all' : 'none';
      mine.title = own === 'GPU' ? 'Lo codifica la tarjeta gráfica' : own === 'CPU' ? 'Lo codifica el procesador' : 'No disponible en ese equipo';
      mine.setAttribute('aria-label', mine.title); mine.setAttribute('role', 'img');
      row.append(mine);
      if (people) {
        const { chip, list } = codecReception(peers, label, openDetails.has(name + '-peers'));
        chip.dataset.focus = name + '-peers';
        row.append(chip, list);
      }
      return row;
    }
  }

  function showHint(id, bounds, format, unit = '') {
    const input = element(id), note = element(input.getAttribute('aria-describedby'));
    const span = input.max - input.min;
    if (!span || !bounds) { note.textContent = ''; input.classList.remove('has-hint'); return; }
    const [low, high] = bounds;
    // Stops follow slider indices (including irregular steps), inset by the thumb radius.
    const position = value => `calc(10px + (100% - 20px) * ${(value - input.min) / span})`;
    input.style.setProperty('--hint-start', low <= input.min ? '0%' : position(low - 0.3));
    input.style.setProperty('--hint-end', high >= input.max ? '100%' : position(high + 0.3));
    input.classList.add('has-hint');
    const range = low === high ? format(low) : `${format(low)}–${format(high)}`;
    const text = `Recomendado ${range}${unit}`;
    if (note.textContent !== text) note.textContent = text;
  }

  function renderHints(plan) {
    const bitrate = element('screenBitrateInput');
    const hints = encoderAdvice(plan, bitrate.dataset.dragging ? bitrates[bitrate.value] : plan.profile.bitrate);
    const effort = effortValues(plan);
    showHint('screenBitrateInput', hints.bitrate, index => number(bitrates[index] / 1e6), ' Mb/s');
    showHint('screenQualityInput', hints.quality, String);
    showHint('screenEffortInput', hints.effort, index => effortText(effort[index], plan.encoder));
    showHint('screenGopInput', hints.gop, index => gopText(gopSteps[index]));
    showHint('screenBufferInput', hints.buffer, index => bufferSteps[index], ' ms');
  }

  function renderEncoder(plan) {
    const { config } = currentShare(), { profile } = plan, available = encodersFor(plan.codec);
    const select = element('screenEncoderSelect');
    setOptions(select, available.length ? available.map(encoder => [encoder.Id, `${encoderLabel(encoder.Id)} · ${encoderHardware(encoder) ? 'GPU' : 'CPU'}`])
      : [['', 'No disponible']], plan.encoder?.Id || '');
    select.disabled = available.length < 2;
    setSegments('rateControl', plan.profile.rateControl, value => plan.modes.includes(value) ? '' : `${encoderLabel(plan.encoder?.Id)} no ofrece este modo`);
    setNote('screenRateControlNote', rateNotes[plan.profile.rateControl]);
    element('screenQualityRow').hidden = plan.profile.rateControl !== 'crf';
    setRange(element('screenQualityInput'), 1, 51, profile.quality, String(profile.quality));
    const effort = effortValues(plan), current = plan.preset || profile.preset, index = Math.max(0, effort.indexOf(current));
    setRange(element('screenEffortInput'), 0, effort.length - 1, index, effortText(current, plan.encoder));
    setNote('screenEffortNote', `Hacia la derecha comprime mejor, a cambio de más trabajo para ${currentShare().remote ? 'su' : 'tu'} equipo` +
      (plan.presets.length > 3 ? `: ${effortText(effort[0])} es lo más rápido y ${effortText(effort.at(-1))} lo que mejor comprime.` : '.'));
    setSteps(element('screenGopInput'), gopSteps, profile.keyFrameIntervalMs, gopText(profile.keyFrameIntervalMs));
    setSteps(element('screenBufferInput'), bufferSteps, profile.bufferMs, `${profile.bufferMs} ms`);
    // Nobody has chosen these: the value is the one that will be used, and it changes with the size, the rate and the codec.
    for (const [id, chosen] of [['screenEffortInput', effort.includes(config.encoderPreset) || config.preset], ['screenGopInput', config.keyFrameIntervalMs != null],
      ['screenBufferInput', config.bufferMs != null], ['screenQualityInput', config.quality != null], ['screenBitrateInput', config.content === 'custom' && config.bitrateExplicit]])
      element(id).parentElement.toggleAttribute('data-automatic', !chosen);
    renderHints(plan);
    element('screenEncoderReset').disabled = Object.entries(defaults).every(([key, value]) => key === 'encoder' || config[key] === value);
  }

  // A hint explains a choice that works. Small screens leave it out of the picker.
  function setNotes(name, text, warning = false, hint = false) {
    for (const note of document.querySelectorAll(`[data-${name}-note]`)) {
      if (note.textContent !== text) note.textContent = text;
      note.classList.toggle('is-warning', warning); note.toggleAttribute('data-hint', hint);
    }
  }
  function renderSound() {
    const supported = !!roomState.nativeCapabilities?.systemAudioExcludesCall, shared = !!roomState.screenShareConfig.shareAudio;
    for (const input of controls('shareAudio')) { input.checked = supported && shared; input.disabled = !supported; }
    const deaf = (roomState.voiceState.activeCalls || []).filter(call => call.screenAudioSupported === false).map(call => call.peerName);
    setNotes('sound', !supported ? 'Este sistema todavía no permite compartir el sonido sin incluir la llamada.' :
      deaf.length ? `${deaf.join(', ')} no podrá oírlo hasta que actualice QuicNet.` : 'Tus contactos oyen lo que suena en tu equipo, sin eco de la llamada.',
      supported && deaf.length > 0 && shared);
  }

  // Only a whole display can be controlled. The choice is kept while a window is selected.
  function renderControl(surface) {
    const share = currentShare();
    if (share.remote) {
      for (const input of controls('control')) {
        input.checked = !share.controlIssue && !!share.config.control; input.disabled = !!share.controlIssue;
        input.closest('label').title = share.controlIssue;
      }
      setNotes('control', share.live ? '' : share.controlIssue);
      return;
    }
    const source = surface === 'picker' || roomState.pickingSource ? roomState.capturePickerSource?.Id
      : roomState.nativeSharing ? roomState.voiceState.nativeSettings?.Source : '';
    const portal = roomState.nativeCapabilities?.ffmpeg?.captureBackend === 'wayland';
    const reason = portal ? roomState.nativeCapabilities.waylandControl ? '' : 'Este escritorio Wayland permite ver la pantalla, pero no controlarla.' :
      source && source !== 'desktop' && !source.startsWith('display:') ? 'Una ventana no se puede controlar. Comparte una pantalla entera.' : '';
    for (const input of controls('allowControl')) {
      input.checked = !reason && roomState.screenShareConfig.allowControl; input.disabled = !!reason;
      input.closest('label')?.setAttribute('title', reason);
    }
    setNotes('control', reason || (portal && roomState.screenShareConfig.allowControl
      ? 'Pueden pedirte el ratón y el teclado si compartes una pantalla entera. Tú aceptas cada petición, salvo las de tus administradores.' : roomState.screenShareConfig.allowControl
      ? 'Pueden pedirte el ratón y el teclado. Tú aceptas cada petición, salvo las de tus administradores.' : 'Nadie podrá pedirte el ratón ni el teclado.'), false, !reason);
  }

  function renderApplyBar(pending) {
    const bar = element('screenApplyBar');
    if (!bar) return;
    const active = roomState.voiceState.nativeSettings, portal = (active?.Source ?? active?.source) === 'wayland-portal';
    if (!roomState.nativeSharing) baseline = null;
    const status = element('screenApplyStatus').textContent, changed = pendingChanges();
    bar.hidden = !changed && !applying && !status;
    setNote('screenApplyText', applying || (status && !changed ? '' : portal ? 'Se usarán la próxima vez que compartas.' : 'Tienes cambios sin aplicar a lo que compartes.'));
    for (const id of ['screenApplyDiscard', 'screenApplyNow']) {
      element(id).hidden = !changed && !applying || portal; element(id).disabled = !!applying || pending;
    }
  }

  // --- Connection ---
  function renderConnection() {
    const host = element('callConnectionPeople');
    if (!host) return;
    const calls = roomState.voiceState.activeCalls || [];
    host.hidden = !calls.length; element('callConnectionEmpty').hidden = calls.length > 0;
    const rows = calls.map(call => [call.peerName || 'Contacto', connectionState(call.network), connectionDetail(call.network)]);
    const signature = JSON.stringify(rows);
    if (host.dataset.rows === signature) return;
    host.dataset.rows = signature;
    host.replaceChildren(...rows.map(([name, state, detail]) => {
      const row = QP.el('div', 'set-row'), copy = QP.el('span', 'set-copy');
      copy.append(QP.el('strong', '', name), QP.el('small', '', detail));
      const badge = QP.el('span', 'connection-status', state[1]); badge.dataset.state = state[0];
      row.append(copy, badge);
      return row;
    }));
  }
  function connectionState(network) {
    if (!network) return ['', 'Sin datos'];
    if (network.lossPercent >= 3 || network.rttMs >= 300) return ['error', 'Inestable'];
    if (network.lossPercent >= 0.5 || network.rttMs >= 150) return ['pending', 'Regular'];
    return ['active', 'Buena'];
  }
  function lossText(network) {
    return network.lossPercent == null ? 'pérdidas sin medir' : network.lossPercent >= 0.05 ? `${number(network.lossPercent)} % de pérdidas` : '0 % de pérdidas';
  }
  function connectionSummary(network) {
    return network ? [network.rttMs != null && `${Math.round(network.rttMs)} ms`, lossText(network)].filter(Boolean).join(' · ') : '';
  }
  function connectionDetail(network) {
    if (!network) return 'Todavía no hay medidas de esta conexión.';
    return [network.rttMs != null && `${Math.round(network.rttMs)} ms de ida y vuelta`, lossText(network),
      network.rebuiltVideo > 0 && `${number(network.rebuiltVideo, 0)} imágenes recuperadas de su vídeo`].filter(Boolean).join(' · ');
  }

  // --- Protection ---
  // What each level costs: a short summary of the previous speech, whole copies of the screen sound, or spare parts of the video.
  const protectionCost = {
    voice: level => `+${17 * level} kb/s`,
    screenAudio: level => `+${Math.round((screenAudio?.bitrate || 128000) / 1000 * level)} kb/s`,
    video: level => `+${level === 1 ? 13 : 25} %`
  };

  // What is being added right now to what we send to one person: [tone, level from 0 to 2, state, reason].
  function protectionState(media, call) {
    const { network } = call, mode = redundancy[media];
    if (media !== 'voice') {
      const settings = roomState.voiceState.nativeSettings, target = roomState.voiceState.screenShareTargetPeerId;
      if (!roomState.nativeSharing && !roomState.voiceState.isScreenSharing) return ['none', 0, 'Sin usar', 'no compartes la pantalla'];
      if (media === 'screenAudio' && !(settings?.ShareAudio ?? settings?.shareAudio)) return ['none', 0, 'Sin usar', 'no compartes el sonido'];
      if (call.screenShareAllowed === false || target && target !== call.peerId) return ['none', 0, 'Sin usar', 'no recibe tu pantalla'];
    }
    if (!network) return ['none', 0, 'Sin medidas', 'todavía'];
    if (!network.redundancySupported) return ['none', 0, 'No disponible', 'su versión no la admite'];
    if (mode === 'off') return ['off', 0, 'Desactivada', media === 'voice' ? 'solo se disimulan cortes muy breves' : 'lo que se pierda no se recupera'];
    const level = { voice: network.voiceProtection, screenAudio: network.screenAudioCopies, video: network.videoParity }[media] || 0;
    const losing = network.lossPercent >= 0.05;
    if (level) return ['on', level, `Añadiendo ${protectionCost[media](level)}`,
      mode !== 'auto' ? 'siempre, con o sin pérdidas' : losing ? `pierde un ${number(network.lossPercent)} %` : 'por pérdidas recientes'];
    if (media === 'video' && network.videoPause === 'queue') return ['paused', 0, 'En pausa', 'la conexión va llena'];
    if (media === 'video' && network.videoPause === 'retransmission') return ['idle', 0, 'No hace falta', 'da tiempo a repetir lo perdido'];
    return ['idle', 0, 'Sin añadir nada', mode === 'auto' && !(network.lossPercent >= 0.5) ? 'no hay pérdidas' : ''];
  }

  function protectionLine([tone, level, state, reason]) {
    const line = QP.el('span', 'protection-state'), meter = QP.el('span', 'protection-meter'), text = QP.el('span');
    line.dataset.tone = tone; meter.dataset.level = level; meter.setAttribute('aria-hidden', 'true');
    meter.append(QP.el('i'), QP.el('i'));
    text.append(QP.el('strong', '', state), reason ? ` · ${reason}` : '');
    line.append(meter, text);
    return line;
  }

  // One line per medium; a list by person only when they are not all in the same situation.
  function renderRedundancy() {
    if (!redundancy?.voice) return;
    const calls = roomState.voiceState.activeCalls || [];
    for (const media of ['voice', 'screenAudio', 'video']) {
      for (const input of document.querySelectorAll(`[data-redundancy="${media}"]`)) input.checked = input.value === redundancy[media];
      for (const level of [1, 2]) {
        const cost = document.querySelector(`[data-cost="${media}-${level}"]`);
        if (cost && cost.textContent !== protectionCost[media](level)) cost.textContent = protectionCost[media](level);
      }
      const now = element(`protection-${media}`), people = element(`protection-${media}-people`);
      if (!now) continue;
      const states = calls.map(call => [call.peerName || 'Contacto', protectionState(media, call)]);
      const signature = JSON.stringify(states);
      if (now.dataset.states === signature) continue;
      now.dataset.states = signature;
      const same = new Set(states.map(([, state]) => JSON.stringify(state))).size < 2;
      const active = states.filter(([, state]) => state[1]).length;
      now.replaceChildren(...!states.length ? [] : [protectionLine(same ? states[0][1]
        : active ? ['on', Math.max(...states.map(([, state]) => state[1])), `Añadiendo con ${active} de ${states.length}`, '']
          : ['idle', 0, 'Sin añadir nada', ''])]);
      people.hidden = same;
      people.replaceChildren(...same ? [] : states.flatMap(([name, state]) => {
        const value = QP.el('dd'); value.append(protectionLine(state));
        return [QP.el('dt', '', name), value];
      }));
    }
  }

  async function post(path, value) {
    return QP.api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value) });
  }
  async function loadPreferences() {
    const [sound, protection] = await Promise.all([QP.api('/api/voice/screen-share/audio-settings').catch(() => null), QP.api('/api/voice/redundancy').catch(() => null)]);
    screenAudio = sound || screenAudio; redundancy = protection || redundancy;
    renderScreenAudio(); renderRedundancy();
  }
  function renderScreenAudio() {
    const select = element('screenAudioBitrateSelect');
    if (!select || !screenAudio) return;
    const value = String(screenAudio.bitrate);
    if (![...select.options].some(option => option.value === value)) select.append(new Option(`${screenAudio.bitrate / 1000} kb/s`, value));
    select.value = value;
  }

  function render(pending = false) {
    const modal = element('screenShareSettingsModal'), picker = element('screenNativeCaptureModal');
    const picking = picker && !picker.classList.contains('hidden');
    if (!picking && (!modal || modal.classList.contains('hidden'))) return;
    const surface = picking ? 'picker' : 'settings', share = currentShare();
    const plan = renderQuality(surface);
    renderControl(surface);
    if (share.simple) return;
    setNote('screenContentNote', contentNotes[share.config.content]);
    // Android picks its only encoder per codec, has no presets or CRF, and asks for the sound when sharing.
    for (const node of [element('screenEncoderRow'), element('screenEffortRow'), document.querySelector('input[name=screenRateControl][value=crf]')?.parentElement])
      if (node) node.hidden = share.android;
    setSteps(element('screenBitrateInput'), bitrates, plan.profile.bitrate, megabits(plan.profile.bitrate));
    renderCodecs(plan); renderEncoder(plan); renderSound();
    if (!picking) { renderApplyBar(pending); renderConnection(); renderRedundancy(); }
  }

  function init(apply) {
    if (androidCapture) for (const id of ['screenShareAudioRow', 'screenAllowControlRow']) if (element(id)) element(id).hidden = true;
    document.addEventListener('change', event => {
      const input = event.target.closest?.('[data-media]');
      if (input) {
        delete input.dataset.dragging;
        change(input.dataset.media, input.type === 'checkbox' ? input.checked : input.value, input.closest('#screenNativeCaptureModal') ? 'picker' : 'settings');
        return;
      }
      const protection = event.target.closest?.('[data-redundancy]');
      if (protection) void saveRedundancy(protection.dataset.redundancy, protection.value);
      if (event.target.id === 'screenAudioBitrateSelect') void saveScreenAudio(Number(event.target.value));
    });
    // A drag shows the value under the thumb; it is saved on release.
    document.addEventListener('input', event => {
      const input = event.target.closest?.('input[type=range][data-media]');
      if (!input) return;
      input.dataset.dragging = 'true';
      const value = Number(input.value), plan = surfacePlan('settings').plan, effort = effortValues(plan);
      input.parentElement.removeAttribute('data-automatic');
      const text = { bitrate: () => megabits(bitrates[value]), quality: () => String(value), effort: () => effortText(effort[value], plan.encoder),
        keyFrameIntervalMs: () => gopText(gopSteps[value]), bufferMs: () => `${bufferSteps[value]} ms` }[input.dataset.media]();
      input.parentElement.querySelector('output').textContent = text; input.setAttribute('aria-valuetext', text);
      if (input.dataset.media === 'bitrate') renderHints(plan);
    });
    element('screenEncoderReset')?.addEventListener('click', restoreEncoder);
    element('screenApplyDiscard')?.addEventListener('click', discard);
    element('screenApplyNow')?.addEventListener('click', async () => {
      applying = 'Aplicando…'; onChange();
      const [ok, message] = await apply();
      applying = ''; if (ok) baseline = null;
      QP.setText('screenApplyStatus', message); onChange();
      if (ok) setTimeout(() => { if (element('screenApplyStatus').textContent === message) { QP.setText('screenApplyStatus', ''); onChange(); } }, 4000);
    });
    void loadPreferences();
  }
  async function saveRedundancy(media, value) {
    const previous = redundancy;
    redundancy = { ...redundancy, [media]: value }; renderRedundancy();
    try { redundancy = await post('/api/voice/redundancy', { [media]: value }); void refreshVoice(); }
    catch (error) { redundancy = previous; QP.toast('No se pudo guardar la protección: ' + error.message, 'error'); }
    renderRedundancy();
  }
  async function saveScreenAudio(bitrate) {
    try { screenAudio = await post('/api/voice/screen-share/audio-settings', { bitrate }); }
    catch (error) { QP.toast('No se pudo guardar la calidad del sonido: ' + error.message, 'error'); }
    renderScreenAudio(); renderRedundancy();
  }

  return { initCallSettings: init, renderCallSettings: render, connectionSummary, connectionState, loadCallPreferences: loadPreferences };
};
