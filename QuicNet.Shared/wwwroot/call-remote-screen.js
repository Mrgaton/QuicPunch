// Dialog to change what a participant's screen sends to us.
// roomState fields: fullscreenTile.
(globalThis.QuicNetMedia ??= {}).createRemoteScreenSettings = function({
  roomState, resolvePeerName, codecReception
}) {
  const { screenCodecDefinitions, codecMaskBit, encoderCodec, encoderLabel } = QuicNetMedia.callCodecs;

  async function remoteScreenCommand(peerId, action, extra = {}) {
    return QP.api('/api/voice/screen-share/remote', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ peerId, action, ...extra }) });
  }

  // Only the sender knows our role. Older senders and individual settings grants
  // do not confirm administrator access.
  const canManage = caps => caps?.Sharing === true && caps.CanConfigure === true && caps.AdministersScreen === true;
  async function canManageRemoteScreen(peerId) {
    try {
      const reply = await remoteScreenCommand(peerId, 'capabilities');
      return reply.Success && canManage(reply.Capabilities);
    } catch { return false; }
  }

  async function openRemoteScreenSettings(peerId, { fallback, onStarted } = {}) {
    let overlay;
    const tile = roomState.fullscreenTile;
    try {
      const reply = await remoteScreenCommand(peerId, 'capabilities').catch(error => {
        if (!fallback) throw error;
        return null;
      });
      if (fallback && (!reply?.Success || !reply.Capabilities?.Displays?.length || !reply.Capabilities.Codecs?.length))
        return fallback(peerId);
      if (!reply.Success || !reply.Capabilities) throw new Error(reply.Error || 'El peer no admite control de transmisión.');
      const caps = reply.Capabilities;
      const starting = !!fallback && !caps.Sharing && caps.CanStart && caps.CanConfigure && caps.Backend === 'native';
      const displays = caps.Displays ?? [];
      if (caps.Version !== 1 || !Array.isArray(caps.Codecs) || caps.Codecs.length > 4 ||
          !Array.isArray(displays) || displays.length > 17 || displays.some(d => !d || typeof d.Id !== 'string' ||
            d.Id.length > 256 || typeof d.Name !== 'string' || d.Name.length > 128 ||
            d.Id !== 'desktop' && !d.Id.startsWith('display:')) ||
          caps.Codecs.some(c => !['h264','hevc','vp9','av1'].includes(c)) ||
          !Array.isArray(caps.Encoders) || caps.Encoders.length > 32 || caps.Encoders.some(e => typeof e !== 'string' || e.length > 64) ||
          !Array.isArray(caps.Heights) || caps.Heights.length > 16 || caps.Heights.some(h => !Number.isInteger(h) || h < 128 || h > 4320) ||
          !Array.isArray(caps.FrameRates) || caps.FrameRates.length > 16 || caps.FrameRates.some(f => !Number.isInteger(f) || f < 5 || f > 144) ||
          !Number.isInteger(caps.MinQuality) || !Number.isInteger(caps.MaxQuality) || caps.MinQuality < 0 || caps.MaxQuality > 51 || caps.MaxQuality < caps.MinQuality ||
          caps.MinBitrate < 500000 || caps.MaxBitrate > 100000000 || caps.MaxBitrate < caps.MinBitrate || !caps.Current)
        throw new Error('El emisor ha enviado opciones de transmisión inválidas.');
      if (!starting && !canManage(caps)) throw new Error('Necesitas acceso de administrador y una pantalla compartida activa.');
      if (!caps.Codecs.length) throw new Error('La captura no tiene opciones disponibles; comprueba que su interfaz está abierta.');
      document.getElementById('remoteScreenSettingsModal')?.remove();
      overlay = QP.el('div', 'modal-backdrop'); overlay.id = 'remoteScreenSettingsModal';
      const card = QP.el('div', 'modal-card set-scope remote-screen-modal'); card.setAttribute('role', 'dialog'); card.setAttribute('aria-modal', 'true');
      const head = QP.el('div', 'modal-head'), title = QP.el('h2', '', `Pantalla de ${resolvePeerName(peerId)}`);
      title.id = 'remoteScreenSettingsTitle'; card.setAttribute('aria-labelledby', title.id);
      const dismiss = () => {
        overlay.remove();
        (tile?.isConnected ? tile.querySelector('.screen-transmission-btn') : null)?.focus({ preventScroll: true });
      };
      const close = QP.button('Cerrar', 'ghost', dismiss); head.append(title, close);
      const body = QP.el('div', 'modal-body'), controls = {};
      let list = null;
      const group = name => {
        const section = QP.el('section', 'set-group'); list = QP.el('div', 'set-list');
        section.append(QP.el('h3', '', name), list); body.append(section);
      };
      const row = (key, label, note, control, unit = '') => {
        const line = QP.el('div', 'set-row'), copy = QP.el('span', 'set-copy'), text = QP.el('label', '', label), box = QP.el('div', 'set-control' + (unit ? ' set-unit' : ''));
        control.id = 'remoteScreen' + key; text.htmlFor = control.id; copy.append(text);
        if (note) copy.append(QP.el('small', '', note));
        box.append(control); if (unit) box.append(QP.el('span', '', unit));
        line.append(copy, box); list.append(line);
        return line;
      };
      const field = (key, label, values, current, note) => {
        const select = document.createElement('select'); select.className = 'select';
        for (const [value, text] of values) select.append(new Option(text, String(value)));
        select.value = String(current); if (!select.value) select.selectedIndex = 0;
        controls[key] = select;
        return row(key, label, note, select);
      };
      const numeric = (value, min, max, step = 1) => Object.assign(document.createElement('input'),
        { type: 'number', className: 'input', min, max, step, value });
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
      group('Transmisión');
      if (displays.length) {
        const options = displays.map(d => [d.Id, d.Width && d.Height ? `${d.Name} · ${d.Width}×${d.Height}` : d.Name]);
        field('Source', 'Pantalla', options, caps.Current.Source, 'El equipo transmite solo la selección.');
      }
      const limit = caps.HeightLimit ?? caps.Current.Height;
      const height = caps.Heights.includes(limit) ? limit : caps.Heights.find(h => h >= limit) ?? caps.Heights.at(-1);
      field('Height', 'Resolución máxima', caps.Heights.map(h => [h, `${Math.floor(h * 16 / 9)}×${h}`]), height,
        'Se conserva la proporción. El límite se aplica al conjunto de pantallas.');
      field('Fps', 'Fotogramas por segundo', caps.FrameRates.map(f => [f, `${f} FPS`]), caps.Current.Fps);
      const bitrate = numeric(caps.Current.Bitrate / 1e6, caps.MinBitrate / 1e6, caps.MaxBitrate / 1e6, 0.5);
      row('Bitrate', 'Bitrate máximo', `Entre ${(caps.MinBitrate / 1e6).toLocaleString('es')} y ${(caps.MaxBitrate / 1e6).toLocaleString('es')} Mb/s.`, bitrate, 'Mb/s');
      const codecSection = QP.el('section', 'set-group'), codecGroup = QP.el('div', 'codec-list');
      codecGroup.setAttribute('role', 'radiogroup'); codecGroup.setAttribute('aria-label', 'Códec');
      const heading = QP.el('div', 'codec-head'); heading.setAttribute('aria-hidden', 'true');
      heading.append(QP.el('span', ''), QP.el('span', ''), QP.el('span', '', 'Reciben')); codecGroup.append(heading);
      const selection = caps.Codecs.includes(caps.Current.Codec) ? caps.Current.Codec : caps.Codecs[0];
      for (const { name, label, note } of screenCodecDefinitions.filter(codec => caps.Codecs.includes(codec.name))) {
        const line = QP.el('div', 'codec-row'), option = QP.el('label', 'codec-option'), copy = QP.el('span', 'set-copy');
        const radio = document.createElement('input');
        radio.type = 'radio'; radio.name = 'remoteScreenCodec'; radio.value = name; radio.checked = name === selection;
        copy.append(QP.el('strong', '', label), QP.el('small', '', note)); option.append(radio, copy);
        const { chip, list: receivers } = codecReception(receiversByCodec.get(name), label);
        line.append(option, QP.el('span', ''), chip, receivers); codecGroup.append(line);
      }
      const selectedCodec = () => codecGroup.querySelector('input:checked').value;
      codecSection.append(QP.el('h3', '', 'Códec'), codecGroup); body.append(codecSection);
      group('Codificador');
      if (caps.Backend === 'native') {
        const presetNames = { speed: 'Rápido', balanced: 'Equilibrado', quality: 'Mejor imagen' };
        // Emitters from before the separate quality mode call it VBR.
        const qualityMode = caps.RateControls.includes('crf') ? 'crf' : 'vbr';
        const rateNames = { cbr: 'Constante', vbr: qualityMode === 'vbr' ? 'Calidad' : 'Variable', crf: 'Calidad' };
        field('Encoder', 'Motor', caps.Encoders.filter(e => e !== 'auto').map(e => [e, encoderLabel(e)]), caps.Current.Encoder);
        field('RateControl', 'Control de bitrate', caps.RateControls.map(r => [r, rateNames[r] || r]), caps.Current.RateControl);
        const qualityRow = field('Quality', 'Calidad (CRF)', Array.from({ length: caps.MaxQuality - caps.MinQuality + 1 }, (_, i) => [i + caps.MinQuality, String(i + caps.MinQuality)]), caps.Current.Quality,
          'Cuanto menor es el número, mejor se ve y más datos gasta.');
        field('Preset', 'Complejidad', caps.Presets.map(p => [p, presetNames[p] || p]), caps.Current.Preset);
        const refreshQuality = () => {
          const encoder = controls.Encoder.value, mode = [...controls.RateControl.options].find(option => option.value === qualityMode);
          if (mode) mode.disabled = !(encoder.endsWith('_nvenc') || ['libx264', 'libx265'].includes(encoder));
          if (mode?.disabled && mode.selected) controls.RateControl.value = qualityMode === 'crf' ? 'vbr' : 'cbr';
          qualityRow.hidden = controls.RateControl.value !== qualityMode;
        };
        const refreshEncoders = () => {
          const selected = controls.Encoder.value;
          controls.Encoder.replaceChildren(...caps.Encoders.filter(e => e !== 'auto' && encoderCodec(e) === selectedCodec()).map(e => new Option(encoderLabel(e), e)));
          controls.Encoder.value = selected;
          if (!controls.Encoder.value) controls.Encoder.selectedIndex = 0;
          refreshQuality();
        };
        controls.Encoder.addEventListener('change', refreshQuality);
        controls.RateControl.addEventListener('change', refreshQuality);
        codecGroup.addEventListener('change', refreshEncoders); refreshEncoders();
      }
      const numericFields = [
        ['KeyFrameIntervalMs', 'Fotogramas clave', 'Cada cuánto envía una imagen completa.', caps.MinKeyFrameIntervalMs, caps.MaxKeyFrameIntervalMs],
        ...(caps.Backend === 'native' ? [['BufferMs', 'Búfer de bitrate', 'Menos búfer da menos retardo.', caps.MinBufferMs, caps.MaxBufferMs]] : [])
      ];
      for (const [key, label, note, min, max] of numericFields) {
        controls[key] = numeric(caps.Current[key], min, max);
        row(key, label, note, controls[key], 'ms');
      }
      const error = QP.el('p', 'modal-error'); error.setAttribute('role', 'alert'); error.hidden = true; body.append(error);
      const foot = QP.el('div', 'modal-foot');
      const apply = QP.button(starting ? (onStarted ? 'Solicitar control' : 'Solicitar pantalla') : 'Aplicar', 'primary', async () => {
        apply.disabled = true; error.hidden = true;
        try {
          const settings = { ...caps.Current, Codec: selectedCodec() };
          for (const [key, control] of Object.entries(controls)) settings[key] = ['Height','Fps','Quality','KeyFrameIntervalMs','BufferMs'].includes(key) ? Number(control.value) : control.value;
          settings.Width = settings.Height * 16 / 9; settings.Bitrate = Math.round(Number(bitrate.value) * 1e6);
          if (!Number.isFinite(settings.Bitrate) || settings.Bitrate < caps.MinBitrate || settings.Bitrate > caps.MaxBitrate) throw new Error('Bitrate fuera del rango disponible.');
          const result = await remoteScreenCommand(peerId, starting ? 'start' : 'configure', { revision: caps.Revision, settings });
          if (!result.Success) throw new Error(result.Error || result.Code);
          if (starting) {
            dismiss();
            if (onStarted) await onStarted(peerId);
            return;
          }
          const current = result.Capabilities.Current;
          QP.toast(`Cambiado: ${current.Width}×${current.Height} · ${current.Fps} FPS · ${current.Codec.toUpperCase()} · ${current.Bitrate / 1e6} Mb/s`, 'success');
          dismiss();
        } catch (e) {
          error.textContent = e.message; error.hidden = false; apply.disabled = false;
          if (overlay.isConnected) error.scrollIntoView({ block: 'nearest' });
          else QP.toast(e.message, 'error');
        }
      });
      foot.append(apply); card.append(head, body, foot); overlay.append(card);
      (roomState.fullscreenTile === tile && tile?.isConnected ? tile : document.body).append(overlay);
      close.focus({ preventScroll: true });
    } catch (e) { overlay?.remove(); QP.toast(e.message, 'error'); }
  }

  return { openRemoteScreenSettings, canManageRemoteScreen };
};
