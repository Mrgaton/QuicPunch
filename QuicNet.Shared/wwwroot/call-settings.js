// Settings window of the call: what is sent, what is received and the connection of each person.
// Every change is saved at once. While something is being shared, one bar offers to apply it.
// roomState fields: screenShareConfig (written), voiceState, nativeCapabilities, nativeSharing, capturePickerSource,
// codecPreviewTarget, settingsReturnToPicker, activeScreenTargetPeerId, mediaEvidence.
(globalThis.QuicNetMedia ??= {}).createCallSettings = function({
  roomState, androidCapture, captureBounds, planTransmission, planWarnings, bitrates, heights, rates, encodersFor,
  codecReceiverState, codecReception, onChange
}) {
  const { screenCodecDefinitions, encoderHardware, encoderLabel, automaticPreset } = QuicNetMedia.callCodecs;
  const defaults = { codecExplicit: false, encoder: '', encoderPreset: '', preset: 'balanced', rateControl: 'vbr', quality: 23,
    keyFrameIntervalMs: 1000, bufferMs: 50 };
  const contentNotes = {
    auto: 'Se ajusta a tu equipo y a lo que pueden recibir los demás.',
    detail: 'Tamaño original a 30 FPS. Para texto, documentos y código.',
    motion: '1080p a 60 FPS. Para juegos y vídeo.',
    custom: 'Tú decides el tamaño, los FPS y los datos.'
  };
  const rateNotes = {
    cbr: 'Gasta siempre lo mismo, aunque la imagen no se mueva.',
    vbr: 'Gasta menos cuando la imagen está quieta. Recomendado.',
    crf: 'Mantiene la misma calidad y gasta lo que haga falta, sin pasar del máximo.'
  };
  const presetNotes = { speed: 'Rápido', balanced: 'Equilibrado', quality: 'Mejor imagen' };
  const gopSteps = [250, 500, 1000, 1500, 2000, 3000, 4000, 5000];
  const bufferSteps = [16, 25, 33, 50, 75, 100, 150, 200, 250];
  const redundancyNotes = {
    off: () => 'Sin datos extra.', auto: () => 'Solo se activa cuando se pierden paquetes.',
    medium: cost => `Siempre activa. Gasta ${cost(1)} más.`, high: cost => `Siempre activa, aguanta más cortes. Gasta ${cost(2)} más.`
  };
  const number = (value, digits = 1) => value.toLocaleString('es', { maximumFractionDigits: digits });
  const megabits = value => `${number(value / 1e6)} Mb/s`;
  const element = id => document.getElementById(id);
  const controls = key => document.querySelectorAll(`[data-media="${key}"]`);
  const openDetails = new Set();
  let baseline = null, applying = '', codecSignature = '', screenAudio = null, redundancy = null;

  // --- One plan per surface ---
  function surfacePlan(surface) {
    const picking = surface === 'picker' || roomState.settingsReturnToPicker;
    const source = picking ? roomState.capturePickerSource : null;
    const bounds = source?.Width && source?.Height ? { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true } : captureBounds();
    return { bounds, plan: planTransmission(picking ? roomState.codecPreviewTarget : roomState.activeScreenTargetPeerId, bounds) };
  }

  function planText({ encoder, profile }) {
    const codec = screenCodecDefinitions.find(item => item.name === profile.codec)?.label.split(' / ')[0] || profile.codec;
    return [`${profile.width}×${profile.height}`, `${profile.fps} FPS`,
      encoder ? `${codec} con tu ${encoderHardware(encoder) ? 'GPU' : 'CPU'}` : codec, `hasta ${megabits(profile.bitrate)}`].join(' · ');
  }

  function effortText(value) { return presetNotes[value] || value.replace(/^p(?=\d$)/, 'P'); }
  function effortValues(plan) { return plan.presets.length ? plan.presets : ['speed', 'balanced', 'quality']; }

  // --- Changes ---
  function change(key, value, surface) {
    const config = roomState.screenShareConfig, { plan } = surfacePlan(surface);
    if (roomState.nativeSharing && !roomState.settingsReturnToPicker) baseline ??= { ...config };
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
    try { localStorage.setItem('qp_screen_config', JSON.stringify(roomState.screenShareConfig)); }
    catch (error) { QP.toast('No se pudo guardar el ajuste: ' + error.message, 'error'); }
    onChange();
  }

  function restoreEncoder() {
    if (roomState.nativeSharing) baseline ??= { ...roomState.screenShareConfig };
    Object.assign(roomState.screenShareConfig, defaults);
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
    if (!baseline || !roomState.nativeSharing || !active || roomState.settingsReturnToPicker) return false;
    const { plan } = surfacePlan('settings');
    const read = key => active[key[0].toUpperCase() + key.slice(1)] ?? active[key];
    return ['codec', 'width', 'height', 'fps', 'bitrate', 'rateControl', 'keyFrameIntervalMs', 'bufferMs']
      .some(key => read(key) !== undefined && read(key) !== plan.profile[key]) ||
      (!androidCapture && ((read('encoder') || '') !== plan.profile.encoder || (read('encoderPreset') || '') !== plan.profile.encoderPreset ||
        (read('preset') || 'balanced') !== plan.profile.preset || !!read('shareAudio') !== !!roomState.screenShareConfig.shareAudio)) ||
      (plan.profile.rateControl === 'crf' && read('quality') !== plan.profile.quality);
  }

  // --- Controls ---
  function setOptions(select, options, value) {
    if (options.length !== select.options.length || options.some(([key, label], index) => select.options[index].value !== key || select.options[index].text !== label))
      select.replaceChildren(...options.map(([key, label]) => new Option(label, key)));
    if (select.value !== value) select.value = value;
  }
  function nearestStep(steps, value) {
    return steps.reduce((best, step, i) => Math.abs(step - value) < Math.abs(steps[best] - value) ? i : best, 0);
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
    const { bounds, plan } = surfacePlan(surface), config = roomState.screenShareConfig;
    const scope = element(surface === 'picker' ? 'screenCaptureQuality' : 'mediaVideoPanel');
    if (!scope) return plan;
    const field = key => scope.querySelector(`[data-media="${key}"]`);
    const refresh = Math.max(60, bounds?.fps || 0, ...(roomState.nativeCapabilities?.displays || []).map(display => display.RefreshRate || 0));
    // A size that would not shrink the source is the original.
    const shrinks = value => !bounds || value < bounds.height || value * 16 / 9 < bounds.width;
    const original = bounds?.exact ? `Original · ${bounds.width}×${bounds.height}` : 'Original';
    const resolution = bounds?.exact && !shrinks(Number(plan.resolution)) ? 'native' : plan.resolution;
    setOptions(field('resolution'), [['native', original], ...heights.filter(value => String(value) === resolution || shrinks(value))
      .map(value => [String(value), value + 'p'])], resolution);
    setOptions(field('fps'), rates.filter(value => value === plan.profile.fps || value <= (androidCapture ? 60 : refresh))
      .map(value => [String(value), value + ' FPS']), String(plan.profile.fps));
    for (const input of scope.querySelectorAll('[data-media=content]')) input.checked = input.value === config.content;
    const summary = scope.querySelector('[data-plan]');
    if (summary && summary.textContent !== planText(plan)) summary.textContent = planText(plan);
    const reason = config.content === 'auto' && plan.limitedBy.length ? `Ajustado a lo que puede recibir ${plan.limitedBy.map(peer => peer.name).join(', ')}.` : '';
    const warnings = planWarnings(plan), note = scope.querySelector('[data-plan-note]');
    const text = [...warnings, warnings.length ? '' : reason].filter(Boolean).join(' ');
    note.classList.toggle('is-warning', warnings.length > 0);
    if (note.textContent !== text) note.textContent = text;
    return plan;
  }

  function renderCodecs(plan) {
    const host = element('screenCodecOptions'), config = roomState.screenShareConfig;
    const target = roomState.settingsReturnToPicker ? roomState.codecPreviewTarget : null;
    const rows = screenCodecDefinitions.map(({ name, label, note }) => {
      const encoder = encodersFor(name)[0];
      return { name, label, note, own: encoder ? encoderHardware(encoder) ? 'GPU' : 'CPU' : '', peers: codecReceiverState(name, target) };
    });
    const value = config.codecExplicit ? config.codec : 'auto', people = rows.some(row => row.peers.length);
    const chosen = plan.encoder ? `Ahora elige ${rows.find(row => row.name === plan.codec)?.label} con tu ${encoderHardware(plan.encoder) ? 'GPU' : 'CPU'}` : 'Elige el más adecuado para la llamada';
    const signature = JSON.stringify([rows, value, chosen]);
    if (signature === codecSignature) return;
    codecSignature = signature;
    const focused = host.contains(document.activeElement) ? document.activeElement.dataset.focus : '';
    for (const chip of host.querySelectorAll('.codec-chip[aria-expanded]')) openDetails[chip.getAttribute('aria-expanded') === 'true' ? 'add' : 'delete'](chip.dataset.focus);
    const head = QP.el('div', 'codec-head');
    head.setAttribute('aria-hidden', 'true');
    head.append(QP.el('span', '', 'Códec'), QP.el('span', '', 'Tú envías'), QP.el('span', '', people ? 'Ellos reciben' : ''));
    host.replaceChildren(head, codecRow({ name: 'auto', label: 'Automático', note: chosen, own: null }));
    for (const row of rows) host.append(codecRow(row));
    if (focused) host.querySelector(`[data-focus="${focused}"]`)?.focus({ preventScroll: true });

    function codecRow({ name, label, note, own, peers }) {
      const row = QP.el('div', 'codec-row'), option = QP.el('label', 'codec-option'), radio = document.createElement('input');
      Object.assign(radio, { type: 'radio', name: 'screenCodec', value: name, checked: value === name, disabled: own === '' });
      radio.dataset.media = 'codec'; radio.dataset.focus = name;
      const copy = QP.el('span', 'set-copy');
      copy.append(QP.el('strong', '', label), QP.el('small', '', own === '' ? 'Tu equipo no puede codificarlo' : note));
      option.append(radio, copy); row.append(option);
      if (own === null) return row;
      const mine = QP.el('span', 'codec-chip', own || '—');
      mine.dataset.support = own === 'GPU' ? 'all' : 'none';
      mine.title = own === 'GPU' ? 'Tu tarjeta gráfica lo codifica' : own === 'CPU' ? 'Lo codifica tu procesador' : 'No disponible en este equipo';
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

  // Guidance for interactive sharing, never applied to the transmission. Use the same
  // size/FPS reference as the bitrate control, with modest compression allowances.
  function encoderHints(plan, bitrate) {
    const { width, height, fps, codec, rateControl } = plan.profile;
    const allowance = screenCodecDefinitions.find(item => item.name === codec)?.bitrateFactor ?? 1;
    const target = plan.recommendedBitrate * allowance;
    // Keep the green band independent of the thumb. Its endpoints are the
    // selectable rates that meet the same budget limits as the encoder hints.
    const minimum = target * 0.8, maximum = target * 1.5;
    const bitrateRange = [bitrates.findIndex(rate => rate >= minimum), bitrates.findLastIndex(rate => rate <= maximum)];
    if (!plan.encoder) return { bitrate: bitrateRange };
    const budget = bitrate / target;
    const tight = bitrate < minimum, ample = bitrate > maximum;
    const clamp = (n, low, high) => Math.max(low, Math.min(n, high));
    const baseQuality = { hevc: 26, av1: 28 }[codec] || defaults.quality;
    const quality = clamp(Math.round(baseQuality - 4 * Math.log2(budget)), 16, 36);

    // Start from the engine's balanced preset. Prefer speed under high pixel load,
    // and spend spare processing time on compression when bandwidth is scarce.
    const effort = effortValues(plan);
    const balanced = automaticPreset(plan.encoder?.Id, 'balanced', effort);
    const center = balanced ? effort.indexOf(balanced) : Math.floor(effort.length / 2);
    const load = width * height * fps / (1920 * 1080 * (encoderHardware(plan.encoder) ? 60 : 30));
    const first = clamp(center + (load > 1 ? -1 : load <= 0.5 && tight ? 1 : 0), 0, effort.length - 1);
    const last = clamp(first + (load > 2 || ample || effort.length <= 3 ? 0 : 1), first, effort.length - 1);

    // Space full frames further apart on a tight budget. Size the buffer in
    // frame periods, respecting FFmpeg's one-frame minimum and the UI steps.
    const interval = tight ? 1500 : ample ? 500 : 1000;
    const frames = (tight ? 2 : ample ? 1 : 1.5) + (rateControl === 'cbr' ? 0.5 : 0);
    const frameMs = 1000 / fps;
    const buffer = nearestStep(bufferSteps, frames * frameMs);
    return {
      bitrate: bitrateRange,
      quality: [quality - 2, quality + 2],
      effort: androidCapture ? null : [first, last],
      gop: [nearestStep(gopSteps, interval), nearestStep(gopSteps, interval + 500)],
      // FfmpegScreenEncoder omits -bufsize for SVT-AV1 in variable mode.
      buffer: plan.encoder.Id === 'libsvtav1' && rateControl !== 'cbr' ? null :
        [buffer, nearestStep(bufferSteps, (frames + 0.75) * frameMs)]
    };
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
    const hints = encoderHints(plan, bitrate.dataset.dragging ? bitrates[bitrate.value] : plan.profile.bitrate);
    const effort = effortValues(plan);
    showHint('screenBitrateInput', hints.bitrate, index => number(bitrates[index] / 1e6), ' Mb/s');
    showHint('screenQualityInput', hints.quality, String);
    showHint('screenEffortInput', hints.effort, index => effortText(effort[index]));
    showHint('screenGopInput', hints.gop, index => number(gopSteps[index] / 1000, 2), ' s');
    showHint('screenBufferInput', hints.buffer, index => bufferSteps[index], ' ms');
  }

  function renderEncoder(plan) {
    const config = roomState.screenShareConfig, available = encodersFor(plan.codec);
    const select = element('screenEncoderSelect');
    setOptions(select, available.length ? available.map(encoder => [encoder.Id, `${encoderLabel(encoder.Id)} · ${encoderHardware(encoder) ? 'GPU' : 'CPU'}`])
      : [['', 'No disponible']], plan.encoder?.Id || '');
    select.disabled = available.length < 2;
    setSegments('rateControl', plan.profile.rateControl, value => plan.modes.includes(value) ? '' : `${encoderLabel(plan.encoder?.Id)} no ofrece este modo`);
    setNote('screenRateControlNote', rateNotes[plan.profile.rateControl]);
    element('screenQualityRow').hidden = plan.profile.rateControl !== 'crf';
    setRange(element('screenQualityInput'), 1, 51, config.quality, String(config.quality));
    const effort = effortValues(plan), current = plan.preset || config.preset, index = Math.max(0, effort.indexOf(current));
    setRange(element('screenEffortInput'), 0, effort.length - 1, index, effortText(current));
    setSteps(element('screenGopInput'), gopSteps, config.keyFrameIntervalMs, `${number(config.keyFrameIntervalMs / 1000, 2)} s`);
    setSteps(element('screenBufferInput'), bufferSteps, config.bufferMs, `${config.bufferMs} ms`);
    renderHints(plan);
    element('screenEncoderReset').disabled = Object.entries(defaults).every(([key, value]) => key === 'encoder' || config[key] === value);
  }

  function renderSound() {
    const supported = !!roomState.nativeCapabilities?.systemAudioExcludesCall;
    for (const input of controls('shareAudio')) { input.checked = supported && !!roomState.screenShareConfig.shareAudio; input.disabled = !supported; }
    const deaf = (roomState.voiceState.activeCalls || []).filter(call => call.screenAudioSupported === false).map(call => call.peerName);
    const text = !supported ? 'Este sistema todavía no permite compartir el sonido sin incluir la llamada.' :
      deaf.length ? `${deaf.join(', ')} no podrá oírlo hasta que actualice QuicNet.` : 'Tus contactos oyen lo que suena en tu equipo, sin eco de la llamada.';
    for (const note of document.querySelectorAll('[data-sound-note]')) {
      if (note.textContent !== text) note.textContent = text;
      note.classList.toggle('is-warning', supported && deaf.length > 0 && !!roomState.screenShareConfig.shareAudio);
    }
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
  function connectionSummary(network) {
    if (!network) return '';
    return [`${Math.round(network.rttMs)} ms`, network.lossPercent >= 0.1 ? `${number(network.lossPercent)} % de pérdidas` : 'sin pérdidas'].join(' · ');
  }
  function connectionDetail(network) {
    if (!network) return 'Todavía no hay medidas de esta conexión.';
    const active = [network.voiceCopies && 'voz', network.screenAudioCopies && 'sonido', network.videoParity && 'vídeo'].filter(Boolean);
    return [connectionSummary(network), !network.redundancySupported ? 'su versión no admite protección' :
      active.length ? 'protegiendo ' + active.join(', ').replace(/, ([^,]*)$/, ' y $1') : ''].filter(Boolean).join(' · ');
  }

  function renderRedundancy() {
    if (!redundancy?.voice) return;
    const voice = roomState.voiceState.opusBitrate || 96000, sound = screenAudio?.bitrate || 96000;
    const costs = { voice: level => `${Math.round(voice * level / 1000)} kb/s`, screenAudio: level => `${Math.round(sound * level / 1000)} kb/s`,
      video: level => level === 1 ? 'un 13 %' : 'un 25 %' };
    for (const media of Object.keys(costs)) {
      for (const input of document.querySelectorAll(`[data-redundancy="${media}"]`)) input.checked = input.value === redundancy[media];
      setNote(`redundancy-${media}`, redundancyNotes[redundancy[media]](costs[media]));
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
    if (picker && !picker.classList.contains('hidden')) { renderQuality('picker'); renderSound(); }
    if (!modal || modal.classList.contains('hidden')) return;
    const plan = renderQuality('settings');
    setNote('screenContentNote', contentNotes[roomState.screenShareConfig.content]);
    setSteps(element('screenBitrateInput'), bitrates, plan.profile.bitrate, megabits(plan.profile.bitrate));
    renderCodecs(plan); renderEncoder(plan); renderSound(); renderApplyBar(pending); renderConnection(); renderRedundancy();
  }

  function init(apply) {
    // Android picks its only encoder per codec, has no presets or CRF, and asks for the sound when sharing.
    if (androidCapture) for (const node of [...['screenEncoderRow', 'screenEffortRow', 'screenShareAudioRow'].map(element),
      document.querySelector('input[name=screenRateControl][value=crf]')?.parentElement]) if (node) node.hidden = true;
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
      const text = { bitrate: () => megabits(bitrates[value]), quality: () => String(value), effort: () => effortText(effort[value]),
        keyFrameIntervalMs: () => `${number(gopSteps[value] / 1000, 2)} s`, bufferMs: () => `${bufferSteps[value]} ms` }[input.dataset.media]();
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
    try { redundancy = await post('/api/voice/redundancy', { [media]: value }); }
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
