// Example call for preview-webui.mjs --call: participants, video capabilities, capture sources and settings.
// Everything lives in memory; no microphone, screen, camera or network is used.
const encoder = (Id, Codec, Available, Presets, RateControls = ['cbr', 'vbr'], Reason = null) =>
  ({ Id, Codec, Available, Reason, Hardware: !Id.startsWith('lib'), Presets, RateControls });
const nvenc = ['p1', 'p2', 'p3', 'p4', 'p5', 'p6', 'p7'], x26 = ['ultrafast', 'superfast', 'veryfast', 'faster', 'fast', 'medium', 'slow'];
const all = ['cbr', 'vbr', 'crf'];
const names = { 1: 'H.264', 3: 'VP9', 4: 'AV1', 5: 'HEVC' };
const decoders = (hardware, software = [1, 3, 4, 5]) => ({ available: true, engine: 'Vista de prueba', receiveReportVersion: 1,
  decoderMask: software.reduce((mask, id) => mask | 1 << id, 0), hardwareMask: hardware.reduce((mask, id) => mask | 1 << id, 0),
  decoders: [1, 5, 3, 4].map(codecId => ({ codecId, codec: names[codecId], hardware: hardware.includes(codecId), software: software.includes(codecId),
    status: hardware.includes(codecId) ? 'hardware' : software.includes(codecId) ? 'software' : 'unsupported', reason: '', testWidth: 640, testHeight: 360 })) });

