// The screen of a contact: asking for it, and changing what it is sending us. The dialogs are the ones for our own screen;
// this module only describes the other computer as a `share` (see call-screen-quality.js) and sends it the result.
// roomState fields: remoteShare (written), voiceState.
(globalThis.QuicNetMedia ??= {}).createRemoteScreen = function({
  roomState, normalizePeerId, resolvePeerName, openPicker, planTransmission, requestScreen
}) {
  const { shareDefaults, screenCodecDefinitions, codecMaskBit, encoderCodec, getCodecId } = QuicNetMedia.callCodecs;
  const configKey = 'qp_remote_screen_config';

  const command = (peerId, action, extra = {}) => QP.api('/api/voice/screen-share/remote', { method: 'POST',
    headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ peerId, action, ...extra }) });

  // --- What the other computer offers ---
  // Only the sender knows our role. Older senders and individual settings grants do not confirm administrator access.
  const canManage = caps => caps?.Sharing === true && caps.CanConfigure === true && caps.AdministersScreen === true;
  const canStart = caps => !caps.Sharing && caps.CanStart && caps.CanConfigure && caps.Backend === 'native' && caps.Displays?.length > 0 && caps.Codecs?.length > 0;

  async function remoteScreenState(peerId) {
    const reply = await command(peerId, 'capabilities').catch(() => null);
    const caps = reply?.Success ? reply.Capabilities : null;
    return { manageable: canManage(caps), controlIssue: controlIssue(caps, peerId) };
  }

  // Empty when a request can be made, which includes senders that do not report it.
  function controlIssue(caps, peerId) {
    const name = resolvePeerName(peerId);
    return { disabled: `${name} no permite que controlen su pantalla.`,
      accessibility: `${name} tiene que activar el permiso de accesibilidad de QuicNet en su móvil.`,
      source: `${name} comparte una ventana o una aplicación. Solo se puede controlar una pantalla entera.`,
      platform: `El equipo de ${name} no admite el control remoto.` }[caps?.ControlIssue] || '';
  }

  function validate(caps) {
    const integers = (list, low, high) => Array.isArray(list) && list.length <= 16 && list.every(value => Number.isInteger(value) && value >= low && value <= high);
    const texts = (list, count, length) => Array.isArray(list) && list.length <= count && list.every(value => typeof value === 'string' && value.length <= length);
    const displays = caps.Displays ?? [];
    if (caps.Version !== 1 || !texts(caps.Codecs, 4, 8) || caps.Codecs.some(codec => !getCodecId(codec)) || !texts(caps.Encoders, 32, 64) ||
        !texts(caps.RateControls, 4, 8) || !integers(caps.Heights, 128, 4320) || !integers(caps.FrameRates, 5, 144) || !caps.Heights.length || !caps.FrameRates.length ||
        !Array.isArray(displays) || displays.length > 17 || displays.some(item => !item || typeof item.Id !== 'string' || item.Id.length > 256 ||
          typeof item.Name !== 'string' || item.Name.length > 128 || item.Id !== 'desktop' && !item.Id.startsWith('display:')) ||
        !Number.isInteger(caps.MinQuality) || !Number.isInteger(caps.MaxQuality) || caps.MinQuality < 0 || caps.MaxQuality > 51 || caps.MaxQuality < caps.MinQuality ||
        !(caps.MinBitrate >= 500000) || !(caps.MaxBitrate <= 100000000) || caps.MaxBitrate < caps.MinBitrate || !caps.Current)
      throw new Error('El otro equipo ha enviado opciones que no son válidas.');
  }

  // --- The share ---
  const constantQuality = id => id.endsWith('_nvenc') || ['libx264', 'libx265'].includes(id);

  function describe(peerId, caps, config) {
    // Senders from before the separate quality mode call it VBR.
    const legacy = !caps.RateControls.includes('crf');
    const modes = id => legacy ? constantQuality(id) ? ['cbr', 'crf'] : ['cbr'] : caps.RateControls.filter(mode => mode !== 'crf' || constantQuality(id));
    const encoders = caps.Backend === 'native' ? caps.Encoders.filter(id => id !== 'auto').map(id => ({ Id: id, Codec: encoderCodec(id), Available: true, RateControls: modes(id) }))
      : caps.Codecs.map(codec => ({ Id: 'auto', Codec: codec, Available: true, Hardware: true }));
    const local = QuicNetNativeVideo.snapshot.local, call = roomState.voiceState.activeCalls?.find(item => normalizePeerId(item.peerId) === normalizePeerId(peerId));
    const others = (Array.isArray(caps.Receivers) ? caps.Receivers.slice(0, 32) : []).filter(item => item && typeof item.Name === 'string' && item.IsRequester !== true);
    const support = (mask, id) => Number.isInteger(mask) ? !!(mask & codecMaskBit(id)) : null;
    const reception = codec => {
      const id = getCodecId(codec), own = local.decoders?.find(decoder => decoder.codecId === id);
      return [{ name: 'Este dispositivo', hardware: own?.hardware ?? null, software: own?.software ?? null, own: true },
        ...others.map(item => ({ name: item.Name.slice(0, 64), hardware: support(item.HardwareMask, id), software: support(item.SoftwareMask, id) }))];
    };
    const { Width: width, Height: height } = caps.Current;
    const scale = Math.max(1, Math.min(3840 / width, 2160 / height));
    return { remote: true, live: caps.Sharing === true, peerId, name: resolvePeerName(peerId), caps, legacy, config, encoders, android: false,
      heights: caps.Heights, rates: caps.FrameRates, controlIssue: controlIssue(caps, peerId), reception,
      // The size of a window or of a screen that is not listed is unknown: only its shape is.
      bounds: { width: width * scale, height: height * scale, exact: false, estimated: true },
      receivers: (_target, id) => reception(screenCodecDefinitions.find(item => item.id === id)?.name).map(person => ({
        name: person.name, loss: person.own ? call?.network?.lossPercent ?? 0 : 0, verified: [], struggling: false,
        announced: person.own ? (local.profiles || []).filter(profile => profile.codecId === id) : [],
        incompatible: person.hardware === false && person.software === false,
        advertised: !!(person.hardware || person.software), accelerated: person.hardware === true })) };
  }

  const boundsOf = (share, source) => source?.Width && source?.Height
    ? { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true } : share.bounds;

  // The sender takes a 16:9 box and keeps the shape of the screen inside it.
  function settingsFor(share, source) {
    const { caps } = share, bounds = boundsOf(share, source), { profile, resolution } = planTransmission(share.peerId, bounds, share);
    const heights = caps.Heights.filter(height => profile.codec !== 'h264' || height <= 2160).sort((a, b) => a - b);
    const covering = bounds.estimated && resolution === 'native' ? null : heights.find(height => height >= profile.height && height * 16 / 9 >= profile.width);
    const height = covering ?? heights.at(-1), within = (value, low, high) => Math.max(low, Math.min(high, value));
    return { ...caps.Current, Codec: profile.codec, Width: height * 16 / 9, Height: height, Fps: profile.fps,
      Bitrate: within(profile.bitrate, caps.MinBitrate, caps.MaxBitrate), Encoder: profile.encoder, Preset: profile.preset,
      RateControl: share.legacy && profile.rateControl === 'crf' ? 'vbr' : profile.rateControl,
      Quality: within(profile.quality, caps.MinQuality, caps.MaxQuality),
      KeyFrameIntervalMs: within(profile.keyFrameIntervalMs, caps.MinKeyFrameIntervalMs ?? 250, caps.MaxKeyFrameIntervalMs ?? 5000),
      BufferMs: within(profile.bufferMs, caps.MinBufferMs ?? 16, caps.MaxBufferMs ?? 250), Source: source?.Id ?? null };
  }

  // What we ask for is remembered, apart from what we send.
  function savedConfig() {
    const saved = QuicNetMedia.callChoices.read(configKey), config = { ...shareDefaults, control: false };
    if (saved?.version === shareDefaults.version) for (const key of Object.keys(config)) if (saved[key] != null) config[key] = saved[key];
    return config;
  }

  // A transmission in progress may have been chosen by somebody else: the dialog then shows what it is sending.
  function currentConfig(share, source) {
    const { Current: current } = share.caps, wanted = settingsFor(share, source), height = share.caps.HeightLimit ?? current.Height;
    if (['Codec', 'Encoder', 'Fps', 'Bitrate', 'RateControl', 'KeyFrameIntervalMs', 'BufferMs'].every(key => wanted[key] === current[key]) && wanted.Height === height)
      return share.config;
    return { ...share.config, content: 'custom', resolution: String(height), fps: current.Fps, bitrate: current.Bitrate, bitrateExplicit: true,
      codec: current.Codec, codecExplicit: true, encoder: current.Encoder, encoderPreset: '', preset: current.Preset ?? null,
      rateControl: share.legacy && current.RateControl === 'vbr' ? 'crf' : current.RateControl ?? 'vbr', quality: current.Quality ?? null,
      keyFrameIntervalMs: current.KeyFrameIntervalMs ?? null, bufferMs: current.BufferMs ?? null };
  }

  // --- The dialog ---
  async function openRemoteScreen(peerId, { live = false, resumeControl = false } = {}) {
    if (roomState.remoteShare) return;
    if (!await QP.adminGuard.ensure(peerId) || roomState.remoteShare) return;
    const name = resolvePeerName(peerId);
    // Until its computer answers there is nothing to choose.
    const waiting = { remote: true, simple: true, peerId, name, config: savedConfig(), encoders: [], heights: [], rates: [], receivers: () => [], reception: () => [], controlIssue: '' };
    roomState.remoteShare = waiting;
    let configured = false;

    async function getSources() {
      const reply = await command(peerId, 'capabilities').catch(() => null);
      const caps = reply?.Success ? reply.Capabilities : null;
      if (!caps || !canStart(caps) && !canManage(caps)) {
        roomState.remoteShare = { ...waiting, config: roomState.remoteShare?.config ?? waiting.config, controlIssue: controlIssue(caps, peerId) };
        const own = !caps?.CanStart || caps.Backend !== 'native';
        return { sources: [], message: own ? `${name} elegirá qué pantalla compartir y la calidad en su dispositivo.`
          : `Tienes permiso para ver la pantalla de ${name}: se mostrará su escritorio completo.` };
      }
      validate(caps);
      const share = describe(peerId, caps, roomState.remoteShare?.config ?? waiting.config);
      const sources = (caps.Displays ?? []).map(({ Id, Name, Width, Height, RefreshRate }) => ({ Id, Name, Width, Height, RefreshRate, Kind: 'display' }));
      if (share.live && !configured) share.config = currentConfig(share, sources.find(source => source.Id === caps.Current.Source));
      configured = true;
      roomState.remoteShare = share;
      return { sources, initial: share.live ? caps.Current.Source : sources.some(source => source.Id === share.config.source) ? share.config.source : null,
        message: sources.length ? '' : `${name} comparte lo que ha elegido en su equipo. Puedes cambiar la calidad.` };
    }

    async function send(id) {
      const share = roomState.remoteShare, control = !share.live && share.config.control && !share.controlIssue;
      if (share.simple) {
        void (control ? globalThis.QuicNetRemoteInput?.requestWithCapture(peerId) : requestScreen(peerId));
        return;
      }
      const source = share.caps.Displays?.find(item => item.Id === id);
      const reply = await command(peerId, share.live ? 'configure' : control ? 'start-control' : 'start', { revision: share.caps.Revision, settings: settingsFor(share, source) });
      if (reply.Code === 'Conflict') return { retry: `Las opciones de ${name} han cambiado. Revísalas y vuelve a intentarlo.` };
      if (!reply.Success) throw new Error(reply.Error || reply.Code);
      if (id && share.config.source !== id) { share.config.source = id; QuicNetMedia.callChoices.write(configKey, share.config); }
      return { control };
    }

    let done = null;
    try {
      const choice = await openPicker({
        title: live ? `Lo que te envía ${name}` : `¿Qué quieres ver de ${name}?`, action: live ? 'Aplicar' : 'Pedir pantalla', busy: live ? 'Aplicando…' : 'Pidiendo…',
        waiting: `Consultando el equipo de ${name}…`, previews: false, getSources,
        onStart: async id => { done = await send(id) ?? {}; return done.retry; }
      });
      if (choice === 'cancel' || !done) return;
    } finally { roomState.remoteShare = null; }
    if (live) QP.toast('Cambios aplicados', 'success');
    if ((done.control || live && resumeControl) && !document.hidden && document.body.dataset.page === 'voice')
      await globalThis.QuicNetRemoteInput?.requestCurrent(peerId);
  }

  return { openRemoteScreen, remoteScreenState };
};
