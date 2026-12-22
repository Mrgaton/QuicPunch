// Codec identities and output sizes. No call state.
(globalThis.QuicNetMedia ??= {}).callCodecs = (() => {
  function encoderHardware(item) {
    return item.Hardware ?? !String(item.Id).startsWith('lib');
  }
  function encoderCodec(id) {
    return ({ libx264: 'h264', libx265: 'hevc', 'libvpx-vp9': 'vp9', libsvtav1: 'av1' })[id] || id.split('_')[0];
  }

  const screenCodecDefinitions = [
    { name: 'h264', id: 1, label: 'H.264 / AVC' },
    { name: 'hevc', id: 5, label: 'H.265 / HEVC' },
    { name: 'vp9', id: 3, label: 'VP9' },
    { name: 'av1', id: 4, label: 'AV1' }
  ];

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
      case 1: return 'H.264 / AVC';
      case 3: return 'VP9';
      case 4: return 'AV1';
      case 5: return 'H.265 / HEVC';
      default: return 'JPEG';
    }
  }

  return { screenCodecDefinitions, codecMaskBit, encoderCodec, encoderHardware, formatOutput,
    dimensionsForResolution, getCodecId, getCodecNameFromId };
})();
