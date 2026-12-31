(() => {
  const $ = id => document.getElementById(id);
  let volumeVersion = null, granting = false;
  let peer = '', shares = [], selected = null, exploring = false, path = '', skip = 0, generation = 0, busy = false, poll = null;
  let incoming = false, remoteGroups = [], mounts = [], mountInfo = {}, unitsRendered, mounting = false, manual = null;
  let awaitingPeer = '';
  let refreshVersion = 0, suspendedFolder = null;
  const localId = '00000000-0000-0000-0000-000000000000';
  let cancelled = false, polling = false;
  let navigating = false;
  let pathContext = null;
  let byPerson = false, accessDraft = null, fileForGrant = null, pickedName = '';
  let sharesRendered, filesRendered;
  let automaticPending = false;
  let contactsLoaded = false;
  const android = () => !!window.__qp_is_android || QP.state.status?.platform === 'android';
  const canWrite = () => !navigating && selected && !selected.singleFile && !selected.volumeUnavailable && (!peer || selected.writable) && !exploring;
  const depositing = () => !!peer && !!selected?.uploadOnly;
  const permissionLabel = share => share.uploadOnly ? 'Solo depósito' : !share.writable ? 'Solo lectura'
    : share.canReplace === false ? 'Lectura y creación sin reemplazos' : 'Lectura y escritura';
  const unavailable = 'El disco está desconectado. El acceso sigue guardado.';
  const fileSize = new Intl.NumberFormat('es', {maximumFractionDigits:1});
  const sizeLabel = bytes => {
    const exponent = Math.min(3, Math.floor(Math.log(Math.max(1, bytes)) / Math.log(1024)));
    return fileSize.format(bytes / 1024 ** exponent) + ' ' + ['B', 'KiB', 'MiB', 'GiB'][exponent];
  };
  const node = (tag, text, cls) => { const n = document.createElement(tag); n.textContent = text; if (cls) n.className = cls; return n; };
  const status = (text, error = false) => {
    const region = $('diskStatus');
    if (region.textContent !== text) region.textContent = text;
    region.dataset.error = String(error);
  };
  const button = (text, fn) => { const b = node('button', text, 'btn sm'); b.type = 'button'; b.addEventListener('click', () => run(fn)); return b; };
  function showSharing(open) {
    $('diskQuickPanel').hidden = !open;
    $('diskShareToggle').setAttribute('aria-expanded', String(open));
    $('diskShareToggleLabel').textContent = open ? 'Cerrar opciones' : 'Enviar o recibir';
  }
  const expiresAfter = input => Number(input.value) ? new Date(Date.now() + Number(input.value) * 3600000).toISOString() : null;
  const recipientName = hash => [...$('diskRecipient').options].find(o => o.value === hash)?.textContent || 'Contacto autorizado';
  const filteredContact = () => {
    const hash = $('diskPersonFilter').value;
    return QP.state.status?.savedPeers?.find(p => p.certHash === hash && p.isTrusted !== false);
  };
  async function run(fn) { try { await fn(); } catch (e) { status(e.message, true); } }
  async function op(request, target = peer) {
    const signal = target && request.operation === 'shares' ? AbortSignal.timeout(10000) : undefined;
    const result = await QP.api('/api/virtual-disk/operation', {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:target || null,request}),signal}).catch(error => {
      error.code ??= error.details?.code;
      throw error;
    });
    if (!result.success) { const error = Error(result.error || 'Operación denegada'); error.code = result.code; throw error; }
    return result;
  }
  function contacts(snapshot) {
    const devices = $('diskDevice'), recipients = $('diskRecipient');
    if (!snapshot || !devices || busy || navigating) return;
    contactsLoaded = true;
    const contactsByHash = new Map();
    const excluded = new Set([...(snapshot.savedPeers || []), ...(snapshot.peers || [])]
      .filter(p => p.needsNewInvitation || p.isTrusted === false).map(p => p.certHash));
    for (const p of [...(snapshot.savedPeers || []), ...(snapshot.peers || [])]) {
      if (!p.certHash || excluded.has(p.certHash)) continue;
      const saved = contactsByHash.get(p.certHash);
      contactsByHash.set(p.certHash,{...saved,...p,name:saved?.name || p.savedName || p.name});
    }
    const trusted = [...contactsByHash.values()];
    const old = devices.value, recipient = recipients.value, person = $('diskPersonFilter').value;
    devices.replaceChildren(new Option('Elige un contacto', '')); recipients.replaceChildren(new Option('Elige un contacto', ''));
    const names = new Map();
    for (const p of trusted) names.set(p.name,(names.get(p.name) || 0) + 1);
    for (const p of trusted) {
      const label = (p.name || 'Contacto') + (names.get(p.name) > 1 ? ' · ' + p.certHash.slice(-6) : '');
      if (p.id) devices.add(new Option(label,p.id));
      recipients.add(new Option(label,p.certHash));
    }
    if ([...devices.options].some(o => o.value === old)) devices.value = old;
    if (peer && !trusted.some(p => p.id === peer)) {
      resetLocation();
      status('El contacto seleccionado ya no está disponible.');
      run(refresh);
    }
    if ([...recipients.options].some(o => o.value === recipient)) recipients.value = recipient;
    if (!trusted.length) recipients.replaceChildren(new Option('No hay contactos autorizados', ''));
    $('diskGrantRecipient').replaceChildren(...[...recipients.options].map(o => o.cloneNode(true)));
    $('diskPersonFilter').replaceChildren(new Option('Todos los contactos', ''), ...[...recipients.options].filter(o => o.value).map(o => o.cloneNode(true)));
    if ([...$('diskPersonFilter').options].some(o => o.value === person)) $('diskPersonFilter').value = person;
    controls();
  }
  const deviceName = id => [...$('diskDevice').options].find(o => o.value === id)?.textContent || 'Contacto';
  const unitFor = (id, share) => mounts.find(m => m.peerId === (id || localId) && m.shareId === share);
  const post = (route, body) => QP.api('/api/virtual-disk/' + route, {
    method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(body)
  });
  const icon = name => {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    const use = document.createElementNS(svg.namespaceURI, 'use');
    svg.setAttribute('class', 'icon ui-icon'); svg.setAttribute('aria-hidden', 'true');
    use.setAttribute('href', '#disk-icon-' + name); svg.append(use);
    return svg;
  };
  function resetLocation() {
    suspendedFolder = null;
    generation++; peer = ''; awaitingPeer = ''; selected = null; exploring = false; fileForGrant = null;
    path = ''; skip = 0; shares = []; remoteGroups = []; sharesRendered = null;
    $('diskShares').replaceChildren(); $('diskFiles').replaceChildren();
    $('diskMore').hidden = true; $('diskExplore').hidden = true;
    $('diskQueue').replaceChildren(); $('diskTransfer').textContent = '';
    status(''); controls();
  }
  let inventoryVersion = 0;
  async function loadMounts() {
    const version = ++inventoryVersion;
    const info = await post('mounts', {});
    if (version !== inventoryVersion) return;
    mountInfo = info;
    mounts = mountInfo.mounts || [];
    renderUnits();
  }
  function renderUnits() {
    const snapshot = JSON.stringify([mounts, mounts.map(m => deviceName(m.peerId)), mounting, mountInfo.warning, android()]);
    if (unitsRendered === snapshot) return;
    unitsRendered = snapshot;
    $('diskUnits').hidden = android() || (!mounts.length && !mountInfo.warning);
    $('diskUnitsTitle').textContent = 'Mis unidades (' + mounts.length + ')';
    const container = $('diskUnitList');
    container.replaceChildren();
    if (mountInfo.warning) container.append(node('p', mountInfo.warning));
    for (const m of mounts) {
      const row = node('div', '', 'disk-unit'), detail = node('div');
      detail.append(node('strong', m.name), node('small', [
        m.peerId === localId ? 'Este dispositivo' : deviceName(m.peerId), m.drive || (m.active ? 'WebDAV local' : ''),
        m.automatic ? 'Automático' : '', m.problem
      ].filter(Boolean).join(' · ')));
      const disconnect = button(unmountLabel(m), () => changeMount('unmount', m.peerId, m.shareId));
      disconnect.disabled = mounting;
      row.append(detail);
      if (m.drive) row.append(openDrive(m));
      row.append(disconnect); container.append(row);
    }
  }
  function unmountLabel(unit) {
    return unit.removalPending ? 'Reintentar desmontaje' : unit.automatic ? 'Desmontar y olvidar' : 'Desmontar';
  }
  function openDrive(unit) {
    return button('Abrir unidad', () => post('open-mount', {peerId:unit.peerId, shareId:unit.shareId}));
  }
  async function changeMount(route, id, shareId, enabled) {
    if (mounting) return;
    mounting = true; renderUnits(); renderShares();
    try {
      const result = await post(route, {peerId:id || null, shareId, enabled, native:true}).catch(error => {
        if (error.details?.code === 'RemovalPending' || error.details?.code === 'PreferenceError') return error.details;
        throw error;
      });
      if (result.success === false || result.code === 'RemovalPending') {
        if (manual?.id === id && manual.shareId === shareId) manual = null;
        await loadMounts();
        status(result.error || 'No se pudo confirmar la operación.', true);
        return;
      }
      if (route === 'mount' && result.code !== 'Mounted' && result.mountUrl)
        manual = {id, shareId, url:result.mountUrl};
      else if (manual?.id === id && manual.shareId === shareId && route !== 'automount') manual = null;
      await loadMounts();
      status(route === 'unmount' ? 'Unidad desconectada.' : route === 'automount'
        ? enabled ? 'Montaje automático activado.' : 'Montaje automático desactivado.'
        : result.code === 'Mounted' ? 'Unidad montada en el sistema.' : 'Usa la dirección privada con un cliente WebDAV.');
    } finally { mounting = false; renderUnits(); renderShares(); }
  }
  function suspendFolder(denied) {
    if (selected && !denied) suspendedFolder = {peer, id:selected.id, path};
    if (denied) suspendedFolder = null;
    selected = null; exploring = false; path = ''; skip = 0; filesRendered = null; fileForGrant = null;
    $('diskMore').hidden = true;
    $('diskFiles').replaceChildren(node('p', denied ? 'El acceso ha caducado o ha sido revocado.'
      : 'Contacto desconectado. Vuelve a conectar para ver sus archivos.'));
  }
  async function refreshIncoming(epoch, version, refreshFiles) {
    const current = () => incoming && epoch === generation && version === refreshVersion;
    const allowed = id => [...$('diskDevice').options].some(o => o.value === id);
    const ids = (mountInfo.connectedPeers || []).filter(allowed);
    ids.sort((a,b) => deviceName(a).localeCompare(deviceName(b),'es'));
    remoteGroups = remoteGroups.filter(g => ids.includes(g.id));
    shares = remoteGroups.flatMap(g => g.shares);
    $('diskExplore').hidden = !remoteGroups.some(g => g.id === peer && g.canExplore);
    if (peer && !ids.includes(peer) && (selected || exploring)) suspendFolder(!allowed(peer));
    renderShares(); controls();
    const queue = ids.filter(id => id !== peer);
    if (ids.includes(peer)) queue.unshift(peer);
    async function worker() {
      while (current() && queue.length) {
        const id = queue.shift();
        let group;
        try {
          const reply = await op({operation:'shares'}, id);
          group = {id, canExplore:reply.canExplore, shares:(reply.shares || []).map(s => ({...s, owner:id}))};
        } catch (error) {
          group = {id, error:true, denied:error.code === 'Denied', shares:[]};
        }
        if (!current()) return;
        if (!allowed(id)) group = {id, denied:true, error:true, shares:[]};
        remoteGroups = remoteGroups.filter(g => g.id !== id);
        if (allowed(id)) remoteGroups.push(group);
        remoteGroups.sort((a,b) => ids.indexOf(a.id) - ids.indexOf(b.id));
        shares = remoteGroups.flatMap(g => g.shares);
        let reload = false;
        if (id === peer) {
          $('diskExplore').hidden = !group.canExplore;
          const resume = suspendedFolder?.peer === id ? suspendedFolder : null;
          const wanted = selected?.id || resume?.id;
          if (group.error && (wanted || exploring)) suspendFolder(group.denied);
          else if (wanted) {
            const access = group.shares.find(s => s.id === wanted);
            if (!access) suspendFolder(true);
            else {
              const changed = selected && (selected.writable !== access.writable || selected.allowDelete !== access.allowDelete ||
                selected.uploadOnly !== access.uploadOnly || selected.volumeUnavailable !== access.volumeUnavailable);
              selected = access;
              if (resume) { path = resume.path; suspendedFolder = null; }
              if (access.uploadOnly) path = '';
              if (changed) { $('diskFiles').replaceChildren(); filesRendered = null; }
              reload = resume || changed || (refreshFiles && skip <= 200);
            }
          } else if (exploring && !group.canExplore) suspendFolder(true);
        }
        if (awaitingPeer === id && !group.error) { awaitingPeer = ''; status(''); }
        renderShares(); controls();
        if (reload && !busy && !navigating) {
          try { await list(false, true); }
          catch (error) {
            if (current() && id === peer) {
              suspendFolder(error.code === 'Denied');
              controls(); renderShares(); status(error.message, true);
            }
          }
        }
      }
    }
    await Promise.all(Array.from({length:Math.min(4, queue.length)}, worker));
  }
  async function refresh(refreshFiles = false) {
    if (navigating) return;
    const epoch = generation, version = ++refreshVersion;
    await loadMounts();
    if (epoch !== generation || version !== refreshVersion) return;
    if (incoming) {
      if (!refreshFiles) status('');
      return refreshIncoming(epoch, version, refreshFiles);
    }
    const result = await op({operation:'shares'}, '');
    if (epoch !== generation || version !== refreshVersion) return;
    shares = result.shares || [];
    $('diskExplore').hidden = !result.canExplore || (!incoming && android());
    if (exploring && !result.canExplore) { exploring = false; path = ''; $('diskFiles').replaceChildren(); }
    if (selected) {
      selected = shares.find(s => s.id === selected.id && (s.owner || '') === peer) || null;
      if (!selected) {
        path = ''; $('diskMore').hidden = true;
        $('diskFiles').replaceChildren(node('p', 'El acceso ha caducado o ha sido revocado.'));
      }
    }
    renderShares(); controls();
    if (!refreshFiles) {
      awaitingPeer = ''; status('');
    }
    if (refreshFiles && selected && !exploring && skip <= 200) await list(false, true);
  }
  async function pollVisibleDisk() {
    if (document.hidden || document.body.dataset.page !== 'virtual-disk' || busy || navigating || mounting || polling || $('diskAccessDialog').open) return;
    polling = true;
    try { await run(() => refresh(true)); }
    finally { polling = false; }
  }
  async function enter(url = location.href) {
    if (busy) return;
    const receivedShare = new URL(url, location.origin).searchParams.get('share');
    if (receivedShare) {
      incoming = false;
      peer = ''; $('diskDevice').value = ''; generation++; selected = null; exploring = false; path = '';
      await refresh(); selected = shares.find(s => s.id === receivedShare) || null;
      if (selected) { await list(); renderShares(); }
      return;
    }
    const requested = new URL(url, location.origin).searchParams.get('shareWith');
    const contact = [...(QP.state.status?.peers || []), ...(QP.state.status?.savedPeers || [])].find(p => p.id === requested && p.isTrusted !== false);
    if (contact?.certHash) {
      incoming = false;
      peer = ''; $('diskDevice').value = ''; $('diskRecipient').value = contact.certHash;
      showSharing(true);
      generation++; selected = null; exploring = !android(); path = '';
      await refresh(); if (exploring) await list(); status('Elige archivos o una carpeta para compartir con '+(contact.name || 'este contacto')+'.');
    } else await refresh();
  }
  function renderShares() {
    const person = byPerson && !incoming ? $('diskPersonFilter').value : '';
    const snapshot = JSON.stringify([incoming, remoteGroups.map(g => [g.id, deviceName(g.id), g.canExplore, g.error]), mounts, mounting, manual, peer, byPerson, person, selected?.id, busy, navigating, android(), shares, shares.map(s => recipientName(s.recipient))]);
    if (snapshot === sharesRendered) return;
    sharesRendered = snapshot;
    $('diskShares').replaceChildren();
    const visible = shares.filter(s => !person || s.recipient === person);
    if (!incoming) {
      visible.sort((a, b) => {
        const byName = (a.name || '').localeCompare(b.name || '', 'es');
        return byPerson
          ? recipientName(a.recipient).localeCompare(recipientName(b.recipient), 'es') || a.recipient.localeCompare(b.recipient) || byName
          : byName || (a.root || '').localeCompare(b.root || '', 'es') || recipientName(a.recipient).localeCompare(recipientName(b.recipient), 'es');
      });
    }
    if (!visible.length && (!incoming || !remoteGroups.length)) {
      const empty = node('p', '', 'disk-empty-state disk-empty-folder');
      empty.append(
        node('strong', person ? 'Sin accesos vigentes' : incoming ? 'Sin conexiones' : 'Sin accesos activos'),
        node('span', person ? 'Selecciona otro contacto.' : incoming
          ? 'Elige un contacto para ver sus carpetas.'
          : 'Aquí verás quién tiene acceso a tus archivos.')
      );
      $('diskShares').append(empty);
    }
    const renderRow = s => {
      const owner = s.owner || '', active = peer === owner && selected?.id === s.id;
      const row = node('div', '', 'disk-share'); row.dataset.selected = String(active);
      const choose = button('', () => navigate('', s, false, owner));
      choose.dataset.location = JSON.stringify([owner, s.id]);
      choose.classList.add('disk-name');
      if (active) choose.setAttribute('aria-current', 'true');
      choose.disabled = busy || navigating;
      const detail = node('span');
      detail.append(node('strong', s.name), node('small', [
        !incoming && !byPerson ? recipientName(s.recipient) : '', permissionLabel(s), s.allowDelete ? 'Borrado' : ''
      ].filter(Boolean).join(' · ')));
      if (!incoming && s.root && !s.root.startsWith('content://')) detail.append(node('small', s.root, 'disk-root'));
      if (s.volumeUnavailable) detail.append(node('small', 'Disco desconectado', 'disk-offline'));
      const unit = unitFor(owner, s.id);
      if (unit && !android()) detail.append(node('small', unit.problem || unit.drive || (unit.automatic ? 'Montaje automático' : 'WebDAV local'), 'disk-mounted'));
      choose.append(icon(s.singleFile ? 'file' : 'folder'), detail);
      row.append(choose); $('diskShares').append(row);
    };
    if (incoming) {
      for (const group of remoteGroups) {
        const heading = node('h3', deviceName(group.id), 'disk-person-heading');
        $('diskShares').append(heading);
        if (group.canExplore) {
          const explore = button('Explorar equipo', () => navigate('', null, true, group.id));
          explore.disabled = busy || navigating;
          $('diskShares').append(explore);
        }
        if (!group.shares.length) $('diskShares').append(node('p', group.error ? 'Sin respuesta' : 'Sin carpetas compartidas', 'muted'));
        group.shares.forEach(renderRow);
      }
    } else {
      let group;
      visible.forEach(s => {
        if (byPerson && group !== s.recipient) {
          group = s.recipient;
          $('diskShares').append(node('h3', recipientName(group), 'disk-person-heading'));
        }
        renderRow(s);
      });
    }
    const row = $('diskActions'), s = selected, target = peer;
    row.replaceChildren();
    $('diskMountOptions').hidden = true; $('diskMountPanel').hidden = true;
    $('diskMountPath').value = '';
    if (!s || exploring) return;
    if (!peer) row.append(button('Editar acceso', () => {
      if (busy || navigating) return;
      accessDraft = s;
      $('diskAccessTarget').textContent = s.name + ' · ' + recipientName(s.recipient) + ' · ' + permissionLabel(s);
      $('diskAccessPermission').value = s.uploadOnly ? 'deposit' : s.writable ? 'write' : 'read';
      $('diskAccessPermission').options.namedItem('diskDepositPermission').hidden = !s.uploadOnly;
      $('diskAccessPermission').disabled = !!(s.singleFile || s.uploadOnly);
      $('diskAccessDelete').checked = s.allowDelete;
      $('diskAccessDelete').disabled = !s.writable || s.uploadOnly;
      $('diskAccessExpiry').value = 'keep';
      $('diskAccessDialog').showModal();
    }));
    if (!peer || s.administratorGrant) row.append(button('Revocar', async () => {
      if (busy || navigating) return;
      if (!await QP.confirmAction({title:'¿Revocar el acceso?',message:'Se cerrarán las transferencias abiertas de «' + s.name + '».',confirmLabel:'Revocar acceso',danger:true})) return;
      await op({operation:'revoke',shareId:s.id},target);
      if (target === peer) await refresh();
    }));
    if (!android() && !s.volumeUnavailable && !depositing()) {
      const unit = unitFor(target, s.id);
      if (!unit?.drive && !unit?.removalPending) {
        const mount = button(mounting ? 'Montando…' : unit?.active ? 'Reintentar montaje' : 'Montar unidad',
          () => changeMount('mount', target, s.id));
        mount.prepend(icon('drive')); mount.classList.add('accent'); row.append(mount);
      }
      if (unit) {
        if (unit.drive) row.append(node('strong', unit.drive, 'disk-mounted'), openDrive(unit));
        row.append(button(unmountLabel(unit), () => changeMount('unmount', target, s.id)));
      }
      $('diskMountOptions').hidden = !incoming;
      $('diskAutoLabel').hidden = !mountInfo.autoSupported;
      if (!mounting) $('diskAutoMount').checked = !!unit?.automatic;
      $('diskAutoMount').disabled = mounting || busy || navigating || !!unit?.removalPending;
      $('diskAutoHelp').textContent = [
        unit?.problem, mountInfo.linux ? 'La unidad de Linux es de solo lectura y requiere rclone y FUSE.' : unit?.drive ? '' : 'Windows necesita WebClient.',
        unit?.automatic ? 'Para conectar sin avisos, el propietario debe permitir la conexión automática.' : ''
      ].filter(Boolean).join(' ');
      if (manual?.id === target && manual.shareId === s.id && !unit?.drive) {
        $('diskMountPanel').hidden = false; $('diskMountPath').value = manual.url;
        $('diskMountStatus').textContent = 'No se pudo montar la unidad. Abre esta dirección en un cliente WebDAV local.';
      }
    }
    for (const action of row.querySelectorAll('button')) action.disabled = mounting || busy || navigating;
  }
  function controls() {
    const locked = busy || navigating || granting;
    // Polls must not replace an unfinished path, including after focus moves away.
    const context = JSON.stringify([peer, selected?.id, exploring, path, generation]);
    if (context !== pathContext) { $('diskPath').value = path; pathContext = context; }
    $('diskGrantPanel').hidden = !exploring;
    $('diskGrantRemoteHelp').hidden = !peer;
    $('diskGrantRecipientField').hidden = !!peer;
    $('diskGrantRecipient').value = $('diskRecipient').value;
    $('diskGrantRecipient').disabled = locked;
    $('diskShareToggle').hidden = incoming;
    $('diskExplore').hidden ||= incoming || android();
    $('diskPeerPanel').hidden = !incoming;
    $('diskBackToList').hidden = !selected && !exploring;
    $('diskBackToList').disabled = locked;
    $('diskConnect').hidden = !incoming;
    $('diskOutgoing').setAttribute('aria-pressed', String(!incoming));
    $('diskIncoming').setAttribute('aria-pressed', String(incoming));
    $('diskSharesTitle').textContent = incoming ? 'Contactos' : 'Mis accesos';
    $('diskFilesTitle').textContent = exploring ? (peer ? deviceName(peer) : 'Este dispositivo') : selected?.name || 'Archivos';
    $('diskEmptyTitle').textContent = shares.length ? 'Selecciona una carpeta' : incoming ? 'Abre las carpetas de un contacto' : 'Comparte una carpeta';
    $('diskEmptyHint').textContent = shares.length ? 'Elige un acceso de la lista para ver su contenido.' : incoming
      ? 'Conecta con uno o varios contactos para ver sus archivos aquí.'
      : 'Elige una ubicación y decide quién puede abrir o modificar sus archivos.';
    $('diskStart').hidden = !!shares.length || (!incoming && !android() && $('diskExplore').hidden);
    $('diskStart').textContent = incoming ? 'Elegir contacto' : 'Elegir carpeta';
    if (incoming && !$('diskQuickPanel').hidden) showSharing(false);
    $('diskOrganize').hidden = incoming;
    $('diskPersonFilterField').hidden = !byPerson;
    $('diskByResource').setAttribute('aria-pressed', String(!byPerson));
    $('diskByPerson').setAttribute('aria-pressed', String(byPerson));
    const contact = filteredContact();
    $('diskAutomaticPanel').hidden = !byPerson || !!peer || !contact;
    if (contact && automatic.certHash !== contact.certHash) void loadAutomatic(contact.certHash);
    $('diskAutomatic').disabled = locked || automaticPending || !automatic.effect;
    if (!automaticPending) $('diskAutomatic').checked = automatic.effect === 'allow';
    $('diskAutomaticHelp').textContent = automatic.effect === 'deny' ? 'Ahora no puede conectar: lo tienes denegado en sus permisos.' : 'Se aplican los permisos de cada recurso.';
    $('diskPickFolder').hidden = incoming || !android();
    $('diskUploadLabel').hidden = !canWrite() || locked;
    $('diskFolderUploadLabel').hidden = !canWrite() || locked || android() || depositing();
    $('diskDropHint').hidden = !canWrite() || android();
    $('diskMkdir').hidden = !canWrite() || locked || depositing();
    const canBrowse = (!!selected && !selected.singleFile && !depositing()) || exploring, hasRecipient = !!$('diskRecipient').value;
    $('diskPathForm').hidden = !canBrowse || (exploring && !peer && android());
    $('diskUp').hidden = $('diskPathForm').hidden || !path;
    $('diskUp').disabled = locked || !canBrowse || !path;
    const file = exploring ? fileForGrant : null;
    $('diskFilesLocation').textContent = exploring ? (android() && !peer ? pickedName : 'Abre una carpeta o introduce su ruta para compartirla.') : selected ? [peer ? deviceName(peer) : 'Para ' + recipientName(selected.recipient), permissionLabel(selected), selected.allowDelete ? 'Puede borrar' : '', selected.expiresUtc ? 'Hasta ' + new Date(selected.expiresUtc).toLocaleString() : 'Hasta revocar'].filter(Boolean).join(' · ') : '';
    $('diskFilesLocation').hidden = !selected && !exploring;
    $('diskPermission').disabled = !!file || locked;
    $('diskAllowDelete').disabled = !!file || $('diskPermission').value !== 'write' || locked;
    const root = !file && (/^[a-z]:[\\/]?$/i.test(path) || path === '/');
    $('diskGrantTitle').textContent = root ? 'Compartir toda la unidad ' + path : file ? 'Compartir archivo' : 'Compartir carpeta';
    $('diskGrantScope').textContent = file ? file.name + ' · Solo lectura'
      : 'Incluye los archivos y subcarpetas actuales y futuros de ' + (path.startsWith('content://') ? pickedName || 'la carpeta seleccionada' : path) + '.';
    const missingRecipient = !peer && !hasRecipient;
    if (!file && !path) $('diskGrantScope').textContent = 'Elige una unidad o abre una carpeta. Puedes elegir primero el contacto.';
    else if (missingRecipient) $('diskGrantScope').textContent += ' Falta elegir el contacto.';
    else if (!peer) $('diskGrantScope').textContent += ' Para ' + recipientName($('diskRecipient').value) + ' · ' + $('diskExpiry').selectedOptions[0].textContent;
    $('diskGrant').textContent = missingRecipient ? 'Elegir contacto' : !file && !path ? 'Elegir ubicación' : root ? 'Compartir toda la unidad' : file ? 'Compartir este archivo' : 'Compartir carpeta seleccionada';
    for (const id of ['diskDevice','diskRecipient','diskExchangeExpiry','diskSend','diskReceive','diskPickFolder','diskExplore','diskRefresh','diskConnect','diskPath']) $(id).disabled = locked;
    $('diskPath').disabled = locked || !canBrowse;
    $('diskGo').disabled = locked || !canBrowse;
    $('diskOutgoing').disabled = $('diskIncoming').disabled = locked;
    const connected = remoteGroups.some(g => g.id === $('diskDevice').value && !g.error);
    $('diskConnect').disabled = locked || !$('diskDevice').value || connected;
    $('diskConnect').textContent = connected ? 'Conectado' : 'Conectar';
    for (const id of ['diskSend','diskReceive']) $(id).disabled = locked || !hasRecipient;
    $('diskGrant').disabled = locked;
    QP.syncPeerChoice?.('diskGrantRecipient');
    QP.syncPeerChoice?.('diskRecipient');
    const hasAvailableRecipients = hasRecipient || [...$('diskRecipient').options].some(option => option.value);
    $('diskRecipientHelp').textContent = !contactsLoaded || hasRecipient ? '' : hasAvailableRecipients
      ? 'Selecciona un contacto para compartir archivos o activar la recepción.'
      : 'Necesitas un contacto autorizado para compartir o activar la recepción.';
    $('diskRecipientActions').hidden = hasAvailableRecipients || !contactsLoaded;
    $('diskRecipient').disabled = locked || !contactsLoaded;
    $('diskReviewContacts').hidden = !(QP.state.status?.peers || []).some(contact => contact.isTrusted === false);
    $('diskCancel').hidden = !busy; $('diskCancel').disabled = cancelled;
  }
  async function navigate(nextPath, nextShare = selected, nextExploring = exploring, nextPeer = peer) {
    if (busy || navigating || (!nextShare && !nextExploring)) return;
    suspendedFolder = null;
    const active = document.activeElement;
    const enteredFromList = $('diskShares').contains(active) || $('diskFiles').contains(active);
    const previous = {peer, path, selected, exploring, fileForGrant, volumeVersion, nodes: Array.from($('diskFiles').childNodes)};
    const epoch = ++generation;
    if (incoming && !nextPeer) return;
    status('');
    if (peer !== nextPeer || selected?.id !== nextShare?.id) {
      $('diskQueue').replaceChildren(); $('diskTransfer').textContent = '';
    }
    if (!nextExploring || peer !== nextPeer || !path || path.slice(0,2).toLowerCase() !== nextPath.slice(0,2).toLowerCase())
      volumeVersion = null;
    peer = nextPeer; path = nextPath; selected = nextShare; exploring = nextExploring; fileForGrant = null;
    navigating = true;
    renderShares();
    $('diskFiles').replaceChildren(node('p', 'Cargando archivos…', 'muted'));
    controls();
    try {
      await list();
      if (epoch === generation && enteredFromList) {
        const heading = $('diskFilesTitle');
        heading.focus({preventScroll:true});
        if (matchMedia('(max-width: 760px)').matches) $('diskBackToList').scrollIntoView({block:'start'});
      }
    }
    catch (error) {
      if (epoch === generation) {
        if (error.code === 'Denied' && incoming) suspendFolder(true);
        else {
          peer = previous.peer; path = previous.path; selected = previous.selected; exploring = previous.exploring; fileForGrant = previous.fileForGrant; volumeVersion = previous.volumeVersion;
          $('diskFiles').replaceChildren(...previous.nodes);
        }
        controls(); renderShares();
      }
      throw error;
    }
    finally { navigating = false; controls(); renderShares(); }
  }
  async function list(append = false, keepStable = false) {
    if (!exploring && !selected) return;
    if (selected?.volumeUnavailable) {
      filesRendered = null;
      $('diskFiles').replaceChildren(node('p', unavailable, 'muted'));
      $('diskMore').hidden = true;
      controls();
      return;
    }
    const epoch = generation;
    const result = await op({operation:exploring?'explore':'list',shareId:selected?.id,path,skip:append ? skip : 0,
      version:exploring && path && volumeVersion || undefined});
    if (epoch !== generation) return;
    volumeVersion = exploring && path ? result.version || null : null;
    const entries = result.entries || [];
    const snapshot = append ? null : JSON.stringify([epoch, selected?.writable, selected?.allowDelete, selected?.uploadOnly, android(), result.more, entries]);
    if (keepStable && snapshot === filesRendered) return;
    filesRendered = snapshot;
    if (!append) { skip = 0; $('diskFiles').replaceChildren(); }
    for (const entry of entries) {
      const row = node('div', '', 'disk-file');
      const name = node(entry.directory ? 'button' : 'span', entry.name, 'disk-name');
      if (entry.directory) name.classList.add('disk-folder-name');
      if (entry.directory) { name.type = 'button'; name.addEventListener('click', () => run(() => navigate(entry.path))); }
      name.prepend(icon(entry.directory ? 'folder' : 'file'));
      row.append(name);
      if (entry.directory && exploring && (!android() || peer)) row.append(button(!path ? 'Elegir unidad' : 'Elegir carpeta', async () => {
        await navigate(entry.path);
        $('diskGrantTitle').focus();
      }));
      if (!entry.directory && Number.isFinite(entry.length)) row.append(node('span', sizeLabel(entry.length), 'disk-file-size'));
      if (!entry.directory && exploring && (!android() || peer)) row.append(button('Elegir archivo', () => {
        fileForGrant = entry;
        controls();
        $('diskGrantPanel').scrollIntoView({block:'nearest'});
        $('diskExpiry').focus({preventScroll:true});
      }));
      if (!entry.directory && !exploring) {
        if (android()) {
          const destinationPeer = peer, shareId = selected.id;
          row.append(button('Guardar en el móvil', async () => {
            status('Elige dónde guardar '+entry.name+'.');
            const reply = await QP.api('/api/virtual-disk/save',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:destinationPeer||null,shareId,path:entry.path})});
            if (!reply.success) throw Error(reply.error || 'No se pudo guardar el archivo.');
            status('Archivo guardado y verificado: '+entry.name);
          }));
        } else {
          const link = node('a','Descargar','btn sm'); link.href = '/api/virtual-disk/download?' + new URLSearchParams({peerId:peer || '00000000-0000-0000-0000-000000000000',shareId:selected.id,path:entry.path}); link.download = entry.name; row.append(link);
        }
      }
      if (!exploring && selected?.allowDelete) row.append(button('Borrar', async () => {
        if (busy) return;
        const epoch = generation, target = peer, shareId = selected.id;
        if (!await QP.confirmAction({
          title: entry.directory ? '¿Borrar la carpeta?' : '¿Borrar el archivo?',
          message: `Se borrará «${entry.name}» de la carpeta compartida.`,
          confirmLabel: 'Borrar',
          danger: true
        })) return;
        if (epoch !== generation || selected?.id !== shareId || busy) return;
        let version = null;
        if (!entry.directory) {
          const read = await op({operation:'open-read',shareId,path:entry.path}, target);
          version = read.version;
          await op({operation:'close',transferId:read.transferId}, target);
        }
        await op({operation:'delete',shareId,path:entry.path,version}, target);
        if (epoch === generation) await list();
      }));
      $('diskFiles').append(row);
    }
    if (!entries.length && !append) $('diskFiles').append(node('p', depositing() ? 'Puedes dejar archivos en esta bandeja. Solo el propietario ve su contenido.' : 'La carpeta está vacía.','muted'));
    skip += entries.length; $('diskMore').hidden = !result.more; controls();
  }
  async function upload(files) {
    files = Array.from(files || []);
    if (!files.length || !canWrite() || busy) return;
    const target = peer, shareId = selected.id, base = path, epoch = generation;
    busy = true; cancelled = false; controls(); $('diskProgress').hidden = false; $('diskProgress').value = 0;
    const total = files.reduce((sum, file) => sum + file.size, 0);
    let completedBytes = 0, completedFiles = 0, failed = 0;
    const directories = new Set();
    $('diskQueue').replaceChildren();
    const rows = files.map(file => { const row = node('li', file.webkitRelativePath || file.name); row.dataset.state = 'pending'; $('diskQueue').append(row); return row; });
    const checkCancelled = () => { if (cancelled) throw Error('Envío cancelado'); };
    try {
      for (let index = 0; index < files.length; index++) {
        if (cancelled) break;
        const file = files[index], row = rows[index];
        const relative = file.webkitRelativePath || file.name;
        let transfer = null;
        try {
          checkCancelled();
          if (file.size > 10737418240) throw Error('El límite por archivo es de 10 GiB.');
          const parts = relative.split('/');
          if (parts.some(part => !part || part === '.' || part === '..' || /[\\:\x00]/.test(part))) throw Error('Ruta de archivo no válida.');
          for (let count = 1; count < parts.length; count++) {
            const folder = [base, ...parts.slice(0,count)].filter(Boolean).join('/');
            if (directories.has(folder)) continue;
            checkCancelled();
            try { await op({operation:'mkdir',shareId,path:folder},target); }
            catch (e) { if (e.code !== 'Conflict') throw e; await op({operation:'list',shareId,path:folder},target); }
            directories.add(folder);
          }
          const destination = [base, relative].filter(Boolean).join('/');
          row.dataset.state = 'active'; row.textContent = relative+' · Enviando';
          try { transfer = (await op({operation:'begin-write',shareId,path:destination,length:file.size},target)).transferId; }
          catch (e) {
            if (e.code === 'Conflict' && selected?.canReplace === false)
              throw Error('Esta carpeta no admite reemplazos. Envía el archivo con otro nombre.');
            if (depositing() || e.code !== 'Conflict' || !await QP.confirmAction({
              title: '¿Reemplazar el archivo?',
              message: `Ya existe «${relative}» en la carpeta de destino.`,
              confirmLabel: 'Reemplazar archivo',
              danger: true
            })) throw e;
            checkCancelled();
            const read = await op({operation:'open-read',shareId,path:destination},target);
            await op({operation:'close',transferId:read.transferId},target);
            checkCancelled();
            transfer = (await op({operation:'begin-write',shareId,path:destination,length:file.size,version:read.version},target)).transferId;
          }
          for (let offset = 0; offset < file.size; offset += 131072) {
            checkCancelled();
            const bytes = new Uint8Array(await file.slice(offset,offset+131072).arrayBuffer());
            let binary = ''; for (let i=0;i<bytes.length;i+=8192) binary += String.fromCharCode(...bytes.subarray(i,i+8192));
            checkCancelled();
            await op({operation:'write',transferId:transfer,offset,data:btoa(binary)},target);
            $('diskProgress').value = total ? (completedBytes+offset+bytes.length)/total : 0;
            $('diskTransfer').textContent = 'Enviando '+(index+1)+' de '+files.length+' · '+file.name+' · '+Math.round((offset+bytes.length)/file.size*100)+'%';
          }
          checkCancelled();
          await op({operation:'commit',transferId:transfer},target); transfer = null;
          completedFiles++; row.dataset.state = 'done'; row.textContent = relative+' · Guardado y verificado';
        } catch (e) {
          row.dataset.state = cancelled ? 'cancelled' : 'error'; row.textContent = relative+' · '+e.message;
          if (!cancelled) failed++;
        } finally {
          completedBytes += file.size;
          if (transfer) try { await op({operation:'close',transferId:transfer},target); } catch {}
        }
      }
      for (const row of rows) if (row.dataset.state === 'pending') { row.dataset.state = 'cancelled'; row.textContent += ' · Cancelado'; }
      $('diskTransfer').textContent = completedFiles+' de '+files.length+' archivos guardados y verificados'+(failed?' · '+failed+' con error':'')+(cancelled?' · Envío cancelado':'');
      status(cancelled ? 'Envío cancelado. Los archivos completados se conservan.' : failed ? 'Revisa los archivos con error antes de volver a enviarlos.' : 'Transferencia terminada. El contacto puede abrir los archivos desde su disco virtual.', failed > 0);
    } finally {
      busy = false; $('diskProgress').hidden = true;
      for (const id of ['diskUpload','diskFolderUpload','diskSendFiles']) $(id).value = '';
      controls();
      if (epoch === generation) await list();
    }
  }
  async function prepareExchange(operation) {
    if (busy) throw Error('Espera a que termine el envío actual.');
    const recipient = $('diskRecipient').value;
    if (!recipient) throw Error('Añade o autoriza un contacto antes de compartir.');
    const expiry = $('diskExchangeExpiry');
    const expiresUtc = expiresAfter(expiry), duration = expiry.selectedOptions[0].textContent;
    busy = true; controls(); $('diskCancel').hidden = true;
    try {
      const reply = await op({operation,recipient,expiresUtc},'');
      peer = ''; $('diskDevice').value = ''; generation++; selected = reply.shares[0]; exploring = false; path = '';
      await refresh(); await list();
      status(operation === 'deposit-inbox' ? 'Recepción activada ' + (expiresUtc ? 'durante ' : '') + duration.toLowerCase() + '. El contacto puede depositar archivos en esta carpeta.' : 'Carpeta de envío lista. Elige los archivos que quieres compartir.');
    } finally { busy = false; controls(); }
  }
  // Lo que el contacto elegido tiene en «Abrir tus carpetas compartidas».
  let automatic = {};
  async function loadAutomatic(certHash) {
    automatic = {certHash};
    try {
      const data = await QP.permissions.post('/api/permissions/contact', {certHash});
      if (automatic.certHash !== certHash) return;
      automatic = {certHash, effect: data.items.find(item => item.id === 'disk.connect')?.effect};
      controls();
    } catch { /* El interruptor queda desactivado hasta volver a elegir el contacto. */ }
  }

  function init() {
    contacts(QP.state.status); controls();
    $('diskShareToggle').addEventListener('click', () => showSharing($('diskQuickPanel').hidden));
    for (const [id, value] of [['diskByResource', false], ['diskByPerson', true]]) {
      $(id).addEventListener('click', () => { byPerson = value; controls(); renderShares(); });
    }
    $('diskPersonFilter').addEventListener('change', () => { controls(); renderShares(); });
    $('diskAutomatic').addEventListener('change', () => run(async () => {
      const contact = filteredContact(), allowed = $('diskAutomatic').checked;
      if (!contact || automaticPending) return;
      automaticPending = true;
      $('diskPersonFilter').disabled = true;
      controls();
      try {
        if (!await QP.permissions.changeContact(contact, {action:'rule',capability:'disk.connect',effect:allowed ? 'allow' : 'ask'})) return;
        await loadAutomatic(contact.certHash);
        await QP.getStatus(true);
        status(allowed ? 'El contacto puede conectar sin confirmación.' : 'Las nuevas conexiones del contacto requieren confirmación.');
      } finally {
        automaticPending = false;
        $('diskPersonFilter').disabled = false;
        controls();
      }
    }));
    $('diskAccessCancel').addEventListener('click', () => $('diskAccessDialog').close());
    $('diskAccessPermission').addEventListener('change', () => {
      $('diskAccessDelete').disabled = $('diskAccessPermission').value !== 'write';
      if ($('diskAccessDelete').disabled) $('diskAccessDelete').checked = false;
    });
    $('diskAccessForm').addEventListener('submit', event => {
      event.preventDefault();
      const expiry = $('diskAccessExpiry'), writable = $('diskAccessPermission').value === 'write';
      const request = {operation:'update-grant',shareId:accessDraft.id,writable,allowDelete:writable && $('diskAccessDelete').checked,
        expiresUtc:expiry.value === 'keep' ? accessDraft.expiresUtc ?? null : expiresAfter(expiry)};
      $('diskAccessDialog').close();
      run(async () => { await op(request, ''); await refresh(true); status('Acceso actualizado.'); });
    });
    QP.on('status_updated', contacts);
    QP.on('view_changed', ({page,url}) => {
      clearInterval(poll); poll = null;
      if (page === 'virtual-disk') { run(() => enter(url)); poll = setInterval(pollVisibleDisk, 5000); }
    });
    document.addEventListener('visibilitychange', pollVisibleDisk);
    if (document.body.dataset.page === 'virtual-disk') { run(() => enter()); poll = setInterval(pollVisibleDisk, 5000); }
    for (const [id, value] of [['diskOutgoing',false],['diskIncoming',true]]) {
      $(id).addEventListener('click', () => {
        if (busy || navigating || incoming === value) return;
        incoming = value; resetLocation(); renderShares(); run(refresh);
      });
    }
    $('diskDevice').addEventListener('change', controls);
    $('diskBackToList').addEventListener('click', () => {
      if (busy || navigating) return;
      const owner = peer, share = selected?.id;
      generation++; selected = null; exploring = false; path = ''; fileForGrant = null;
      $('diskFiles').replaceChildren(); $('diskMore').hidden = true;
      $('diskQueue').replaceChildren(); $('diskTransfer').textContent = '';
      status(''); controls(); renderShares();
      const buttons = [...$('diskShares').querySelectorAll('.disk-name')];
      const focus = buttons.find(b => b.dataset.location === JSON.stringify([owner, share])) || buttons[0] || $(incoming ? 'diskDeviceChoose' : android() ? 'diskPickFolder' : 'diskExplore');
      focus.focus({preventScroll:true}); focus.scrollIntoView({block:'center'});
    });
    $('diskStart').addEventListener('click', () => {
      if (incoming) $('diskDeviceChoose').focus();
      else $(android() ? 'diskPickFolder' : 'diskExplore').click();
    });
    $('diskAutoMount').addEventListener('change', () => {
      if (peer && selected) run(() => changeMount('automount', peer, selected.id, $('diskAutoMount').checked));
    });
    $('diskRecipient').addEventListener('change', controls);
    $('diskGrantRecipient').addEventListener('change', () => {
      $('diskRecipient').value = $('diskGrantRecipient').value;
      controls();
    });
    $('diskConnect').addEventListener('click', () => run(async () => {
      const id = $('diskDevice').value;
      if (!id || !incoming) return;
      const result = await post('connect', {peerId:id});
      if (!incoming) return;
      await refresh();
      if (result.code !== 'Connected' && !remoteGroups.some(g => g.id === id)) {
        awaitingPeer = id;
        status('Esperando a que ' + deviceName(id) + ' acepte la conexión.');
      }
    }));
    $('diskRefresh').addEventListener('click', () => run(async () => {
      const epoch = generation;
      await refresh();
      if (epoch === generation && (selected || exploring)) await list();
    }));
    $('diskExplore').addEventListener('click', () => run(async () => {
      $('diskPermission').value = 'read'; $('diskAllowDelete').checked = false;
      showSharing(false); await navigate('', null, true);
      $('diskPath').focus();
    }));
    $('diskUp').addEventListener('click', () => run(() => navigate(exploring ? path.replace(/[\\/]+$/,'').replace(/[^\\/]+$/,'') : path.split('/').slice(0,-1).join('/'))));
    $('diskPathForm').addEventListener('submit', e => { e.preventDefault(); run(() => navigate($('diskPath').value)); });
    $('diskMore').addEventListener('click', () => run(() => list(true)));
    $('diskPermission').addEventListener('change', () => {
      if ($('diskPermission').value !== 'write') $('diskAllowDelete').checked = false;
      controls();
    });
    $('diskExpiry').addEventListener('change',controls);
    $('diskGrantForm').addEventListener('submit', e => {
      e.preventDefault();
      if (!peer && !$('diskRecipient').value) return $('diskGrantRecipientChoose')?.click();
      if (!fileForGrant && !path) return ($('diskFiles').querySelector('button') || $('diskPath')).focus();
      run(async () => {
      if (busy || navigating || granting || !exploring || $('diskGrant').disabled) return;
      const epoch = generation;
      const file = fileForGrant;
      const writable = !file && $('diskPermission').value === 'write';
      if (!peer && !$('diskRecipient').value) return;
      if (!file && (/^[a-z]:[\\/]?$/i.test(path) || path === '/')) {
        const recipient = $('diskRecipient').value;
        const confirmed = await QP.confirmAction({title:'Compartir la unidad completa',message:
          (peer ? 'Recibirás acceso a ' : recipientName(recipient)+' tendrá acceso a ') + path +
          ' y a todas sus subcarpetas actuales y futuras. ' + $('diskPermission').selectedOptions[0].textContent +
          (writable && $('diskAllowDelete').checked ? ' y borrado' : '') + ' · ' + $('diskExpiry').selectedOptions[0].textContent,
          confirmLabel:'Compartir unidad'});
        if (!confirmed || epoch !== generation || recipient !== $('diskRecipient').value) return;
      }
      granting = true;
      controls();
      const reply = await op({operation:file ? 'grant-file' : 'grant',path:file?.path ?? path,version:volumeVersion || undefined,recipient:$('diskRecipient').value,writable,allowDelete:writable && $('diskAllowDelete').checked,expiresUtc:expiresAfter($('diskExpiry'))});
      if (epoch !== generation) return;
      await refresh();
      if (epoch !== generation) return;
      $('diskPermission').value = 'read'; $('diskAllowDelete').checked = false; controls();
      const created = shares.find(s => s.id === reply.shares?.[0]?.id && (s.owner || '') === peer);
      if (created) await navigate('', created, false);
      status(file ? 'Archivo compartido.' : 'Carpeta compartida.');
    }).finally(() => { granting = false; controls(); }); });
    for (const id of ['diskUpload','diskFolderUpload']) $(id).addEventListener('change', () => run(() => upload($(id).files)));
    for (const [buttonId, inputId] of [['diskUploadLabel','diskUpload'], ['diskFolderUploadLabel','diskFolderUpload']])
      $(buttonId).addEventListener('click', () => { if (canWrite() && !busy) $(inputId).click(); });
    $('diskCancel').addEventListener('click', () => { cancelled = true; $('diskCancel').disabled = true; $('diskTransfer').textContent = 'Cancelando después del bloque en curso…'; });
    $('diskSend').addEventListener('click', () => { if (busy) return; if (!$('diskRecipient').value) { status('Añade o autoriza un contacto antes de compartir.',true); return; } $('diskSendFiles').value = ''; $('diskSendFiles').click(); });
    // Preparing the share after selection keeps the native picker inside the user gesture.
    const sendInput = $('diskSendFiles');
    sendInput.addEventListener('change', async () => {
      const files = Array.from(sendInput.files || []);
      if (!files.length) return;
      await run(async () => { await prepareExchange('outbox'); await upload(files); });
    });
    $('diskReceive').addEventListener('click', () => run(() => prepareExchange('deposit-inbox')));
    $('diskAddContact').addEventListener('click', event => QP.openContactInvitation(event.currentTarget));
    $('diskReviewContacts').addEventListener('click', () => {
      QP.navigate('dashboard');
      const review = document.querySelector('[data-contact-filter="review"]');
      review?.click();
      review?.focus();
    });
    $('diskPickFolder').addEventListener('click', () => run(async () => {
      if (busy || incoming) return;
      const epoch = generation;
      const reply = await QP.api('/api/virtual-disk/pick-folder',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}'});
      if (epoch !== generation) return;
      if (!reply.success) throw Error(reply.error || 'No se seleccionó una carpeta.');
      volumeVersion = null;
      generation++; selected = null; exploring = true; path = reply.nativePath; fileForGrant = null;
      pickedName = reply.entries?.[0]?.name || '';
      $('diskPermission').value = 'read'; $('diskAllowDelete').checked = false;
      $('diskFiles').replaceChildren(node('p','Carpeta seleccionada. Elige los permisos y pulsa Compartir carpeta seleccionada.'));
      showSharing(false);
      controls(); status('Android ha autorizado esta carpeta. Revisa con quién quieres compartirla.');
      $('diskGrantTitle').focus({preventScroll:true});
      $('diskGrantPanel').scrollIntoView({block:'nearest'});
    }));
    const drop = $('diskFiles');
    drop.addEventListener('dragover', e => { if (canWrite() && !busy) { e.preventDefault(); drop.classList.add('disk-dragging'); } });
    drop.addEventListener('dragleave', () => drop.classList.remove('disk-dragging'));
    drop.addEventListener('drop', e => {
      e.preventDefault(); drop.classList.remove('disk-dragging');
      if ([...e.dataTransfer.items].some(item => item.webkitGetAsEntry?.()?.isDirectory)) { status('Para enviar una carpeta, utiliza «Enviar carpeta».',true); return; }
      run(() => upload(e.dataTransfer.files));
    });
    const mkdirDialog = $('diskMkdirDialog');
    const mkdirName = $('diskMkdirName');
    let mkdirTarget;
    $('diskMkdir').addEventListener('click', () => {
      if (!canWrite() || busy || mkdirDialog.open) return;
      mkdirTarget = { epoch: generation, shareId: selected.id, path };
      mkdirName.value = '';
      mkdirName.setCustomValidity('');
      mkdirDialog.showModal();
    });
    $('diskMkdirCancel').addEventListener('click', () => mkdirDialog.close());
    mkdirName.addEventListener('input', () => mkdirName.setCustomValidity(''));
    $('diskMkdirForm').addEventListener('submit', event => {
      event.preventDefault();
      const name = mkdirName.value;
      if (!name.trim() || /[/\\]/.test(name) || name === '.' || name === '..') {
        mkdirName.setCustomValidity('Introduce un nombre de carpeta válido.');
        mkdirName.reportValidity();
        return;
      }
      const target = mkdirTarget;
      mkdirDialog.close();
      if (!canWrite() || busy || target.epoch !== generation || target.shareId !== selected.id || target.path !== path) return;
      run(async () => {
        await op({ operation:'mkdir', shareId:target.shareId, path:[target.path, name].filter(Boolean).join('/') });
        if (target.epoch === generation) await list();
      });
    });
    $('diskAuditRefresh').addEventListener('click', () => run(async () => { const reply = await op({operation:'audit'},''); const rows = (reply.audit || []).slice(-50).reverse().map(a => node('p',new Date(a.utc).toLocaleString()+' · '+a.actor+' · '+a.operation+' · '+a.path+' · '+(a.success?'Correcto':'Denegado'))); $('diskAudit').replaceChildren(...(rows.length ? rows : [node('p','Todavía no hay actividad de archivos en este dispositivo.','muted')])); }));
  }
  if (document.readyState && document.readyState !== 'loading') init();
  else document.addEventListener('DOMContentLoaded', init, { once: true });
})();