export function createCallPreview({ people, count = 2, sharing = false, receiving = false, notify }) {
  const receivers = [decoders([1, 5, 3, 4]), decoders([1, 5]), decoders([1], [1, 5, 3])];
  const guests = people.slice(0, count);
  const started = Date.now() - 754_000;
  let screenAudio = 128000, choices = {}, voiceBitrate = 96000, redundancy = { voice: 'auto', screenAudio: 'auto', video: 'auto' }, generation = 1;
  const state = {
    isMuted: false, isDeafened: false, masterVolume: 1, isTestLoopback: false, currentInputDevice: 'default', currentOutputDevice: 'default',
    backendName: 'WASAPI', captureRunning: true, playbackRunning: true, captureError: null, playbackError: null, opusBitrate: 96000, requestedOpusBitrate: 96000,
    isScreenSharing: false, isNativeScreenSharing: false, screenShareTargetPeerId: null, nativeEncoder: null, nativeSettings: null, logicalCalls: [],
    activeCalls: guests.map((person, index) => ({
      peerId: person.id, peerName: person.name, bufferedAudioMs: 20, volume: 1, muted: false, outboundMuted: false, isRemoteScreenSharing: receiving && !index,
      screenShareAllowed: true, screenEncoderCodecMask: 58, screenDecoderCodecMask: receivers[index].decoderMask,
      screenDecoderHardwarePreferenceMask: receivers[index].hardwareMask, screenCapabilitiesReceived: true, startedAtUnixMs: started,
      screenAudioSupported: index !== 1,
      network: [{ rttMs: 24, lossPercent: 0, redundancySupported: true, voiceProtection: 0, screenAudioCopies: 0, videoParity: 0 },
        { rttMs: 96, lossPercent: 3.4, redundancySupported: true, voiceProtection: 2, screenAudioCopies: 2, videoParity: 0, videoPause: 'queue', rebuiltVideo: 37 },
        { rttMs: 41, lossPercent: 0.2, redundancySupported: false, voiceProtection: 0, screenAudioCopies: 0, videoParity: 0 }][index]
    }))
  };
  const displays = [{ Id: 'main', Name: 'DELL U2723QE', Width: 2560, Height: 1440, RefreshRate: 144, X: 0, Y: 0, Primary: true },
    { Id: 'side', Name: 'LG 24MP', Width: 1920, Height: 1080, RefreshRate: 60, X: 2560, Y: 0, Primary: false }];
  const sources = [
    { Id: 'desktop', Name: 'Escritorio completo (todos los monitores)', Width: 4480, Height: 1440, RefreshRate: null, Kind: 'display' },
    { Id: 'display:main', Name: 'Pantalla 1 · principal · DELL U2723QE', Width: 2560, Height: 1440, RefreshRate: 144, Kind: 'display' },
    { Id: 'display:side', Name: 'Pantalla 2 · LG 24MP', Width: 1920, Height: 1080, RefreshRate: 60, Kind: 'display' },
    ...['Informe trimestral.docx - Editor de textos', 'Navegador · Documentación del proyecto', 'Terminal', 'Reproductor de música', 'Calculadora']
      .map((Name, index) => ({ Id: `hwnd:${index + 1}`, Name, Width: 1280 + index * 40, Height: 720 + index * 30, RefreshRate: null, Kind: 'window' }))];
  const capabilities = () => ({
    nativeCaptureAvailable: true, sources, displays, frameRates: [15, 24, 30, 60, 120, 144], resolutionHeights: [720, 1080, 1440, 2160],
    maxWidth: 4096, maxHeight: 4096, audioBackend: 'WASAPI', systemAudioExcludesCall: true, encoders: [],
    ffmpeg: { installed: true, platform: 'windows', captureBackend: 'windows', nativeCaptureSupported: true },
    nativeEncoders: [encoder('h264_nvenc', 'h264', true, nvenc, all), encoder('hevc_nvenc', 'hevc', true, nvenc, all),
      encoder('av1_nvenc', 'av1', false, nvenc, all, 'La tarjeta gráfica no admite este formato.'),
      encoder('h264_amf', 'h264', false, ['speed', 'balanced', 'quality'], undefined, 'No hay una tarjeta AMD.'),
      encoder('libx264', 'h264', true, x26, all), encoder('libx265', 'hevc', true, x26, all),
      encoder('libvpx-vp9', 'vp9', true, ['8', '7', '6', '5', '4']), encoder('libsvtav1', 'av1', true, ['12', '11', '10', '9', '8', '7', '6'])]
  });
  const codecId = codec => ({ h264: 1, hevc: 5, vp9: 3, av1: 4 })[codec];
  function start(options) {
    const profile = { Encoder: options.encoder || 'h264_nvenc', CodecId: codecId(options.codec || 'h264'), Width: options.width || 1920, Height: options.height || 1080,
      Fps: options.fps || 30, Codec: options.codec || 'h264', Description: null, Generation: ++generation, CaptureMode: 'D3D11 + NVENC nativo' };
    Object.assign(state, { isScreenSharing: true, isNativeScreenSharing: true, nativeEncoder: profile, nativeSettings: options, screenShareTargetPeerId: options.targetPeerId ?? null });
    notify('voice_state', state);
    return { success: true, profile };
  }
  // The first contact is a computer we administer; the second, a phone without the accessibility permission; the third, an old version.
  const remote = { revision: 1, live: receiving, current: { Codec: 'h264', Encoder: 'h264_nvenc', Width: 1920, Height: 1080, Fps: 60, Bitrate: 12000000,
    Preset: 'balanced', RateControl: 'vbr', Quality: 23, KeyFrameIntervalMs: 1000, BufferMs: 50, Source: 'desktop' } };
  function remoteScreen({ peerId, action, settings }) {
    const index = guests.findIndex(person => person.id === peerId);
    if (index === 2) return { Success: false, Code: 'Failed', Error: 'Actualiza la aplicación del emisor para modificar su transmisión.' };
    const limits = { MinQuality: 0, MaxQuality: 51, MinBitrate: 500000, MaxBitrate: 100000000, MinKeyFrameIntervalMs: 250, MaxKeyFrameIntervalMs: 5000, MinBufferMs: 16, MaxBufferMs: 250 };
    if (index === 1) return { Success: true, Capabilities: { Version: 1, Revision: 1, Sharing: false, CanStart: false, CanConfigure: false, AdministersScreen: false, Backend: 'platform',
      Codecs: ['h264'], Encoders: ['auto'], Heights: [720, 1080], FrameRates: [30, 60], Presets: [], RateControls: [], ...limits, Current: remote.current, ControlIssue: 'accessibility' } };
    if (action !== 'capabilities') {
      const began = !remote.live;
      Object.assign(remote, { live: true, revision: remote.revision + 1, current: settings });
      state.activeCalls[0].isRemoteScreenSharing = true;
      if (began) notify('screen_share_started', tile(0));
    }
    return { Success: true, Code: 'Completed', Capabilities: { Version: 1, Revision: remote.revision, Sharing: remote.live, CanStart: true, CanConfigure: true, AdministersScreen: remote.live, Backend: 'native',
      Codecs: ['h264', 'hevc'], Encoders: ['h264_nvenc', 'hevc_nvenc', 'libx264'], Heights: [720, 1080, 1440, 2160, 4320], FrameRates: [5, 10, 15, 24, 30, 60, 120, 144],
      EncoderPresets: { h264_nvenc: ['p1', 'p2', 'p3', 'p4', 'p5', 'p6', 'p7'], hevc_nvenc: ['p1', 'p2', 'p3', 'p4', 'p5', 'p6', 'p7'],
        libx264: ['ultrafast', 'superfast', 'veryfast', 'faster', 'fast', 'medium', 'slow'] },
      Presets: ['speed', 'balanced', 'quality'], RateControls: ['cbr', 'vbr', 'crf'], ...limits, Current: remote.current, HeightLimit: remote.current.Height,
      Displays: [{ Id: 'desktop', Name: 'Todas las pantallas', Width: 3640, Height: 1920 }, { Id: 'display:1', Name: 'Pantalla 1 · principal', Width: 2560, Height: 1440, RefreshRate: 60 },
        { Id: 'display:2', Name: 'Pantalla 2', Width: 1080, Height: 1920, RefreshRate: 60 }],
      Receivers: remote.live ? [{ Name: 'Yo', IsRequester: true, HardwareMask: 42, SoftwareMask: 58 }, { Name: 'Mi ordenador', HardwareMask: 2, SoftwareMask: 58 }] : null } };
  }
  if (sharing) start({ source: 'display:main', codec: 'h264', encoder: 'h264_nvenc', width: 1920, height: 1080, fps: 30, bitrate: 8_000_000 });
  // The sound of each computer: the first one answers, the phone needs its screen and the third is an old version.
  const shares = { revision: 1, audioUnavailable: null, clipboardUnavailable: null, clipboardManual: false, peers: guests.map((person, index) => ({ peerId: person.id, peerName: person.name, supported: index !== 2,
    audio: { sending: 'off', automatic: false, receiving: 'off', reason: null, volume: 1,
      unavailable: index === 1 ? `El dispositivo de ${person.name} solo puede enviar su sonido junto con la pantalla. Pide que la comparta.` : null },
    clipboard: { sending: 'off', sendAutomatic: false, sendReason: null, receiving: 'off', receiveAutomatic: false, reason: null, manual: index === 1,
      unavailable: index === 2 ? `${person.name} tiene que actualizar QuicNet para compartir el portapapeles.` : null } })) };
  function share({ kind, peerId, direction, action, volume }) {
    const { audio, clipboard } = shares.peers.find(peer => peer.peerId === peerId);
    const change = (values, flow = audio) => { Object.assign(flow, values); shares.revision++; notify('shares', shares); };
    if (kind === 'clipboard') {
      const [state, reason] = direction === 'out' ? ['sending', 'sendReason'] : ['receiving', 'reason'];
      if (action === 'send') return shares;
      change({ [state]: action === 'stop' ? 'off' : 'waiting', [reason]: null }, clipboard);
      if (action !== 'stop') setTimeout(() => clipboard[state] === 'waiting' && change({ [state]: 'active' }, clipboard), 1500).unref();
      return shares;
    }
    if (direction === 'out') change({ sending: action === 'start' ? 'active' : 'off' });
    else if (action === 'volume') change({ volume });
    else if (action === 'stop') change({ receiving: 'off', reason: null });
    else {
      change({ receiving: 'waiting', reason: null });
      setTimeout(() => audio.receiving === 'waiting' && change({ receiving: 'active' }), 1500).unref();
    }
    return shares;
  }
  const thumbnail = id => {
    const index = Math.max(0, sources.findIndex(source => source.Id === id)), hue = 200 + index * 23;
    return `<svg xmlns="http://www.w3.org/2000/svg" width="480" height="270"><rect width="480" height="270" fill="hsl(${hue} 32% 22%)"/><rect x="26" y="24" width="428" height="206" rx="8" fill="hsl(${hue} 24% 90%)"/><rect x="26" y="24" width="428" height="24" rx="8" fill="hsl(${hue} 24% 74%)"/>${
      [70, 96, 122, 148, 174].map((y, line) => `<rect x="50" y="${y}" width="${370 - (line * 53 + index * 31) % 190}" height="11" rx="5" fill="hsl(${hue} 16% 66%)"/>`).join('')}</svg>`;
  };
  const tile = index => ({ peerId: guests[index].id, peerName: guests[index].name, width: 1920, height: 1080, codecId: 1, fps: 60, kind: 'screen' });
  return {
    state, thumbnail,
    // Events a page needs when it opens during the call.
    welcome: () => [...(receiving ? [['screen_share_started', tile(0)]] : []),
      ...(state.isScreenSharing ? [['screen_share_started', { ...tile(0), peerId: 'local', peerName: 'Tú' }]] : [])],
    handle(path, method, body) {
      const post = method === 'POST';
      switch (path) {
        case '/api/voice/state': return state;
        case '/api/voice/shares': return post ? share(body) : shares;
        case '/api/voice/mute': state.isMuted = body.muted; return { success: true, isMuted: state.isMuted };
        case '/api/voice/deafen': state.isDeafened = body.deafened; return { success: true, isDeafened: state.isDeafened };
        case '/api/voice/volume': {
          if (Number.isFinite(body.masterVolume)) state.masterVolume = body.masterVolume;
          const call = state.activeCalls.find(item => item.peerId === body.peerId);
          if (call) for (const key of ['volume', 'muted', 'outboundMuted']) if (key in body) call[key] = body[key];
          return { success: true };
        }
        case '/api/voice/codec-settings': if (post) voiceBitrate = body.bitrate;
          state.opusBitrate = state.requestedOpusBitrate = voiceBitrate; return { success: true, bitrate: voiceBitrate, requestedBitrate: voiceBitrate };
        case '/api/voice/redundancy': if (post) {
          redundancy = { ...redundancy, ...body };
          // Like the program: a fixed level is used at once with everyone who admits it.
          const fields = { voice: 'voiceProtection', screenAudio: 'screenAudioCopies', video: 'videoParity' };
          for (const [media, mode] of Object.entries(body))
            for (const { network } of state.activeCalls) if (network.redundancySupported && mode !== 'auto')
              network[fields[media]] = { off: 0, medium: 1, high: 2 }[mode];
        }
        return { success: true, ...redundancy };
        case '/api/voice/media-capabilities': return capabilities();
        case '/api/voice/cameras': return [{ id: 'camera:1', name: 'Cámara integrada' }, { id: 'camera:2', name: 'Cámara USB' }];
        case '/api/voice/native-video': return { local: decoders([1, 5, 3]), streams: [], output: state.nativeEncoder,
          peers: guests.map((person, index) => ({ peerId: person.id, name: person.name, capabilities: receivers[index], reception: null, verifiedProfiles: [] })) };
        case '/api/voice/native-video/playback': case '/api/voice/native-video/layout': return { success: true };
        case '/api/voice/screen-share/capabilities': return { success: true, encoderCodecMask: 58, decoderCodecMask: 58 };
        case '/api/voice/screen-share/sources': return { sources };
        case '/api/voice/screen-share/audio-settings': if (post) screenAudio = body.bitrate;
          return { success: true, codec: 'opus', bitrate: screenAudio, minimumBitrate: 24000, maximumBitrate: 256000, defaultBitrate: 128000, channels: 1, frameMs: 20 };
        case '/api/voice/screen-share/remote': return remoteScreen(body);
        case '/api/voice/screen-share/request': return { Success: false, Code: 'ConsentRequired', Error: 'La otra persona debe aceptar compartir su pantalla.' };
        case '/api/voice/screen-share/choices': if (post) choices = body; return choices;
        case '/api/voice/screen-share/native-start': return start(body);
        case '/api/voice/screen-share/stop':
          Object.assign(state, { isScreenSharing: false, isNativeScreenSharing: false, nativeEncoder: null, nativeSettings: null }); return { success: true };
        case '/api/voice/screen-share/receive': {
          const index = state.activeCalls.findIndex(item => item.peerId === body.peerId), item = state.activeCalls[index];
          if (!item) return { success: false };
          Object.assign(item, { receiveVideo: body.enabled, isRemoteScreenSharing: body.enabled,
            remoteVideo: body.enabled ? { ...tile(index), streamId: 'watched-again' } : null, unwatchedVideo: body.enabled ? null : 'screen' });
          notify('voice_state', state);
          return { success: true, remoteSupported: true };
        }
        case '/api/voice/screen-share/peer-toggle': {
          const call = state.activeCalls.find(item => item.peerId === body.peerId); if (call) call.screenShareAllowed = body.allowed; return { success: true };
        }
        case '/api/voice-hangup': state.activeCalls = state.activeCalls.filter(call => call.peerId !== body.peerId); return { success: true };
      }
    }
  };
}
