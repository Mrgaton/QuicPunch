// Codec identities and output sizes. No call state.
(globalThis.QuicNetMedia ??= {}).callCodecs = (() => {
  function encoderHardware(item) {
    return item.Hardware ?? !String(item.Id).startsWith('lib');
  }
  function encoderCodec(id) {
    return ({ libx264: 'h264', libx265: 'hevc', 'libvpx-vp9': 'vp9', libsvtav1: 'av1' })[id] || id.split('_')[0];
  }

  // Presets go from the fastest to the one that compresses most; this is the one used when none is chosen. Without a list,
  // the encoder is trusted to have it. ScreenEncoderOptions.PresetFor has the same table.
  function automaticPreset(encoder, priority, presets) {
    const level = ['speed', 'balanced', 'quality'].indexOf(priority);
    const value = /_nvenc$/.test(encoder) ? ['p1', 'p3', 'p5'] : encoder === 'libx264' ? ['ultrafast', 'veryfast', 'fast'] :
      encoder === 'libx265' ? ['ultrafast', 'ultrafast', 'fast'] : encoder === 'libvpx-vp9' ? ['8', '8', '6'] :
      encoder === 'libsvtav1' ? ['12', '10', '8'] : ['speed', 'balanced', 'quality'];
    return !presets || presets.includes(value[level]) ? value[level] : '';
  }

  function encoderLabel(id) {
    const maker = { nvenc: 'NVIDIA NVENC', amf: 'AMD AMF', qsv: 'Intel Quick Sync', vaapi: 'VA-API', videotoolbox: 'VideoToolbox',
      mediacodec: 'MediaCodec', mf: 'Media Foundation' }[String(id).split('_').at(-1)];
    return maker || { libx264: 'x264', libx265: 'x265', 'libvpx-vp9': 'libvpx', libsvtav1: 'SVT-AV1' }[id] || id;
  }

  const screenCodecDefinitions = [
    // Estimated bitrate relative to H.264, shared by automatic selection and the slider hints.
    { name: 'h264', id: 1, bitrateFactor: 1, label: 'H.264', note: 'Funciona en cualquier equipo' },
    { name: 'hevc', id: 5, bitrateFactor: 0.8, label: 'H.265 / HEVC', note: 'Mejor imagen con los mismos datos' },
    { name: 'vp9', id: 3, bitrateFactor: 0.85, label: 'VP9', note: 'Alternativa abierta, pide más CPU' },
    { name: 'av1', id: 4, bitrateFactor: 0.7, label: 'AV1', note: 'La que menos datos necesita, para equipos recientes' }
  ];

  // Choices about a screen, ours or a contact's. content: auto, detail, motion or custom; size, rate and bitrate only count in
  // custom. null follows the recommendation for the codec, size and rate in use.
  const shareDefaults = {
    version: 3, content: 'auto', resolution: '1080', fps: 60, bitrate: 12000000, bitrateExplicit: false,
    codec: 'h264', codecExplicit: false, encoder: '', encoderPreset: '', preset: null,
    rateControl: 'vbr', quality: null, keyFrameIntervalMs: null, bufferMs: null, source: ''
  };

  function codecMaskBit(codecId) {
    return 1 << codecId;
  }

  function dimensionsForResolution(bounds, resolution) {
    let width = bounds?.width || 1280, height = bounds?.height || 720;
    if (resolution !== 'native' && Number(resolution) > 0) {
      const scale = Math.min(1, Number(resolution) / height, Number(resolution) * 16 / 9 / width);
      width *= scale; height *= scale;
    }
    const scale = Math.min(1, 7680 / width, 4320 / height);
    return { width: Math.max(2, Math.floor(width * scale / 2) * 2), height: Math.max(2, Math.floor(height * scale / 2) * 2) };
  }

  function formatOutput(profile) {
    if (!profile) return '';
    const width = profile.Width ?? profile.width, height = profile.Height ?? profile.height, fps = profile.Fps ?? profile.fps;
    return width && height && fps ? `${width}×${height} · ${fps} FPS` : '';
  }

  function getCodecId(codecName) {
    switch ((codecName || '').toLowerCase()) {
      case 'h264': return 1;
      case 'vp9': return 3;
      case 'av1': return 4;
      case 'hevc': return 5;
      default: return 0; // Invalid for new senders; codec 0 is legacy receive-only JPEG.
    }
  }

  function getCodecNameFromId(codecId) {
    switch (codecId) {
      case 1: return 'H.264';
      case 3: return 'VP9';
      case 4: return 'AV1';
      case 5: return 'H.265 / HEVC';
      default: return 'JPEG';
    }
  }

  return { shareDefaults, screenCodecDefinitions, codecMaskBit, encoderCodec, encoderHardware, formatOutput,
    dimensionsForResolution, getCodecId, getCodecNameFromId, automaticPreset, encoderLabel };
})();
