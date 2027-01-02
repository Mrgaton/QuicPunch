// What the shared screen or camera will send: encoder, size, frame rate and bitrate.
// The settings window, the source picker and the transmission all read the same plan, and it serves both directions:
// `share` is our own screen or the screen of a contact we are asking for (see call-remote-screen.js). Both offer
// config, encoders, heights, rates, android and receivers(target, codecId).
// roomState fields: screenShareConfig, remoteShare, voiceState, nativeCapabilities, mediaEvidence (written),
// mediaEvidencePromise (written).
(globalThis.QuicNetMedia ??= {}).createScreenQuality = function({
  roomState, androidCapture, screenReception, normalizePeerId, activeCallsList, localScreenAllowed,
  remoteScreenCodecCapabilities, resolvePeerName, onEvidence
}) {
  const { dimensionsForResolution, codecMaskBit, screenCodecDefinitions, encoderHardware, getCodecId, automaticPreset } = QuicNetMedia.callCodecs;
  const bitrates = [0.5, 1, 1.5, 2, 3, 4, 5, 6, 8, 10, 12, 15, 18, 20, 25, 30, 40, 50, 60, 80, 100].map(value => value * 1e6);
  const heights = [360, 480, 720, 1080, 1440, 2160, 4320];
  const rates = [15, 24, 30, 60, 90, 120, 144];
  const ordinaryFps = 60;

  // Zero sends a complete picture only when a receiver asks for one.
  const gopSteps = [250, 500, 1000, 1500, 2000, 3000, 4000, 5000, 0];
  const bufferSteps = [16, 25, 33, 50, 75, 100, 150, 200, 250];
  const efforts = ['speed', 'balanced', 'quality'];
  const own = { android: androidCapture, heights, rates, receivers,
    get config() { return roomState.screenShareConfig; },
    get encoders() { return roomState.nativeCapabilities?.nativeEncoders || []; } };
  const currentShare = () => roomState.remoteShare || own;

  function nearestStep(steps, value) {
    return steps.reduce((best, step, i) => Math.abs(step - value) < Math.abs(steps[best] - value) ? i : best, 0);
  }

  // 8 Mb/s for 1080p at 30 FPS in H.264. Larger pictures and higher rates compress better, so the growth is not linear.
  function recommendedBitrate({ width, height, fps }, codec) {
    const factor = screenCodecDefinitions.find(item => item.name === codec)?.bitrateFactor ?? 1;
    return bitrates[nearestStep(bitrates, factor * 8e6 * (width * height / (1920 * 1080)) ** 0.85 * (fps / 30) ** 0.6)];
  }

  function receivers(target, codec) {
    return (roomState.voiceState.activeCalls?.length ? roomState.voiceState.activeCalls : activeCallsList()).flatMap(call => {
      const id = normalizePeerId(call.peerId);
      if ((target && id !== target) || call.screenShareAllowed === false || localScreenAllowed.get(call.peerId) === false) return [];
      const info = roomState.mediaEvidence?.peers?.find(peer => normalizePeerId(peer.peerId) === id);
      const current = screenReception.get(id);
      const reception = current && performance.now() - current.at <= 7000 && current.status.recent !== false ? current.status : null;
      const reported = remoteScreenCodecCapabilities.get(id);
      const decoder = info?.capabilities?.decoders?.find(item => item.codecId === codec);
      const mask = reported?.decoderCodecMask || call.screenDecoderCodecMask || info?.capabilities?.decoderMask;
      const hardware = reported?.decoderHardwarePreferenceMask ?? call.screenDecoderHardwarePreferenceMask ?? info?.capabilities?.hardwareMask;
      const bit = codecMaskBit(codec), known = profile => profile.codecId === codec;
      const advertised = mask ? !!(mask & bit) : !!(decoder?.hardware || decoder?.software);
      const incompatible = mask ? !advertised : decoder?.hardware === false && decoder.software === false;
      return [{ name: info?.name || call.peerName || resolvePeerName(id), loss: call.network?.lossPercent ?? 0,
        displayFps: info?.capabilities?.displayFps || 0, comfortableFps: info?.comfortableFps || 0,
        announced: (info?.capabilities?.profiles || []).filter(known),
        verified: (current?.status.verifiedProfiles || info?.verifiedProfiles || []).filter(known),
        struggling: ['decoding', 'presentation'].includes(reception?.bottleneck), receivedFps: reception?.sample?.ingressFps || 0,
        incompatible, advertised, accelerated: advertised && (hardware == null ? decoder?.hardware === true : !!(hardware & bit)) }];
    });
  }

  function covers(profile, size) {
    return profile.fps >= size.fps && Math.min(profile.width, profile.height) >= Math.min(size.width, size.height) &&
      Math.max(profile.width, profile.height) >= Math.max(size.width, size.height);
  }

  // Playback evidence and announced limits come first. Without them, a decoder is trusted up to an ordinary load.
  // Above 60 the screen that shows it has to refresh that often too, and nobody is assumed to have one.
  function canReceive(peer, size) {
    if (peer.incompatible) return false;
    const fast = size.fps > ordinaryFps;
    if (fast && (peer.comfortableFps && size.fps > peer.comfortableFps || peer.displayFps && size.fps > peer.displayFps + 1)) return false;
    if (peer.verified.some(profile => covers(profile, size))) return true;
    if (fast && !peer.displayFps) return false;
    if (peer.announced.some(profile => covers(profile, size))) return true;
    // Falling behind at 120 says nothing about 60.
    if (peer.announced.length || peer.struggling && (fast || !(peer.receivedFps > ordinaryFps * 1.25))) return false;
    return covers(peer.accelerated ? { width: 1920, height: 1080, fps: fast ? size.fps : ordinaryFps } : peer.advertised
      ? { width: 1920, height: 1080, fps: 30 } : { width: 1280, height: 720, fps: 30 }, size);
  }

  // Measured at 1080p with nothing else running (FfmpegScreenEncoder.Speed.cs), so a game still needs its share.
  const encodes = (encoder, size) => size.fps <= ordinaryFps || encoder?.PixelRate >= size.width * size.height * size.fps * 1.5;

  function automaticEncoder(target, share) {
    const fallback = [];
    let bestGpu = null;
    for (const { name, id, bitrateFactor } of screenCodecDefinitions) {
      const encoder = encodersFor(name, share)[0];
      if (!encoder) continue;
      const peers = share.receivers(target, id);
      if (peers.some(peer => peer.incompatible)) continue;
      const accelerated = peers.filter(peer => peer.accelerated).length;
      // One GPU decoder is enough. Other recipients may use software.
      if (encoderHardware(encoder) && accelerated && (!bestGpu || bitrateFactor < bestGpu.bitrateFactor))
        bestGpu = { encoder, bitrateFactor };
      fallback.push({ encoder, accelerated, confirmed: peers.filter(peer => peer.advertised).length });
    }
    if (bestGpu) return bestGpu.encoder;
    return fallback.sort((a, b) => b.confirmed - a.confirmed ||
      Number(encoderHardware(b.encoder)) - Number(encoderHardware(a.encoder)) ||
      b.accelerated - a.accelerated ||
      Number(b.encoder.Codec === 'h264') - Number(a.encoder.Codec === 'h264'))[0]?.encoder || null;
  }

  function encodersFor(codec, share = currentShare()) {
    return share.encoders.filter(encoder => encoder.Available && encoder.Codec === codec)
      .sort((a, b) => Number(encoderHardware(b)) - Number(encoderHardware(a)));
  }

  function selectedEncoder(target = '', share = own) {
    const { config } = share;
    if (!config.codecExplicit) return automaticEncoder(target, share);
    const available = encodersFor(config.codec, share);
    return available.find(encoder => encoder.Id === config.encoder) || available[0] || null;
  }

  function sizeFor(bounds, resolution, codec) {
    const size = dimensionsForResolution(bounds, resolution);
    const scale = codec === 'h264' ? Math.min(1, 4096 / size.width, 4096 / size.height) : 1;
    return scale === 1 ? size : { width: Math.floor(size.width * scale / 2) * 2, height: Math.floor(size.height * scale / 2) * 2 };
  }

  // Up to 1440p60 when the GPU does the work and everybody is known to follow it; 1080p is trusted to any GPU decoder.
  // More than 60 FPS only when the shared screen, its encoder and the screen of everybody who watches can keep up.
  function automaticQuality(share, bounds, peers, encoder, codec) {
    const gpu = !share.android && !!encoder && encoderHardware(encoder);
    // Displays report 59 or 119 Hz for 59.94 and 119.88.
    const refresh = share.rates.find(rate => Math.abs(rate - bounds?.fps) <= 1) ?? bounds?.fps ?? 60;
    const lossy = peers.filter(peer => peer.loss >= 3);
    const fast = gpu && peers.length > 0 && peers.every(peer => peer.loss < 1);
    const maximum = Math.min(fast ? Math.max(...share.rates) : gpu && !lossy.length ? ordinaryFps : 30, refresh);
    const candidates = ['native', '1440', '1080', '720', '480', '360'].filter(value => value === 'native' || share.heights.includes(Number(value)))
      .flatMap(resolution => [144, 120, 90, 60, 30, 24, 15].filter(fps => fps <= maximum && share.rates.includes(fps))
        .map(fps => ({ ...sizeFor(bounds, resolution, codec), resolution, fps })))
      .filter(size => encodes(encoder, size))
      // A larger picture is worth it only at the full rate.
      .filter(size => fits(size, 1080) || gpu && !lossy.length && size.fps >= Math.min(ordinaryFps, maximum) && fits(size, 1440))
      .sort((a, b) => b.width * b.height - a.width * a.height || b.fps - a.fps || Number(b.resolution === '1080') - Number(a.resolution === '1080'));
    // Not knowing the screen of somebody is no reason to say that they limit the quality.
    const usual = candidates.find(size => fits(size, 1080) && (size.fps <= ordinaryFps || peers.every(peer => peer.displayFps)));
    const chosen = candidates.find(size => peers.every(peer => canReceive(peer, size))) || { resolution: '720', fps: Math.min(30, maximum) };
    const area = size => (size.width || 0) * (size.height || 0);
    const limited = usual && (area(chosen) < area(usual) || area(chosen) === area(usual) && chosen.fps < usual.fps);
    return { resolution: chosen.resolution, fps: chosen.fps, lossy,
      limitedBy: limited ? peers.filter(peer => !canReceive(peer, usual)) : [] };
  }
  function fits(size, height) {
    return Math.min(size.width, size.height) <= height && Math.max(size.width, size.height) <= height * 16 / 9;
  }

  // The recommended stretch of every encoder control. An automatic value is always the first stop of its stretch.
  function encoderAdvice({ encoder, presets, recommendedBitrate: target, profile }, bitrate, share = currentShare()) {
    const { width, height, fps, codec, rateControl } = profile;
    // Keep the bitrate stretch independent of the thumb. Its ends are the
    // selectable rates that meet the same budget limits as the other controls.
    const minimum = target * 0.8, maximum = target * 1.5;
    const bitrateRange = [bitrates.findIndex(rate => rate >= minimum), bitrates.findLastIndex(rate => rate <= maximum)];
    if (!encoder) return { bitrate: bitrateRange };
    const tight = bitrate < minimum, ample = bitrate > maximum;
    const clamp = (n, low, high) => Math.max(low, Math.min(n, high));
    const quality = clamp(Math.round(({ hevc: 26, av1: 28 }[codec] || 23) - 4 * Math.log2(bitrate / target)), 16, 36);

    // Start from the engine's balanced preset. Prefer speed under high pixel load,
    // and spend spare processing time on compression when bandwidth is scarce.
    const steps = presets.length ? presets : efforts;
    const balanced = automaticPreset(encoder.Id, 'balanced', steps);
    const center = balanced ? steps.indexOf(balanced) : Math.floor(steps.length / 2);
    const load = width * height * fps / (1920 * 1080 * (encoderHardware(encoder) ? 60 : 30));
    const first = clamp(center + (load > 1 ? -1 : load <= 0.5 && tight ? 1 : 0), 0, steps.length - 1);
    const last = clamp(first + (load > 2 || ample || steps.length <= 3 ? 0 : 1), first, steps.length - 1);

    // A periodic full frame has to fit in the buffer, so it looks worse than the still image it replaces and the
    // picture blurs at every interval. Encoders that answer requests never need one; the others get room for it.
    const onDemand = share.android || /^(h264|hevc)_(nvenc|mf|mediacodec)$/.test(encoder.Id);
    const gop = onDemand ? [gopSteps.indexOf(0), gopSteps.indexOf(0)] : [nearestStep(gopSteps, tight ? 3000 : 2000), nearestStep(gopSteps, tight ? 4000 : 3000)];
    const buffer = onDemand ? [nearestStep(bufferSteps, tight ? 150 : 100), nearestStep(bufferSteps, tight ? 200 : 150)]
      : [nearestStep(bufferSteps, 200), nearestStep(bufferSteps, 250)];
    return {
      bitrate: bitrateRange, quality: [quality - 2, quality + 2], effort: share.android ? null : [first, last], gop,
      // FfmpegScreenEncoder omits -bufsize for SVT-AV1 in variable mode.
      buffer: encoder.Id === 'libsvtav1' && rateControl !== 'cbr' ? null : buffer,
      automatic: { quality, effort: share.android ? '' : steps[first], keyFrameIntervalMs: gopSteps[gop[0]], bufferMs: bufferSteps[buffer[0]] }
    };
  }

  // Quality, effort, key frames and buffer are automatic while they are null in the config.
  function planTransmission(peerId, bounds, share = currentShare()) {
    const { config } = share, target = normalizePeerId(peerId);
    const encoder = selectedEncoder(target, share), codec = encoder?.Codec || config.codec;
    const peers = share.receivers(target, getCodecId(codec));
    const quality = config.content === 'auto' ? automaticQuality(share, bounds, peers, encoder, codec) :
      config.content === 'detail' ? { resolution: 'native', fps: 30 } :
      config.content === 'motion' ? { resolution: '1080', fps: 60 } : { resolution: String(config.resolution), fps: Number(config.fps) };
    if (share.android) quality.fps = Math.min(ordinaryFps, quality.fps);
    const size = sizeFor(bounds, quality.resolution, codec);
    const recommended = recommendedBitrate({ ...size, fps: quality.fps }, codec);
    const bitrate = config.content === 'custom' && config.bitrateExplicit ? config.bitrate : recommended;
    const modes = encoder?.RateControls || ['cbr', 'vbr'], presets = encoder?.Presets || [];
    const rateControl = modes.includes(config.rateControl) || !modes.length ? config.rateControl : modes.includes('vbr') ? 'vbr' : modes[0];
    const automatic = encoderAdvice({ encoder, presets, recommendedBitrate: recommended,
      profile: { ...size, fps: quality.fps, codec, rateControl } }, bitrate, share).automatic || {};
    const effort = presets.includes(config.encoderPreset) ? config.encoderPreset :
      (presets.length ? automaticPreset(encoder.Id, config.preset, presets) : config.preset) || automatic.effort || '';
    return {
      encoder, codec, peers, modes, presets, preset: effort, resolution: quality.resolution,
      limitedBy: quality.limitedBy || [], lossy: quality.lossy || [], recommendedBitrate: recommended,
      profile: { ...size, fps: quality.fps, codec, encoder: encoder?.Id || config.encoder || 'auto',
        automaticFps: config.content === 'auto', encoderPreset: presets.length ? effort : '', preset: presets.length ? config.preset || 'balanced' : effort || 'balanced', bitrate, rateControl,
        quality: config.quality ?? automatic.quality ?? 23, keyFrameIntervalMs: config.keyFrameIntervalMs ?? automatic.keyFrameIntervalMs ?? 2000,
        bufferMs: config.bufferMs ?? automatic.bufferMs ?? 100 }
    };
  }

  // What we send never depends on the screen being asked for at that moment.
  function screenTransmission(peerId, bounds) {
    const plan = planTransmission(peerId, bounds, own);
    if (!plan.encoder && !roomState.screenShareConfig.codecExplicit) {
      const excluded = plan.peers.filter(peer => peer.incompatible);
      if (excluded.length) throw new Error('No hay un formato de vídeo común con ' + excluded.map(peer => peer.name).join(', ') + '.');
    }
    return plan.profile;
  }

  // A camera chooses its own mode, so the automatic qualities ask for an ordinary webcam picture.
  function cameraTransmission(bounds) {
    const plan = planTransmission(null, bounds || { width: 1920, height: 1080 }, own);
    const manual = roomState.screenShareConfig.content === 'custom';
    return manual ? { ...plan.profile, fps: Math.min(60, plan.profile.fps) }
      : { ...plan.profile, width: 1920, height: 1080, fps: 60, bitrate: 8e6 };
  }

  function planWarnings({ codec, peers, profile }) {
    const label = screenCodecDefinitions.find(item => item.name === codec)?.label || codec;
    const names = list => list.map(peer => peer.name).join(', ');
    const demanding = profile.width * profile.height * profile.fps > 1920 * 1080 * 60;
    const excluded = peers.filter(peer => peer.incompatible), late = peers.filter(peer => peer.struggling);
    const software = demanding ? peers.filter(peer => peer.advertised && !peer.accelerated && !peer.struggling) : [];
    return [excluded.length && `${names(excluded)} no puede reproducir ${label}: no verá el vídeo.`,
      late.length && `${names(late)} no llega a reproducir todos los fotogramas. Baja los FPS o la resolución.`,
      software.length && `${names(software)} lo reproducirá con la CPU y puede verlo a tirones.`].filter(Boolean);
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
    }).catch(() => {}).finally(() => { roomState.mediaEvidencePromise = null; onEvidence(); });
    return roomState.mediaEvidencePromise;
  }

  return { bitrates, gopSteps, bufferSteps, efforts, nearestStep, currentShare, planTransmission, planWarnings, encoderAdvice,
    screenTransmission, cameraTransmission, encodersFor, selectedEncoder, refreshMediaEvidence };
};
