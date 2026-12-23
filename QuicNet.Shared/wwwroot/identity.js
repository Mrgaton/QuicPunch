/* Certificate capsules v3. Freeze the domain, byte mapping and palette/pattern/edge order.
   Presentation sizes and avatar/name changes must never change this descriptor. */
(() => {
  const domain = new TextEncoder().encode('QuicNet visual identity v3\0');
  const cache = new Map();
  const capsules = new WeakMap();
  const hues = [8, 28, 45, 62, 86, 116, 146, 170, 190, 210, 232, 254, 278, 302, 326, 346];
  const edges = ['round', 'soft', 'cut', 'leaf', 'arch', 'bevel', 'ticket', 'square'];
  const patterns = ['seda', 'orbita', 'trama', 'pulso', 'estrato', 'mosaico',
    'confeti', 'escamas', 'cruces', 'ladrillo', 'petalos', 'zigzag'];
  const visualProperties = ['--ci-hue', '--ci-secondary-hue', '--ci-saturation', '--ci-pitch',
    '--ci-angle', '--ci-phase-x', '--ci-phase-y'];

  function normalize(peer) {
    const value = typeof peer?.certHash === 'string' ? peer.certHash.trim() : '';
    if (/^[a-f0-9]{64}$/i.test(value)) return value.toLowerCase();
    if (!/^[A-Za-z0-9+/_-]{43}=?$/.test(value)) return null;
    try {
      const bytes = atob(value.replace(/-/g, '+').replace(/_/g, '/'));
      return bytes.length === 32 ? Array.from(bytes, byte => byte.charCodeAt(0).toString(16).padStart(2, '0')).join('') : null;
    } catch { return null; }
  }

  function describe(peer) {
    const hex = normalize(peer);
    if (!hex || !globalThis.crypto?.subtle) return Promise.resolve(null);
    if (cache.has(hex)) return cache.get(hex);
    const input = new Uint8Array(domain.length + 32);
    input.set(domain);
    input.set(hex.match(/../g).map(byte => parseInt(byte, 16)), domain.length);
    const result = crypto.subtle.digest('SHA-256', input).then(hash => {
      const bytes = new Uint8Array(hash);
      const hue = hues[bytes[0] % hues.length];
      return {hex, version: 3, hue,
        secondaryHue: (hue + [40, 75, 150, 190][bytes[1] % 4]) % 360,
        saturation: 62 + bytes[2] % 19, edge: edges[bytes[3] % edges.length],
        pattern: patterns[bytes[4] % patterns.length], pitch: 18 + bytes[5] % 17,
        angle: [30, 60, 120, 150][bytes[6] % 4],
        phaseX: bytes[7] % 24, phaseY: bytes[8] % 24};
    }).catch(() => {cache.delete(hex); return null;});
    cache.set(hex, result);
    if (cache.size > 512) cache.delete(cache.keys().next().value);
    return result;
  }

  function createCapsule(peer, options = {}) {
    const interactive = options.interactive !== false;
    const mark = QP.el(interactive ? 'button' : 'span', 'ci' + (interactive ? ' identity-mark' : ''));
    const body = QP.el('span', 'ci-body');
    const avatar = QP.el('span', 'ci-avatar'); avatar.setAttribute('aria-hidden', 'true');
    const name = QP.el('strong', 'ci-name');
    if (options.avatarId) avatar.id = options.avatarId;
    if (options.nameId) name.id = options.nameId;
    body.append(avatar);
    if (options.caption) {
      const copy = QP.el('span', 'ci-profile-copy');
      copy.append(name, QP.el('small', 'ci-caption', options.caption));
      body.append(copy);
    } else body.append(name);
    mark.append(body);
    capsules.set(mark, {avatar, name, interactive, hex: undefined, peer: null, options});
    if (interactive) {
      mark.type = 'button'; mark.setAttribute('aria-haspopup', 'dialog');
      mark.addEventListener('click', () => {
        const state = capsules.get(mark);
        showDialog(state.peer, mark, state.options);
      });
    }
    updateCapsule(mark, peer, options);
    return mark;
  }

  function updateCapsule(mark, peer = {}, options = {}) {
    const state = capsules.get(mark);
    if (!state) return;
    state.peer = {...peer}; state.options = {...state.options, ...options};
    const settings = state.options;
    const label = peer.name || 'Contacto';
    state.name.textContent = label;
    mark.dataset.size = ['compact', 'large'].includes(settings.size) ? settings.size : 'normal';
    if (QP.paintAvatar) QP.paintAvatar(state.avatar, peer, settings.snapshot || QP.state?.status, settings.slot || '');
    else state.avatar.textContent = QP.initials(label);
    if (!settings.showPresence) state.avatar.removeAttribute('data-user-presence');
    const hex = normalize(peer);
    const torIdentity = !!(peer.isTor || peer.networkType === 'Tor' || peer.onionAddress);
    const pendingTor = peer.isTrusted === false && torIdentity;
    mark.toggleAttribute('data-tor-identity', torIdentity);
    const identityTitle = hex ? (settings.showLatency ? 'Ver identidad y ping' : 'Ver huella del certificado') : 'La huella del certificado todavía no está disponible';
    mark.title = torIdentity ? `Identidad Tor · ${identityTitle}` : identityTitle;
    if (state.interactive) {
      mark.disabled = !hex;
      mark.setAttribute('aria-label', `Ver identidad de ${label}${hex ? '' : ' · certificado no disponible'}`);
      const presence = settings.showPresence && QP.userPresence?.(peer, settings.snapshot || QP.state?.status);
      const description = [torIdentity && 'Identidad Tor', presence?.label].filter(Boolean).join(' · ');
      if (description) mark.setAttribute('aria-description', description);
      else mark.removeAttribute('aria-description');
    }
    const visualHex = pendingTor ? null : hex;
    if (state.hex === visualHex) return;
    state.hex = visualHex;
    delete mark.dataset.identityVersion; delete mark.dataset.pattern; delete mark.dataset.edge;
    for (const property of visualProperties) mark.style.removeProperty(property);
    mark.dataset.identityState = 'pending';
    mark.removeAttribute('aria-busy');
    if (!visualHex) return;
    mark.setAttribute('aria-busy', 'true');
    describe(peer).then(identity => {
      // A late digest must never put the previous caller's identity on this capsule.
      if (state.hex !== visualHex) return;
      if (identity) {
        mark.style.setProperty('--ci-hue', identity.hue);
        mark.style.setProperty('--ci-secondary-hue', identity.secondaryHue);
        mark.style.setProperty('--ci-saturation', identity.saturation + '%');
        mark.style.setProperty('--ci-pitch', identity.pitch + 'px');
        mark.style.setProperty('--ci-angle', identity.angle + 'deg');
        mark.style.setProperty('--ci-phase-x', identity.phaseX + 'px');
        mark.style.setProperty('--ci-phase-y', identity.phaseY + 'px');
        mark.dataset.edge = identity.edge; mark.dataset.pattern = identity.pattern;
        mark.dataset.identityVersion = String(identity.version); mark.dataset.identityState = 'ready';
      }
      mark.removeAttribute('aria-busy');
    });
  }

  function mount(host, peer, options = {}) {
    if (!host) return null;
    let mark = host.firstElementChild;
    if (!capsules.has(mark)) { mark = createCapsule(peer, options); host.replaceChildren(mark); }
    else updateCapsule(mark, peer, options);
    return mark;
  }

  function findPeer(id, snapshot = QP.state?.status) {
    return (snapshot?.peers || []).find(peer => peer.id === id)
      || (snapshot?.savedPeers || []).find(peer => peer.id === id);
  }

  function appendDetails(host, peer) {
    const hex = normalize(peer);
    const visual = QP.el('div', 'identity-preview');
    visual.append(createCapsule(peer, {size: 'large', interactive: false}));
    host.append(visual);
    if (peer.hasNameCollision) host.append(QP.el('p', 'identity-name-warning',
      'El nombre coincide con un contacto guardado, pero su certificado es distinto. Comprueba su identidad antes de confiar.'));
    host.append(QP.el('p', 'identity-explanation',
      'Este dibujo sale de la huella y no cambia con el nombre ni la foto. Para confirmar la identidad, compara la huella completa por otro canal.'));
    const label = QP.el('h3', 'identity-fingerprint-label', 'Huella completa del certificado');
    const fingerprint = QP.el('code', 'identity-fingerprint');
    if (hex) {
      fingerprint.classList.add('identity-fingerprint-groups');
      for (const [index, group] of hex.toUpperCase().match(/.{4}/g).entries()) {
        if (index) fingerprint.append(' ');
        fingerprint.append(QP.el('span', '', group));
      }
    } else fingerprint.textContent = 'Certificado no disponible';
    host.append(label, fingerprint);
    if (hex) {
      const manual = QP.el('label', 'field identity-manual-copy', 'Copia esta huella manualmente');
      const value = QP.el('textarea', 'textarea mono');
      value.readOnly = true; value.rows = 2; value.value = hex.toUpperCase();
      value.spellcheck = false;
      manual.append(value); manual.hidden = true;
      const copy = QP.button('Copiar huella', '', async () => {
        if (!await QP.copy(hex.toUpperCase()) && manual.isConnected) {
          manual.hidden = false; value.focus(); value.select();
        }
      });
      copy.classList.add('identity-copy'); host.append(copy, manual);
    }
  }

  function showDialog(peer, opener, {showLatency = false} = {}) {
    const dialog = QP.el('dialog', 'identity-dialog');
    dialog.setAttribute('aria-labelledby', 'identityDialogTitle');
    const header = QP.el('div', 'identity-dialog-header');
    const title = QP.el('h2', '', `Identidad de ${peer.name || 'este contacto'}`);
    title.id = 'identityDialogTitle';
    const close = QP.closeButton(() => dialog.close());
    header.append(title, close); dialog.append(header);
    const photo = opener?.querySelector('.ci-avatar img');
    if (photo) {
      const preview = photo.cloneNode();
      preview.className = 'identity-photo';
      preview.alt = peer.name || 'Foto de contacto';
      const zoom = QP.button('Ampliar foto','sm',() => {
        const expanded = preview.classList.toggle('expanded');
        zoom.textContent = expanded ? 'Reducir foto' : 'Ampliar foto';
        zoom.setAttribute('aria-pressed',String(expanded));
      });
      const copy = QP.button('Copiar foto','sm',async () => {
        try {
          await preview.decode();
          const canvas = document.createElement('canvas');
          canvas.width = preview.naturalWidth; canvas.height = preview.naturalHeight;
          canvas.getContext('2d').drawImage(preview,0,0);
          const png = await new Promise(resolve=>canvas.toBlob(resolve));
          await navigator.clipboard.write([new ClipboardItem({'image/png':png})]);
          copy.textContent = 'Foto copiada';
        } catch {
          copy.textContent = 'No se pudo copiar';
          if (!tools.querySelector('a')) {
            const save = QP.el('a','btn sm','Guardar foto');
            save.href = preview.src;
            save.download = 'foto-contacto.avif';
            tools.append(save);
            save.focus();
          }
        }
      });
      const tools = QP.el('div','toolbar');
      tools.append(zoom,copy);
      dialog.append(preview,tools);
    }
    appendDetails(dialog, peer);
    let stopUpdates;
    if (showLatency) {
      const details = QP.el('dl', 'identity-latency');
      const label = QP.el('dt', '');
      const value = QP.el('dd', '');
      details.append(label, value);
      dialog.querySelector('.identity-preview').after(details);
      function renderLatency(current) {
        const ping = current?.ping;
        const measured = Number.isFinite(ping) && ping > 0;
        label.textContent = measured && !current.isQuicConnected ? 'Último ping' : 'Ping';
        value.textContent = measured ? `${ping.toLocaleString('es', {maximumFractionDigits: 1})} ms` : 'Pendiente';
        value.title = measured ? current.pingSource || 'Tiempo de ida y vuelta de la conexión' : '';
      }
      renderLatency(findPeer(peer.id) || peer);
      stopUpdates = QP.on('status_updated', snapshot => renderLatency(findPeer(peer.id, snapshot)));
    }
    document.body.append(dialog);
    dialog.addEventListener('close', () => {
      stopUpdates?.();
      dialog.remove();
      if (opener?.isConnected) opener.focus({preventScroll: true});
    }, {once: true});
    dialog.showModal(); close.focus();
  }

  QP.identity = {normalize, describe, createCapsule, updateCapsule, mount, findPeer, appendDetails, showDialog};
})();
