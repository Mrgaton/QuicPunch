// Resolution, frame rate and bitrate of the shared screen, from what the participants can receive.
// roomState fields: screenShareConfig, localVideoKind, settingsReturnToPicker, capturePickerSource,
// mediaEvidencePromise (written), mediaEvidence (written), voiceState, nativeCapabilities, codecPreviewTarget,
// activeScreenTargetPeerId.
(globalThis.QuicNetMedia ??= {}).createScreenQuality = function({
  roomState, captureBounds, androidCapture, screenReception, normalizePeerId, activeCallsList, localScreenAllowed,
  remoteScreenCodecCapabilities, resolvePeerName
}) {
  const { dimensionsForResolution, codecMaskBit, screenCodecDefinitions, encoderHardware, getCodecId, formatOutput,
    getCodecNameFromId } = QuicNetMedia.callCodecs;

  function getScreenProbeProfile() {
    const camera = roomState.localVideoKind === 'camera';
    const resolution = (!camera && document.getElementById('screenResolutionSelect')?.value) || roomState.screenShareConfig.resolution;
    const fps = Number((!camera && document.getElementById('screenFpsSelect')?.value) || roomState.screenShareConfig.fps || 60);
    const bitrate = Number((!camera && document.getElementById('screenBitrateSelect')?.value) || roomState.screenShareConfig.bitrate || 12000000);
    return { ...dimensionsForResolution(qualityBounds('settings'), resolution), fps, bitrate };
  }

  function qualityControls(surface) {
    const prefix = surface === 'picker' ? 'screenCapture' : 'screen';
    return ['Resolution', 'Fps', 'Content'].map(suffix => document.getElementById(prefix + suffix + 'Select'));
  }

  function qualityBounds(surface) {
    const source = surface === 'picker' || roomState.settingsReturnToPicker ? roomState.capturePickerSource : null;
    return source?.Width && source?.Height ? { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true } : captureBounds();
  }

  function fillQualityControls(surface) {
    const [resolution, fps, content] = qualityControls(surface);
    if (!resolution || !fps || !content) return;
    const bounds = qualityBounds(surface);
    const original = bounds?.exact ? `Original · ${bounds.width}×${bounds.height}` : 'Original';
    const heights = [360, 480, 720, 1080, 1440, 2160, 4320].filter(value => !bounds?.exact || value <= Math.max(bounds.width, bounds.height));
    const rates = [15, 24, 30, 60, 90, 120, 144].filter(value => !androidCapture || value <= 60);
    replaceOptions(resolution, [[original, 'native'], ...heights.map(value => [`${value}p`, String(value)])], roomState.screenShareConfig.resolution, 'native');
    replaceOptions(fps, rates.map(value => [`${value} FPS`, String(value)]), roomState.screenShareConfig.fps, '30');
    content.value = roomState.screenShareConfig.content;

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
    Object.assign(roomState.screenShareConfig, { resolution: resolution.value, fps: Number(fps.value), content: content.value });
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
    if (roomState.mediaEvidencePromise) return roomState.mediaEvidencePromise;
    const requested = performance.now();
    roomState.mediaEvidencePromise = QuicNetNativeVideo.refresh().then(snapshot => {
      roomState.mediaEvidence = snapshot;
      for (const peer of snapshot.peers || []) {
        const id = normalizePeerId(peer.peerId);
        if ((screenReception.get(id)?.at || 0) > requested) continue;
        if (peer.reception) screenReception.set(id, { status: peer.reception, at: performance.now() });
        else screenReception.delete(id);
      }
    }).catch(() => {}).finally(() => { roomState.mediaEvidencePromise = null; renderScreenQuality(); });
    return roomState.mediaEvidencePromise;
  }

  function screenQualityParticipants(target, codec, outputGeneration) {
    return (roomState.voiceState.activeCalls?.length ? roomState.voiceState.activeCalls : activeCallsList()).flatMap(call => {
      const id = normalizePeerId(call.peerId);
      if ((target && id !== target) || call.screenShareAllowed === false || localScreenAllowed.get(call.peerId) === false) return [];
      const info = roomState.mediaEvidence?.peers?.find(peer => normalizePeerId(peer.peerId) === id);
      const received = currentReception(id);
      const reception = received?.sample?.generation === outputGeneration ? received : null;
      const verified = received?.verifiedProfiles || info?.verifiedProfiles || [];
      const profiles = [...(info?.capabilities?.profiles || []), ...verified].filter(profile => profile.codecId === codec);
      const reported = remoteScreenCodecCapabilities.get(id);
      const mask = reported?.decoderCodecMask || info?.capabilities?.decoderMask || call.screenDecoderCodecMask;
      const hardware = reported?.decoderHardwarePreferenceMask ?? call.screenDecoderHardwarePreferenceMask;
      const bit = codecMaskBit(codec);
      return [{ name: info?.name || call.peerName || resolvePeerName(id), profiles, reception,
        incompatible: Number(mask) > 0 && !(mask & bit), advertised: !!(mask & bit),
        accelerated: !!(mask & bit) && !!(hardware & bit),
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
    if (roomState.screenShareConfig.codecExplicit) return null;
    const encoders = (roomState.nativeCapabilities?.nativeEncoders || []).filter(encoder => encoder.Available);
    const scores = new Map();
    for (const encoder of encoders) {
      if (scores.has(encoder.Codec)) continue;
      const definition = screenCodecDefinitions.find(codec => codec.name === encoder.Codec);
      if (!definition) continue;
      const receivers = screenQualityParticipants(target, definition.id);
      if (receivers.some(peer => peer.incompatible)) continue;
      scores.set(encoder.Codec, {
        confirmed: receivers.filter(peer => peer.advertised).length,
        accelerated: receivers.filter(peer => peer.accelerated).length
      });
    }
    return encoders.filter(encoder => scores.has(encoder.Codec)).sort((a, b) =>
      scores.get(b.Codec).confirmed - scores.get(a.Codec).confirmed ||
      Number(encoderHardware(b)) - Number(encoderHardware(a)) ||
      scores.get(b.Codec).accelerated - scores.get(a.Codec).accelerated ||
      Number(b.Codec === 'h264') - Number(a.Codec === 'h264'))[0] || null;
  }

  function screenTransmissionConfig(surface, peerId, bounds = qualityBounds(surface)) {
    const config = { ...roomState.screenShareConfig, ...dimensionsForResolution(bounds, roomState.screenShareConfig.resolution) };
    const target = normalizePeerId(peerId);
    const encoder = automaticScreenEncoder(target);
    if (!encoder && !config.codecExplicit) {
      const excluded = screenQualityParticipants(target, getCodecId(config.codec)).filter(peer => peer.incompatible);
      if (excluded.length) throw new Error('No hay un formato de vídeo común con ' +
        excluded.map(peer => peer.name).join(', ') + '. Selecciona otro destinatario o revisa la compatibilidad.');
    }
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
    document.getElementById('screenAutomaticCodec')?.setAttribute('aria-pressed', String(!roomState.screenShareConfig.codecExplicit));
    const output = roomState.voiceState.isScreenSharing ? roomState.voiceState.nativeEncoder || roomState.mediaEvidence?.output : null;
    const outputGeneration = output?.Generation ?? output?.generation;
    const metricsProfile = roomState.mediaEvidence?.output;
    const measured = outputGeneration && outputGeneration === (metricsProfile?.Generation ?? metricsProfile?.generation)
      ? roomState.mediaEvidence.capture?.submittedFps : null;
    const live = formatOutput(output);
    const outputText = live && (Number.isFinite(measured) ? `${live} objetivo · ${Math.round(measured)} FPS enviados` : `${live} objetivo · midiendo el envío…`);
    for (const host of document.querySelectorAll('[data-screen-quality]')) {
      if (!host.firstElementChild) host.append(document.getElementById('screenQualitySummary').content.cloneNode(true));
      const surface = host.dataset.screenQuality;
      const [resolution, fps, content] = qualityControls(surface);
      if (!resolution?.value || !fps?.value) continue;
      const bounds = qualityBounds(surface);
      const target = normalizePeerId(surface === 'picker' || roomState.settingsReturnToPicker ? roomState.codecPreviewTarget : roomState.activeScreenTargetPeerId);
      const encoder = automaticScreenEncoder(target);
      const codec = getCodecId(encoder?.Codec || roomState.screenShareConfig.codec);
      const participants = screenQualityParticipants(target, codec, outputGeneration);
      const selected = { ...dimensionsForResolution(bounds, resolution.value), fps: Number(fps.value) };
      const { recommended, binding } = recommendScreenQuality(surface, bounds, participants);
      const automatic = content.value === 'auto';
      if (surface === 'picker') {
        const bitrate = automatic ? automaticScreenBitrate(roomState.screenShareConfig.bitrate, recommended || { width: 1280, height: 720 }) : roomState.screenShareConfig.bitrate;
        QP.setText('screenCaptureEncodingSummary', `${getCodecNameFromId(codec)} · Hasta ${bitrate / 1000000} Mb/s`);
      }
      const above = !automatic && recommended && (selected.width > recommended.width || selected.height > recommended.height || selected.fps > recommended.fps);
      const summary = host.firstElementChild;
      const set = (selector, value) => {
        const node = summary.querySelector(selector);
        if (node.textContent !== value) node.textContent = value;
      };
      set('[data-quality-selected]', automatic ? 'Automática' : bounds?.exact ? formatOutput(selected) : `${resolution.value === 'native' ? 'Original' : resolution.value + 'p'} · ${selected.fps} FPS`);
      const loading = participants.length && !roomState.mediaEvidence && roomState.mediaEvidencePromise;
      set('[data-quality-recommended]', loading ? 'Cargando capacidades…' : recommended ? formatOutput(recommended) :
        !participants.length ? 'Disponible al añadir destinatarios' : 'Sin perfil común para este códec');
      const confirmed = participants.filter(peer => peer.advertised).length;
      const compatibility = !participants.length || !encoder ? '' :
        confirmed === participants.length ? (confirmed === 1 ? 'Compatible con el destinatario.' : 'Compatible con los ' + confirmed + ' destinatarios.') :
        'Compatibilidad pendiente de confirmar.';
      set('[data-quality-message]', loading ? '' : [
        compatibility,
        automatic && !compatibility ? 'Se aplicará la recomendación al empezar.' : '',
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

  return { renderScreenQuality, fillQualityControls, selectQuality, screenTransmissionConfig, refreshMediaEvidence,
    qualityControls, getScreenProbeProfile };
};
