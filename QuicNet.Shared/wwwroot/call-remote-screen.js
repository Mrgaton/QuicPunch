// The screen of a contact: asking for it, and changing what it is sending us. The dialogs are the ones for our own screen;
// this module only describes the other computer as a `share` (see call-screen-quality.js) and sends it the result.
// roomState fields: remoteShare (written), voiceState.
(globalThis.QuicNetMedia ??= {}).createRemoteScreen = function({
  roomState, normalizePeerId, resolvePeerName, openPicker, planTransmission, requestScreen
}) {
  const { shareDefaults, screenCodecDefinitions, codecMaskBit, encoderCodec, getCodecId } = QuicNetMedia.callCodecs;
  const configKey = 'qp_remote_screen_config';

  const command = (peerId, action, extra = {}) => QP.api('/api/voice/screen-share/remote', { method: 'POST',
    headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ peerId, action, ...extra }),
    // A question is answered at once or not at all. Left open, a few of them take every connection of the page with the application.
    signal: action === 'capabilities' ? AbortSignal.timeout(12000) : undefined });

  // The menu, the bar and the dialog ask at the same time: they share one question to each computer.
  const questions = new Map();
  function askCapabilities(peerId) {
    const id = normalizePeerId(peerId), pending = questions.get(id);
    if (pending) return pending;
    const question = command(peerId, 'capabilities').then(reply => reply?.Success ? reply.Capabilities : null, () => null)
      .finally(() => { if (questions.get(id) === question) questions.delete(id); });
    questions.set(id, question);
    return question;
  }
  // Whatever was asked before a change describes the previous state.
  async function change(peerId, action, extra) {
    const id = normalizePeerId(peerId);
    questions.delete(id);
    try { return await command(peerId, action, extra); } finally { questions.delete(id); }
  }

  // --- What the other computer offers ---
  // Only the sender knows what we may do there. Older senders and partial grants do not confirm full access.
  const canManage = caps => caps?.Sharing === true && caps.CanConfigure === true && caps.AdministersScreen === true;
  const canStart = caps => !caps.Sharing && caps.CanStart && caps.CanConfigure && ['native', 'platform'].includes(caps.Backend) && caps.Displays?.length > 0 && caps.Codecs?.length > 0;
  // A phone or headset: it has one screen and one encoder per codec. Versions that offer no rate modes cannot be changed from here.
  const onDevice = caps => caps.Backend === 'platform';
  const fixedOnDevice = caps => onDevice(caps) && !caps.RateControls?.length;

  // --- A screen with the shape of this device ---
  // The other computer moves its desktop there and turns its monitors off meanwhile. It answers with the closest shape it has.
  const isVirtual = id => typeof id === 'string' && id.startsWith('virtual:');
  function deviceScreen() {
    // On a phone the page is what there is to fill; on a computer, its window can grow to the whole screen.
    const own = matchMedia('(pointer: coarse)').matches ? { width: innerWidth, height: innerHeight } : screen;
    const short = 1080, ratio = Math.min(2.39, Math.max(own.width, own.height) / Math.max(1, Math.min(own.width, own.height)));
    const long = Math.round(short * ratio / 4) * 4;
    return own.width > own.height ? `virtual:${long}x${short}` : `virtual:${short}x${long}`;
  }
  function virtualSource(id = deviceScreen()) {
    const [Width, Height] = id.slice('virtual:'.length).split('x').map(Number);
    return { Id: id, Name: 'Adaptada a este dispositivo', Width, Height, Kind: 'display' };
  }

  async function installVirtualScreen(peerId) {
    const reply = await change(peerId, 'install-virtual-screen');
    if (!reply.Success) throw new Error(reply.Error || reply.Code);
  }

  async function remoteScreenState(peerId) {
    const caps = await askCapabilities(peerId);
    let screens = null;
    if (canManage(caps) && caps.Displays?.length > 1) {
      try {
        validate(caps);
        const current = caps.Current.Source, virtual = caps.VirtualScreen ?? null;
        const monitors = caps.Displays.filter(item => item.Id !== 'desktop');
        // With a single monitor, that one and the whole desktop are the same.
        const displays = monitors.length > 1 ? caps.Displays
          : [{ ...(monitors.some(item => item.Id === current) ? monitors[0] : { ...monitors[0], Id: 'desktop' }), Name: 'Pantalla del equipo' }];
        if (virtual) screens = { displays: [...displays, isVirtual(current) ? virtualSource(current) : virtualSource()], current, virtual };
        else if (monitors.length > 1) screens = { displays, current, virtual };
      } catch { /* The full picker reports invalid capabilities. */ }
    }
    return { manageIssue: manageIssue(caps, peerId), controlIssue: controlIssue(caps, peerId), screens };
  }

  // Empty when its quality can be changed from here.
  function manageIssue(caps, peerId) {
    const name = resolvePeerName(peerId);
    return canManage(caps) ? '' : !caps ? `El equipo de ${name} no ha respondido. Puede que tenga una versión anterior de QuicNet.`
      : fixedOnDevice(caps) ? `${name} tiene una versión anterior en su móvil: la calidad solo se puede cambiar allí.`
      : !caps.Sharing ? `${name} ya no comparte su pantalla contigo.`
      : QP.adminGuard.locked(peerId) ? 'Se abre con tu código.'
      : `${name} no te permite cambiar lo que envía. Puede hacerlo en los permisos de tu contacto, con «Ajustar la transmisión».`;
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
        ![undefined, null, 'ready', 'missing', 'asking'].includes(caps.VirtualScreen) ||
        caps.EncoderPresets != null && (typeof caps.EncoderPresets !== 'object' || Object.keys(caps.EncoderPresets).length > 32 ||
          !Object.values(caps.EncoderPresets).every(list => texts(list, 16, 16))) ||
        !(caps.MinBitrate >= 500000) || !(caps.MaxBitrate <= 100000000) || caps.MaxBitrate < caps.MinBitrate || !caps.Current)
      throw new Error('El otro equipo ha enviado opciones que no son válidas.');
  }

  // --- The share ---
  const constantQuality = id => id.endsWith('_nvenc') || ['libx264', 'libx265'].includes(id);

  function describe(peerId, caps, config) {
    // Senders from before the separate quality mode call it VBR.
    const legacy = !onDevice(caps) && !caps.RateControls.includes('crf');
    const modes = id => legacy ? constantQuality(id) ? ['cbr', 'crf'] : ['cbr'] : caps.RateControls.filter(mode => mode !== 'crf' || constantQuality(id));
    const encoders = caps.Backend === 'native' ? caps.Encoders.filter(id => id !== 'auto').map(id => ({ Id: id, Codec: encoderCodec(id), Available: true, RateControls: modes(id),
        // Older senders only take three levels.
        Presets: caps.EncoderPresets?.[id] ?? [], PixelRate: Number(caps.EncoderPixelRates?.[id]) || 0 }))
      : caps.Codecs.map(codec => ({ Id: 'auto', Codec: codec, Available: true, Hardware: true }));
    const local = QuicNetNativeVideo.snapshot.local, call = roomState.voiceState.activeCalls?.find(item => normalizePeerId(item.peerId) === normalizePeerId(peerId));
    const ours = Array.isArray(caps.Receivers) ? caps.Receivers.find(item => item?.IsRequester === true) : null;
    const others = (Array.isArray(caps.Receivers) ? caps.Receivers.slice(0, 32) : []).filter(item => item && typeof item.Name === 'string' && item.IsRequester !== true);
    const support = (mask, id) => Number.isInteger(mask) ? !!(mask & codecMaskBit(id)) : null;
    const reception = codec => {
      const id = getCodecId(codec), own = local.decoders?.find(decoder => decoder.codecId === id);
      const fps = value => Number.isInteger(value) && value > 0 ? value : 0;
      return [{ name: 'Este dispositivo', hardware: own?.hardware ?? null, software: own?.software ?? null, own: true, displayFps: fps(local.displayFps),
        comfortableFps: fps(ours?.MaxFps) },
        ...others.map(item => ({ name: item.Name.slice(0, 64), displayFps: fps(item.MaxFps), hardware: support(item.HardwareMask, id), software: support(item.SoftwareMask, id) }))];
    };
    let { Width: width, Height: height } = caps.Current;
    // A phone turns the chosen box to match how it is held, so its long side counts as the width.
    if (onDevice(caps) || isVirtual(caps.Current.Source)) [width, height] = [Math.max(width, height), Math.min(width, height)];
    const scale = Math.max(1, Math.min(3840 / width, 2160 / height));
    return { remote: true, live: caps.Sharing === true, peerId, name: resolvePeerName(peerId), caps, legacy, config, encoders, android: onDevice(caps),
      heights: caps.Heights, rates: caps.FrameRates, controlIssue: controlIssue(caps, peerId), reception,
      // The size of a window or of a screen that is not listed is unknown: only its shape is.
      bounds: { width: width * scale, height: height * scale, exact: false, estimated: true },
      receivers: (_target, id) => reception(screenCodecDefinitions.find(item => item.id === id)?.name).map(person => ({
        name: person.name, loss: person.own ? call?.network?.lossPercent ?? 0 : 0, verified: [], struggling: false,
        displayFps: person.displayFps, comfortableFps: person.comfortableFps ?? 0,
        announced: person.own ? (local.profiles || []).filter(profile => profile.codecId === id) : [],
        incompatible: person.hardware === false && person.software === false,
        advertised: !!(person.hardware || person.software), accelerated: person.hardware === true })) };
  }

  // An upright screen turns the box, so its long side counts as the width.
  const boundsOf = (share, source) => !source?.Width || !source?.Height ? share.bounds : isVirtual(source.Id)
    ? { width: Math.max(source.Width, source.Height), height: Math.min(source.Width, source.Height), fps: source.RefreshRate, exact: true }
    : { width: source.Width, height: source.Height, fps: source.RefreshRate, exact: true };

  // The sender takes a 16:9 box and keeps the shape of the screen inside it.
  function settingsFor(share, source) {
    const { caps } = share, bounds = boundsOf(share, source), { profile, resolution } = planTransmission(share.peerId, bounds, share);
    const heights = caps.Heights.filter(height => profile.codec !== 'h264' || height <= 2160).sort((a, b) => a - b);
    const covering = bounds.estimated && resolution === 'native' ? null : heights.find(height => height >= profile.height && height * 16 / 9 >= profile.width);
    const height = covering ?? heights.at(-1), within = (value, low, high) => Math.max(low, Math.min(high, value));
    return { ...caps.Current, Codec: profile.codec, Width: height * 16 / 9, Height: height, Fps: profile.fps, AutomaticFps: profile.automaticFps,
      Bitrate: within(profile.bitrate, caps.MinBitrate, caps.MaxBitrate), Encoder: profile.encoder, Preset: profile.preset,
      ...(caps.EncoderPresets ? { EncoderPreset: profile.encoderPreset || null } : {}),
      RateControl: share.legacy && profile.rateControl === 'crf' ? 'vbr' : profile.rateControl,
      Quality: within(profile.quality, caps.MinQuality, caps.MaxQuality),
      // Senders from before the frames on demand need an interval.
      KeyFrameIntervalMs: profile.keyFrameIntervalMs === 0 ? caps.MinKeyFrameIntervalMs === 0 ? 0 : 2000
        : within(profile.keyFrameIntervalMs, 250, caps.MaxKeyFrameIntervalMs ?? 5000),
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
    if (['Codec', 'Encoder', 'Fps', 'Bitrate', 'RateControl', 'KeyFrameIntervalMs', 'BufferMs', ...(share.caps.EncoderPresets ? ['EncoderPreset'] : ['Preset'])].every(key => wanted[key] === current[key]) && wanted.Height === height)
      return share.config;
    return { ...share.config, content: 'custom', resolution: String(height), fps: current.Fps, bitrate: current.Bitrate, bitrateExplicit: true,
      codec: current.Codec, codecExplicit: true, encoder: current.Encoder, encoderPreset: current.EncoderPreset ?? '', preset: current.Preset ?? null,
      rateControl: share.legacy && current.RateControl === 'vbr' ? 'crf' : current.RateControl ?? 'vbr', quality: current.Quality ?? null,
      keyFrameIntervalMs: current.KeyFrameIntervalMs ?? null, bufferMs: current.BufferMs ?? null };
  }

  // --- The dialog ---
  let opening = false;
  async function openRemoteScreen(peerId, { live = false, resumeControl = false, switchTo = null } = {}) {
    if (roomState.remoteShare) return;
    if (!await QP.adminGuard.ensure(peerId, 'screen.view') || roomState.remoteShare) return;
    const name = resolvePeerName(peerId);
    let known = null;
    if (live && !switchTo) {
      // A second click while it answers would only ask again.
      if (opening) return;
      opening = true;
      const slow = setTimeout(() => QP.toast(`Consultando el equipo de ${name}…`), 600);
      try { known = await askCapabilities(peerId); } finally { clearTimeout(slow); opening = false; }
      if (roomState.remoteShare) return;
      // Nothing of the dialog would work: say why instead of opening it.
      const issue = manageIssue(known, peerId);
      if (issue) { QP.toast(issue, 'warning'); return; }
    }
    // Until its computer answers there is nothing to choose.
    const waiting = { remote: true, simple: true, peerId, name, config: savedConfig(), encoders: [], heights: [], rates: [], receivers: () => [], reception: () => [], controlIssue: '' };
    roomState.remoteShare = waiting;
    let active = true, configured = false, offered = [];

    async function getSources() {
      // The dialog opens with the answer that allowed it. Updating it asks again.
      const caps = known ?? await askCapabilities(peerId);
      known = null;
      if (!active) throw new Error('Se cerró el selector de pantalla.');
      if (live && !canManage(caps)) throw new Error(manageIssue(caps, peerId));
      if (!caps || !canStart(caps) && !canManage(caps)) {
        roomState.remoteShare = { ...waiting, config: roomState.remoteShare?.config ?? waiting.config, controlIssue: controlIssue(caps, peerId) };
        const own = !caps?.CanStart || !['native', 'platform'].includes(caps.Backend) || onDevice(caps) && !caps.Displays?.length;
        return { sources: [], message: own ? `${name} elegirá qué pantalla compartir y la calidad en su dispositivo.`
          : `Tienes permiso para ver la pantalla de ${name}: se mostrará su pantalla principal.` };
      }
      validate(caps);
      const share = describe(peerId, caps, roomState.remoteShare?.config ?? waiting.config);
      const sources = (caps.Displays ?? []).map(({ Id, Name, Width, Height, RefreshRate }) => ({ Id, Name, Width, Height, RefreshRate, Kind: 'display' }));
      const virtual = caps.VirtualScreen === 'ready' && virtualSource([switchTo, share.live && caps.Current.Source].find(isVirtual) || undefined);
      if (virtual) sources.push(virtual);
      offered = sources;
      const wanted = isVirtual(share.config.source) && virtual ? virtual.Id : share.config.source;
      if (share.live && !configured) share.config = currentConfig(share, sources.find(source => source.Id === caps.Current.Source));
      configured = true;
      roomState.remoteShare = share;
      return { sources, initial: share.live ? caps.Current.Source : sources.some(source => source.Id === wanted) ? wanted : caps.Current.Source,
        message: sources.length ? '' : `${name} comparte lo que ha elegido en su equipo. Puedes cambiar la calidad.` };
    }

    async function send(id) {
      const share = roomState.remoteShare, control = !share.live && share.config.control && !share.controlIssue;
      if (share.simple) {
        void (control ? globalThis.QuicNetRemoteInput?.requestWithCapture(peerId) : requestScreen(peerId));
        return;
      }
      const source = offered.find(item => item.Id === id);
      const previous = isVirtual(share.caps.Current.Source) ? virtualSource(share.caps.Current.Source) : offered.find(item => item.Id === share.caps.Current.Source);
      const scale = resumeControl && globalThis.QuicNetRemoteInput?.scaleForSwitch(peerId, previous, source);
      const reply = await change(peerId, share.live ? 'configure' : control ? 'start-control' : 'start', { revision: share.caps.Revision, settings: settingsFor(share, source) });
      if (reply.Code === 'Conflict') return { retry: `Las opciones de ${name} han cambiado. Revísalas y vuelve a intentarlo.` };
      if (!reply.Success) throw new Error(reply.Error || reply.Code);
      if (id && share.config.source !== id) { share.config.source = id; QuicNetMedia.callChoices.write(configKey, share.config); }
      return { control, scale };
    }

    let done = null;
    try {
      if (switchTo) {
        const { sources, initial } = await getSources();
        if (!live || !sources.some(source => source.Id === switchTo)) throw new Error('Esa pantalla ya no está disponible.');
        if (initial === switchTo || document.hidden || !globalThis.QuicNetRemoteInput?.controls(peerId)) return;
        done = await send(switchTo);
        if (done.retry) throw new Error(done.retry);
      } else {
        const choice = await openPicker({
          title: live ? `Lo que te envía ${name}` : `¿Qué quieres ver de ${name}?`, action: live ? 'Aplicar' : 'Pedir pantalla', busy: live ? 'Aplicando…' : 'Pidiendo…',
          waiting: `Consultando el equipo de ${name}…`, previews: false, getSources,
          onStart: async id => { done = await send(id) ?? {}; return done.retry; }
        });
        if (choice === 'cancel' || !done) return;
      }
    } finally { active = false; roomState.remoteShare = null; }
    if (live && !switchTo) QP.toast('Cambios aplicados', 'success');
    if ((done.control || live && resumeControl) && !document.hidden && document.body.dataset.page === 'voice')
      await globalThis.QuicNetRemoteInput?.requestCurrent(peerId, done.scale);
  }

  return { openRemoteScreen, remoteScreenState, installVirtualScreen, deviceScreen };
};
