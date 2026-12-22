// Dialog to change what a participant's screen sends to us.
// roomState fields: fullscreenTile.
(globalThis.QuicNetMedia ??= {}).createRemoteScreenSettings = function({
  roomState, resolvePeerName, codecReception
}) {
  const { screenCodecDefinitions, codecMaskBit, encoderCodec } = QuicNetMedia.callCodecs;

  async function remoteScreenCommand(peerId, action, extra = {}) {
    return QP.api('/api/voice/screen-share/remote', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ peerId, action, ...extra }) });
  }

  async function openRemoteScreenSettings(peerId) {
    let overlay;
    const tile = roomState.fullscreenTile;
    try {
      QP.toast('Consultando los ajustes disponibles del emisor…');
      const reply = await remoteScreenCommand(peerId, 'capabilities');
      if (!reply.Success || !reply.Capabilities) throw new Error(reply.Error || 'El peer no admite control de transmisión.');
      const caps = reply.Capabilities;
      if (caps.Version !== 1 || !Array.isArray(caps.Codecs) || caps.Codecs.length > 4 ||
          caps.Codecs.some(c => !['h264','hevc','vp9','av1'].includes(c)) ||
          !Array.isArray(caps.Encoders) || caps.Encoders.length > 32 || caps.Encoders.some(e => typeof e !== 'string' || e.length > 64) ||
          !Array.isArray(caps.Heights) || caps.Heights.length > 16 || caps.Heights.some(h => !Number.isInteger(h) || h < 128 || h > 4320) ||
          !Array.isArray(caps.FrameRates) || caps.FrameRates.length > 16 || caps.FrameRates.some(f => !Number.isInteger(f) || f < 5 || f > 144) ||
          !Number.isInteger(caps.MinQuality) || !Number.isInteger(caps.MaxQuality) || caps.MinQuality < 0 || caps.MaxQuality > 51 || caps.MaxQuality < caps.MinQuality ||
          caps.MinBitrate < 500000 || caps.MaxBitrate > 100000000 || caps.MaxBitrate < caps.MinBitrate || !caps.Current)
        throw new Error('El emisor ha enviado opciones de transmisión inválidas.');
      if (!caps.Sharing) throw new Error('Este peer todavía no está compartiendo pantalla.');
      if (!caps.CanConfigure) throw new Error(caps.Backend === 'platform'
        ? 'Los ajustes de esta captura se cambian desde el dispositivo que comparte.'
        : 'El emisor debe darte permiso para cambiar su transmisión o marcarte como administrador.');
      if (!caps.Codecs.length) throw new Error('La captura no tiene opciones disponibles; comprueba que su interfaz está abierta.');
      document.getElementById('remoteScreenSettingsModal')?.remove();
      overlay = QP.el('div', 'modal-backdrop'); overlay.id = 'remoteScreenSettingsModal';
      const card = QP.el('div', 'modal-card remote-screen-modal'); card.setAttribute('role', 'dialog'); card.setAttribute('aria-modal', 'true');
      const head = QP.el('div', 'modal-head');
      head.append(QP.el('h2', '', `Transmisión de ${resolvePeerName(peerId)}`));
      const dismiss = () => {
        overlay.remove();
        (tile?.isConnected ? tile.querySelector('.screen-transmission-btn') : null)?.focus({ preventScroll: true });
      };
      const close = QP.button('Cerrar', '', dismiss); head.append(close);
      const body = QP.el('div', 'modal-body');
      body.append(QP.el('p', 'muted', `Opciones enviadas por el emisor · ${caps.Backend === 'native' ? 'Captura nativa' : 'Captura web'}`));
      const controls = {};
      const field = (key, label, values, current) => {
        const container = QP.el('label', 'field', label);
        const select = document.createElement('select'); select.className = 'select';
        for (const [value, text] of values) select.append(new Option(text, String(value)));
        select.value = String(current); if (!select.value) select.selectedIndex = 0;
        controls[key] = select; container.append(select); body.append(container);
      };
      const advertised = Array.isArray(caps.Receivers) ? caps.Receivers.slice(0, 32).filter(receiver => receiver && typeof receiver.Name === 'string') : [];
      const receiversByCodec = new Map(screenCodecDefinitions.map(({name, id}) => {
        const local = QuicNetNativeVideo.snapshot.local.decoders?.find(decoder => decoder.codecId === id);
        const support = mask => Number.isInteger(mask) ? !!(mask & codecMaskBit(id)) : null;
        const rows = advertised.map(receiver => ({ name: receiver.IsRequester === true ? 'Este dispositivo' : receiver.Name.slice(0, 64),
          hardware: support(receiver.HardwareMask), software: support(receiver.SoftwareMask) }));
        if (!advertised.some(receiver => receiver.IsRequester === true))
          rows.unshift({ name: 'Este dispositivo', hardware: local?.hardware, software: local?.software });
        return [name, rows];
      }));
      const codecGroup = QP.el('fieldset', 'remote-codec-picker');
      codecGroup.append(QP.el('legend', '', 'Códec del emisor'));
      const selection = caps.Codecs.includes(caps.Current.Codec) ? caps.Current.Codec : caps.Codecs[0];
      for (const {name, label} of screenCodecDefinitions.filter(codec => caps.Codecs.includes(codec.name))) {
        const row = QP.el('div', 'remote-codec-option');
        const option = QP.el('label', 'remote-codec-label');
        const radio = document.createElement('input');
        radio.type = 'radio'; radio.name = 'remoteScreenCodec'; radio.value = name; radio.checked = name === selection;
        option.append(radio, document.createTextNode(label));
        row.append(option, codecReception(receiversByCodec.get(name)));
        codecGroup.append(row);
      }
      const selectedCodec = () => codecGroup.querySelector('input:checked').value;
      body.append(codecGroup);
      field('Height', 'Resolución máxima (16:9)', caps.Heights.map(h => [h, `${h}p`]), caps.Current.Height);
      field('Fps', 'Fotogramas por segundo', caps.FrameRates.map(f => [f, `${f} FPS`]), caps.Current.Fps);
      const bitrateField = QP.el('label', 'field', `Bitrate (Mbps, ${caps.MinBitrate / 1e6}–${caps.MaxBitrate / 1e6})`);
      const bitrate = document.createElement('input'); bitrate.type = 'number'; bitrate.className = 'input';
      bitrate.min = caps.MinBitrate / 1e6; bitrate.max = caps.MaxBitrate / 1e6; bitrate.step = '0.5';
      bitrate.value = caps.Current.Bitrate / 1e6; bitrateField.append(bitrate); body.append(bitrateField);
      if (caps.Backend === 'native') {
        field('Encoder', 'Encoder del equipo remoto', caps.Encoders.filter(e => e !== 'auto').map(e => [e, e]), caps.Current.Encoder);
        const presetNames = { speed: 'Velocidad', balanced: 'Equilibrada', quality: 'Calidad' };
        field('Preset', 'Prioridad de codificación', caps.Presets.map(p => [p, presetNames[p] || p]), caps.Current.Preset);
        field('RateControl', 'Control de bitrate', caps.RateControls.map(r => [r, r.toUpperCase()]), caps.Current.RateControl);
        field('Quality', 'Calidad VBR (menor valor, más calidad)', Array.from({ length: caps.MaxQuality - caps.MinQuality + 1 }, (_, i) => [i + caps.MinQuality, String(i + caps.MinQuality)]), caps.Current.Quality);
        const refreshEncoders = () => {
          const selected = controls.Encoder.value;
          controls.Encoder.replaceChildren();
          for (const encoder of caps.Encoders.filter(e => e !== 'auto' && encoderCodec(e) === selectedCodec()))
            controls.Encoder.append(new Option(encoder, encoder));
          controls.Encoder.value = selected;
          if (!controls.Encoder.value) controls.Encoder.selectedIndex = 0;
          refreshQuality();
        };
        const refreshQuality = () => {
          const encoder = controls.Encoder.value;
          const supportsQuality = encoder.endsWith('_nvenc') || ['libx264', 'libx265'].includes(encoder);
          controls.Quality.disabled = controls.RateControl.value !== 'vbr' || !supportsQuality;
          controls.Quality.title = controls.Quality.disabled ? 'Este ajuste requiere VBR y NVENC, libx264 o libx265.' : 'Calidad objetivo de codificación variable.';
        };
        controls.Encoder.addEventListener('change', refreshQuality);
        controls.RateControl.addEventListener('change', refreshQuality);
        codecGroup.addEventListener('change', refreshEncoders); refreshEncoders();
      }
      const numericFields = [
        ['KeyFrameIntervalMs', 'Intervalo de fotogramas clave (ms)', caps.MinKeyFrameIntervalMs, caps.MaxKeyFrameIntervalMs],
        ...(caps.Backend === 'native' ? [['BufferMs', 'Buffer de codificación (ms)', caps.MinBufferMs, caps.MaxBufferMs]] : [])
      ];
      for (const [key, label, min, max] of numericFields) {
        const container = QP.el('label', 'field', label), input = document.createElement('input');
        input.type = 'number'; input.className = 'input'; input.min = min; input.max = max;
        input.value = caps.Current[key]; controls[key] = input; container.append(input); body.append(container);
      }
      const error = QP.el('p', 'modal-error'); body.append(error);
      const foot = QP.el('div', 'modal-foot');
      const apply = QP.button('Aplicar en el emisor', 'accent', async () => {
        apply.disabled = true; error.textContent = '';
        try {
          const settings = { ...caps.Current, Codec: selectedCodec() };
          for (const [key, control] of Object.entries(controls)) settings[key] = ['Height','Fps','Quality','KeyFrameIntervalMs','BufferMs'].includes(key) ? Number(control.value) : control.value;
          settings.Width = settings.Height * 16 / 9; settings.Bitrate = Math.round(Number(bitrate.value) * 1e6);
          if (!Number.isFinite(settings.Bitrate) || settings.Bitrate < caps.MinBitrate || settings.Bitrate > caps.MaxBitrate) throw new Error('Bitrate fuera del rango disponible.');
          const result = await remoteScreenCommand(peerId, 'configure', { revision: caps.Revision, settings });
          if (!result.Success) throw new Error(result.Error || result.Code);
          const current = result.Capabilities.Current;
          QP.toast(`Emisor actualizado: ${current.Width}×${current.Height} · ${current.Fps} FPS · ${current.Codec.toUpperCase()} · ${current.Bitrate / 1e6} Mbps`, 'success');
          dismiss();
        } catch (e) { error.textContent = e.message; apply.disabled = false; }
      });
      foot.append(apply); card.append(head, body, foot); overlay.append(card);
      (roomState.fullscreenTile === tile && tile?.isConnected ? tile : document.body).append(overlay);
      close.focus({ preventScroll: true });
    } catch (e) { overlay?.remove(); QP.toast(e.message, 'error'); }
  }

  return { openRemoteScreenSettings };
};
