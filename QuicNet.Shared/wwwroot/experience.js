/* Task-oriented home and shared interaction behavior. Protocols remain in their modules. */
(() => {
  const $ = id => document.getElementById(id);
  let status = null;
  let filter = 'all';
  let connectionFilter = 'all';
  let sort = 'activity';
  try { sort = localStorage.getItem('quicnet.contactSort.v2') || (['usage','name'].includes(localStorage.getItem('quicnet.contactSort')) ? localStorage.getItem('quicnet.contactSort') : 'activity'); } catch {}
  let contactSignature = '';
  let expandedContact = null;
  let selectedContact = null;
  const splitContacts = matchMedia('(min-width: 1040px)');
  let availabilityTimer;
  const pending = new Set();
  let reviewedHashes = new Set();
  let invitationOrigin;
  const belongsInReview = p => p.source !== 'pending' && !p.isTrusted;
  const canReview = p => !!p.certHash && (p.identityVerified === true || (p.source === 'live' && p.identityVerified !== false));
  const needsReview = p => belongsInReview(p) && canReview(p) && !reviewedHashes.has(p.certHash);
  const latestDiscoveryDeadline = (a, b) => Number.isFinite(Date.parse(a)) &&
    (!Number.isFinite(Date.parse(b)) || Date.parse(a) > Date.parse(b)) ? a : b;

  function contacts(snapshot) {
    const result = new Map();
    const key = p => p.certHash || p.id;
    for (const p of snapshot.savedPeers || []) result.set(key(p), { ...p, source: 'saved', isSaved: true, isTrusted: p.isTrusted !== false });
    for (const p of snapshot.discoveredPeers || []) {
      const previous = result.get(key(p));
      result.set(key(p), { ...p, ...previous, token: p.token, source: previous ? 'saved' : 'discovered',
        discoveryAvailableUntilUtc: latestDiscoveryDeadline(p.discoveryAvailableUntilUtc, previous?.discoveryAvailableUntilUtc) });
    }
    for (const p of snapshot.peers || []) {
      const previous = result.get(key(p));
      result.set(key(p), { ...previous, ...p, source: 'live',
        discoveryAvailableUntilUtc: latestDiscoveryDeadline(p.discoveryAvailableUntilUtc, previous?.discoveryAvailableUntilUtc) });
    }
    for (const p of snapshot.verifiedContacts || []) {
      const previous = result.get(key(p));
      result.set(key(p), {...p, ...previous, id:p.id, isTrusted:p.isTrusted, identityVerified:true,
        source:previous?.source || 'offline', networkType:p.isTor ? 'Tor' : 'Wan'});
    }
    for (const attempt of snapshot.activeInterrogations || []) {
      let item = result.get(attempt.certHash);
      if (!item && attempt.certHash) { item = {...attempt, name:attempt.peerName || attempt.name, isTrusted:false, isSaved:false, source:'pending'}; result.set(attempt.certHash, item); }
      if (item && !item.isQuicConnected) { item.connectionState = 'connecting'; item.interrogationId = attempt.id; item.udpUnanswered = attempt.probeRounds >= 3; }
    }
    const nameKey = name => String(name || '').normalize('NFKC').trim().toLocaleLowerCase('es');
    const knownNames = new Map();
    for (const peer of result.values()) {
      const hash = QP.identity.normalize(peer);
      if (!peer.isTrusted || !peer.isSaved || !hash || !nameKey(peer.name)) continue;
      const hashes = knownNames.get(nameKey(peer.name)) || new Set();
      hashes.add(hash); knownNames.set(nameKey(peer.name), hashes);
    }
    return [...result.values()].filter(p => QP.peerInConnectionMode(p, snapshot)).map(peer => {
      const hash = QP.identity.normalize(peer);
      return {...peer, hasNameCollision: !peer.isTrusted && !!hash &&
        [...(knownNames.get(nameKey(peer.name)) || [])].some(known => known !== hash)};
    }).sort((a, b) => Number(!!b.isQuicConnected) - Number(!!a.isQuicConnected) || Number(!!b.isSaved) - Number(!!a.isSaved) || String(a.name || '').localeCompare(String(b.name || ''), 'es'));
  }

  function openContactInvitation(opener, { restore } = {}) {
    const dialog = $('addContactDialog');
    if (dialog.open) return;
    invitationOrigin = { opener, restore, accepted: false };
    $('returnFromInvitation').hidden = true;
    $('ownCodeFeedback').textContent = '';
    $('reviewInvitation').hidden = true;
    if (!$('tokenInput').readOnly) {
      $('connectFeedback').textContent = '';
      $('tokenInput').removeAttribute('aria-invalid');
      $('activateTokenTransport').hidden = true;
    }
    dialog.showModal();
    $('connectArea').scrollTop = 0;
    $('tokenInput').focus({ preventScroll: true });
  }

  function contactButton(label, action, p, primary = false) {
    const button = QP.button(label, primary ? 'primary' : '', () => performContactAction(p, action, button));
    button.dataset.actionKey = `${p.certHash || p.id}:${action}`;
    button.disabled = pending.has(button.dataset.actionKey);
    if (['trust', 'decline', 'review'].includes(action)) {
      button.disabled ||= !p.certHash || ['trust', 'decline'].some(decision => pending.has(`${p.certHash || p.id}:${decision}`));
    }
    button.setAttribute('aria-label', `${label}: ${p.name || 'contacto'}`);
    return button;
  }

  function matchesContactFilter(p, selected = filter) {
    if (selected === 'saved') return !!p.isSaved;
    return selected !== 'review' || needsReview(p);
  }

  const contactState = p => p.connectionPaused ? 'disconnected' : p.isQuicConnected ? 'connected' : p.connectionState === 'connecting'
    ? 'connecting' : QP.isPeerAvailable?.(p) ? 'available' : 'disconnected';

  function contactSignals(card, peer) {
    const box = card.querySelector('.contact-card-signals');
    const presence = QP.userPresence?.(peer, status);
    const announced = !peer.connectionPaused && !peer.isQuicConnected && QP.hasRecentDiscovery(peer);
    const location = peer.isTor || peer.networkType === 'Tor' || peer.activeTransport === 'Tor' ? null : peer.location;
    const signature = JSON.stringify([presence, announced, peer.lastUsedUtc, peer.lastConnectedUtc, peer.locationIsHistorical,
      location?.status, location?.countryCode, location?.country, location?.source, location?.advertised]);
    if (box.dataset.signature === signature) return;
    box.dataset.signature = signature;
    box.replaceChildren();
    if (peer.connectionPaused) box.append(QP.el('span', 'contact-connection-signal', 'Desconectado manualmente'));
    else if (presence?.state === 'connecting') box.append(QP.el('span', 'contact-connection-signal', presence.label));
    if (announced) {
      const discovery = QP.el('span', 'contact-discovery-signal', 'Anuncio reciente');
      discovery.dataset.userPresence = 'discovered';
      discovery.title = 'El contacto se anunció recientemente en la red de descubrimiento.';
      box.append(discovery);
    }
    const place = card.querySelector('.contact-location');
    const code = /^[a-z]{2}$/i.test(location?.countryCode || '') ? location.countryCode.toLowerCase().replace(/^uk$/, 'gb') : '';
    const country = location?.country || code.toUpperCase();
    const located = location?.status === 'located' && !!country;
    const countryTitle = located ? country + ' · País aproximado de la IP. ' +
      (peer.locationIsHistorical ? 'Ubicación de la última IP observada. ' : '') +
      (location.source ? `Fuente: ${location.source}. ` : '') +
      (location.advertised ? 'IP anunciada por el contacto.' : '') : '';
    if (place.title !== countryTitle || place.dataset.code !== code) {
      place.title = countryTitle;
      place.dataset.code = code;
      place.hidden = !located;
      place.replaceChildren();
      if (located && !code) place.textContent = country;
      if (located && code) {
        const flag = QP.el('img', 'country-flag');
        flag.alt = country;
        flag.addEventListener('error', () => {
          if (flag.parentElement === place) place.textContent = country;
        }, { once: true });
        flag.src = `/flags/${code}.svg`;
        place.append(flag);
      }
    }
    if (peer.lastUsedUtc || (peer.isSaved && peer.lastConnectedUtc)) {
      const date = new Date(peer.lastUsedUtc || peer.lastConnectedUtc);
      if (Number.isFinite(date.getTime())) {
        const dateLabel = date.toLocaleString('es', {
          day: 'numeric', month: 'short', year: date.getFullYear() === new Date().getFullYear() ? undefined : 'numeric',
          hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
        });
        const seen = QP.el('time', peer.lastUsedUtc ? 'contact-last-used' : 'contact-last-connected',
          `${peer.lastUsedUtc ? 'Último uso' : 'Última conexión'} · ${dateLabel}`);
        seen.dateTime = date.toISOString();
        seen.title = date.toLocaleString('es', {dateStyle: 'long', timeStyle: 'short'});
        box.append(seen);
      }
    }
    const identity = place.closest('.ci');
    const description = [identity.hasAttribute('data-tor-identity') && 'Identidad Tor', presence?.label,
      countryTitle, ...[...box.children].map(signal => signal.textContent)];
    const accessibleDescription = [...new Set(description.filter(Boolean))].join(' · ');
    if (accessibleDescription) identity.setAttribute('aria-description', accessibleDescription);
    else identity.removeAttribute('aria-description');
    const activity = card.hasAttribute('data-selected') && $('contactDetailActivity');
    if (activity) renderContactActivity(activity, card);
  }

  // What is worth knowing at a glance; the switches that change it are in the contact settings.
  function renderContactFacts(facts, peer) {
    const rows = [];
    if (peer.isQuicConnected && !peer.connectionPaused) rows.push(['Latencia', peer.ping > 0
      ? peer.ping.toLocaleString('es', {maximumFractionDigits: 1}) + ' ms' : 'Midiendo…']);
    if (peer.isSaved) rows.push(
      ['Conexión automática', peer.connectionPaused ? 'En pausa' : peer.autoConnect ? 'Activada' : 'Desactivada'],
      ['Cámara, micrófono y archivos', peer.profile !== 'administrator' ? 'Pide confirmación'
        : peer.verification ? 'Con código en dos pasos' : 'Acceso sin confirmación']);
    const signature = JSON.stringify(rows);
    if (facts.dataset.signature === signature) return;
    facts.dataset.signature = signature;
    facts.hidden = !rows.length;
    facts.replaceChildren(...rows.map(([label, value]) => {
      const row = QP.el('div', '');
      row.append(QP.el('dt', '', label), QP.el('dd', '', value));
      return row;
    }));
  }

  function renderContactActivity(activity, card) {
    const date = card.querySelector('.contact-card-signals time');
    activity.hidden = !date;
    activity.replaceChildren(...(date ? [date.cloneNode(true)] : []));
  }

  function connectionAction(peer) {
    const tor = peer.isTor || peer.networkType === 'Tor';
    const service = tor ? status.tor : status.wan;
    const active = service?.isStarted ?? service?.running ?? false;
    if (!active) return contactButton(tor ? 'Cambiar a Tor' : 'Cambiar a WAN', 'change-mode', peer, true);
    return contactButton(!peer.connectionPaused && peer.lastConnectionError ? 'Reintentar' : 'Conectar', 'connect', peer, true);
  }

  function contactIcon(id) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'icon ui-icon');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    const use = document.createElementNS(svg.namespaceURI, 'use');
    use.setAttribute('href', '#' + id);
    svg.append(use);
    return svg;
  }

  function addContactActions(header, peer, split, open) {
    // A phone row has no space for these beside its open settings; the detail pane does.
    const direct = split || !open;
    const key = peer.certHash || peer.id;
    const connected = peer.isQuicConnected && !peer.connectionPaused;
    if (!connected && (peer.connectionPaused || peer.interrogationId || peer.connectionState !== 'connecting')) {
      const cancel = !peer.connectionPaused && peer.interrogationId;
      const connect = cancel ? contactButton('Cancelar búsqueda', 'cancel', peer) : connectionAction(peer);
      connect.classList.add('contact-connect');
      connect.prepend(contactIcon(cancel ? 'presence-icon-close' : !peer.connectionPaused && peer.lastConnectionError ? 'ui-icon-retry' : 'contact-icon-connect'));
      header.append(connect);
    }
    if (!peer.id) return;
    if ((split ? peer.source === 'live' : direct && connected) && QP.capabilities?.capabilities?.chat?.available !== false) {
      const message = QP.el('a', 'btn contact-message ' + (connected ? 'primary' : ''), 'Mensaje');
      if (!split) message.setAttribute('aria-label', 'Escribir a ' + (peer.name || 'contacto'));
      message.prepend(contactIcon('contact-icon-message'));
      message.href = '/chat.html?peer=' + encodeURIComponent(peer.id);
      message.dataset.actionKey = key + ':message';
      header.append(message);
    }
    if (direct && connected && QP.capabilities?.capabilities?.voice?.available !== false) {
      const call = QP.button('Llamar', 'contact-call', () => {
        QP.navigate('voice');
        QP.emit('focus_voice_peer', {peerId:peer.id});
      });
      call.prepend(contactIcon('voice-icon-phone'));
      call.dataset.actionKey = key + ':call';
      if (!split) call.setAttribute('aria-label', 'Llamar a ' + (peer.name || 'contacto'));
      header.append(call);
    }
    if (connected && (split || open)) {
      const disconnect = contactButton('Desconectar', 'disconnect', peer);
      disconnect.classList.add('contact-disconnect');
      disconnect.title = 'Desconectar hasta que vuelvas a pulsar Conectar';
      disconnect.prepend(contactIcon('contact-icon-disconnect'));
      header.append(disconnect);
    }
  }

  function addContactSettings(card, header, peer, split) {
    const key = card.dataset.contactKey;
    const open = expandedContact === key;
    const panel = QP.el('div', 'contact-settings');
    panel.id = 'contact-settings-' + key;
    panel.hidden = !open;
    addContactActions(header, peer, split, open);
    const gear = QP.button('', 'ghost contact-settings-toggle', () => {
      expandedContact = open ? null : key;
      selectedContact = key;
      renderContacts();
    });
    gear.title = open ? 'Cerrar ajustes' : 'Ajustes del contacto';
    gear.setAttribute('aria-label', 'Ajustes de ' + (peer.name || 'contacto'));
    gear.setAttribute('aria-controls', panel.id);
    gear.setAttribute('aria-expanded', String(open));
    gear.dataset.actionKey = key + ':settings';
    gear.append(contactIcon('ui-icon-contact-settings'));
    if (split) gear.append('Ajustes', contactIcon('ui-icon-chevron'));
    header.append(gear);
    if (!open) return panel;

    const saved = peer.isSaved && peer.certHash;
    const tor = peer.isTor || peer.networkType === 'Tor';
    const withSaved = action => {
      const current = status.savedPeers?.find(item => item.certHash === peer.certHash);
      if (!current) return QP.toast('El contacto ya no está guardado.', 'error');
      return action(current);
    };
    if (saved) {
      const connection = QP.el('div', 'contact-setting-group');
      const edit = QP.button('', 'contact-edit', () => withSaved(item => openSavedPeerEditor(item, true)));
      edit.dataset.actionKey = key + ':edit';
      edit.setAttribute('aria-haspopup', 'dialog');
      edit.setAttribute('aria-label', 'Editar conexión');
      const copy = QP.el('span', 'contact-setting-copy');
      copy.append(QP.el('strong', '', 'Editar conexión'), QP.el('span', '', tor ? 'Dirección Tor y puertos' : 'Direcciones IP y puertos'));
      edit.append(contactIcon('contact-icon-edit'), copy, contactIcon('ui-icon-chevron'));
      connection.append(edit, contactSetting(key, 'auto', {
        label: 'Conexión automática',
        description: peer.connectionPaused ? 'En pausa hasta que pulses Conectar.' : 'Se conecta cuando el descubrimiento detecta al contacto.',
        checked: peer.autoConnect,
        save: checked => toggleSavedAutoConnect(peer.certHash, checked)
      }));
      if (!tor) {
        connection.append(contactSetting(key, 'continuous', {
          label: 'Búsqueda continua por WAN',
          description: peer.autoConnect
            ? 'Lo busca sin parar en sus direcciones guardadas, aunque no aparezca en el descubrimiento.'
            : 'Activa la conexión automática para usar esta opción.',
          checked: peer.continuousWanSearch && peer.autoConnect,
          disabled: !peer.autoConnect,
          save: checked => toggleSavedAutoConnect(peer.certHash, true, checked)
        }));
      }
      const permissions = QP.el('div', 'contact-setting-group');
      permissions.append(contactSetting(key, 'administrator', {
        label: 'Administrador',
        description: 'Permite a este contacto acceder a tu cámara, micrófono, pantalla y archivos sin pedir confirmación.',
        checked: peer.profile === 'administrator',
        save: (_, input) => changeSavedAdministrator(peer, input)
      }));
      permissions.append(QP.adminGuard.summary(peer, key));
      panel.append(QP.el('h3', '', 'Conexión'), connection, QP.el('h3', '', 'Permisos'), permissions);
    } else if (peer.source === 'live') {
      panel.append(contactButton('Guardar contacto', 'save', peer, true));
    }
    if (window.__qp_capabilities?.capabilities?.virtualDevices?.available === true && QP.trusted(status).some(p => p.id === peer.id)) {
      const devices = QP.button('Usar su cámara o micrófono', 'sm', () => QP.openVirtualDevices(peer.id));
      devices.dataset.actionKey = key + ':devices';
      devices.setAttribute('aria-haspopup','dialog');
      devices.setAttribute('aria-controls','virtualDevicePicker');
      panel.append(devices);
    }
    if (saved) {
      const remove = QP.button('Eliminar contacto', 'ghost contact-delete', () => withSaved(deleteSavedPeer));
      remove.prepend(contactIcon('contact-icon-delete'));
      remove.dataset.actionKey = key + ':delete';
      remove.setAttribute('aria-haspopup', 'dialog');
      panel.append(remove);
    }
    panel.addEventListener('keydown', event => {
      if (event.key !== 'Escape') return;
      event.stopPropagation();
      gear.focus();
      gear.click();
    });
    return panel;
  }

  function contactSetting(key, action, {label, description, checked, disabled = false, save}) {
    const field = QP.el('label', 'connection-switch-row contact-setting');
    const copy = QP.el('span', 'contact-setting-copy');
    const input = QP.el('input', '');
    input.id = 'contact-setting-' + action + '-' + key;
    input.type = 'checkbox';
    input.setAttribute('role', 'switch');
    input.dataset.actionKey = key + ':' + action;
    input.checked = !!checked;
    input.disabled = disabled;
    const controlLabel = QP.el('strong', '', label);
    controlLabel.id = input.id + '-label';
    const help = QP.el('span', '', description);
    help.id = input.id + '-help';
    input.setAttribute('aria-labelledby', controlLabel.id);
    input.setAttribute('aria-describedby', help.id);
    copy.append(controlLabel, help);
    field.append(copy, input);
    const pendingKey = key + (action === 'administrator' ? ':administrator' : ':automatic-settings');
    input.addEventListener('change', async () => {
      if (pending.has(pendingKey)) { input.checked = !!checked; return; }
      pending.add(pendingKey);
      renderContacts();
      try { await save(input.checked, input); }
      finally {
        pending.delete(pendingKey);
        contactSignature = '';
        renderContacts();
      }
    });
    if (pending.has(pendingKey)) input.setAttribute('aria-disabled', 'true');
    return field;
  }

  function renderContacts() {
    if (!status) return;
    // The options are folded: show on their button that they are hiding contacts.
    document.querySelector('.contact-options').toggleAttribute('data-active', connectionFilter !== 'all');
    const all = contacts(status);
    const inFilter = all.filter(p => matchesContactFilter(p));
    QP.setText('homeConnectedFilterCount', `Conectados (${inFilter.filter(p => contactState(p) === 'connected').length})`);
    QP.setText('homeConnectingFilterCount', `Conectando (${inFilter.filter(p => contactState(p) === 'connecting').length})`);
    QP.setText('homeAvailableFilterCount', `Detectados (${inFilter.filter(p => contactState(p) === 'available').length})`);
    const normalize = value => value.normalize('NFD').replace(/\p{M}/gu,'').toLocaleLowerCase('es');
    const query = normalize($('contactSearch').value.trim());
    const list = inFilter.filter(p => (!query || normalize(`${p.name || ''} ${p.deviceName || ''} ${p.canonicalId || ''}`).includes(query)) &&
      (connectionFilter === 'all' || contactState(p) === connectionFilter));
    const group = p => ['connected','connecting','available','disconnected'].indexOf(contactState(p));
    const time = p => Date.parse((sort === 'recent' ? null : p.lastUsedUtc) || p.lastConnectedUtc || '') || 0;
    list.sort((a, b) => group(a) - group(b) || (sort === 'usage' ? (b.usageCount || 0) - (a.usageCount || 0) || time(b) - time(a) : ['activity','recent'].includes(sort) ? time(b) - time(a) : 0) || String(a.name || '').localeCompare(String(b.name || ''), 'es') || String(a.certHash || a.id).localeCompare(String(b.certHash || b.id)));
    // Ignore rapidly changing telemetry: keep focus and card position stable during live updates.
    const hasContacts = all.length > 0;
    const split = splitContacts.matches;
    if (!list.some(p => (p.certHash || p.id) === selectedContact)) selectedContact = list[0]?.certHash || list[0]?.id || null;
    if (!list.some(p => p.isTrusted && (p.certHash || p.id) === expandedContact)) expandedContact = null;
    const signature = JSON.stringify([query, filter, connectionFilter, sort, hasContacts, expandedContact, selectedContact, split,
      status.wan?.isStarted ?? status.wan?.running, status.tor?.isStarted ?? status.tor?.running,
      list.map(p => [p.id, p.certHash, p.name, p.isTrusted, needsReview(p), reviewedHashes.has(p.certHash), p.isSaved, p.isQuicConnected, p.connectionPaused, p.connectionState, p.interrogationId, p.udpUnanswered, p.identityVerified, p.source, p.lastConnectionError, p.hasNameCollision, p.isTor, p.networkType, !!p.onionAddress, p.autoConnect, p.continuousWanSearch, p.profile, p.verification, status.avatars?.[p.id], status.torAvatars?.[p.id], QP.userPresence?.(p, status)]), [...pending]]);
    if (signature === contactSignature) {
      const byKey = new Map(list.map(p => [p.certHash || p.id, p]));
      for (const card of $('homeContacts').querySelectorAll('[data-contact-key]')) {
        const peer = byKey.get(card.dataset.contactKey);
        if (!peer) continue;
        contactSignals(card, peer);
        const facts = card.hasAttribute('data-selected') && $('contactDetailFacts');
        if (facts) renderContactFacts(facts, peer);
      }
      return;
    }
    contactSignature = signature;
    const active = document.activeElement;
    const activeKey = active?.dataset.actionKey;
    const activeContact = active?.closest('[data-contact-key]')?.dataset.contactKey;
    const box = $('homeContacts');
    const detail = $('homeContactDetail');
    detail.hidden = !split || !list.length;
    detail.replaceChildren();
    delete detail.dataset.contactKey;
    box.setAttribute('aria-busy', 'false');
    box.replaceChildren();
    $('contactSearchStatus').textContent = `${list.length} contactos`;
    if (!list.length) {
      const empty = QP.el('div', 'empty-state');
      empty.append(QP.el('h2', '', hasContacts ? 'No hay contactos en esta vista' : 'Aún no tienes contactos'),
        QP.el('p', '', hasContacts ? 'Prueba otro nombre o cambia el filtro.' : 'Comparte tu código o conecta con el código que te envíen.'));
      const alternative = ['all', 'saved', 'review'].find(value => value !== filter &&
        all.some(p => matchesContactFilter(p, value) && (value !== 'review' || needsReview(p))));
      const label = query ? 'Limpiar búsqueda' : connectionFilter !== 'all' ? 'Mostrar todos los estados' : alternative === 'all' ? 'Ver todos' : alternative === 'saved' ? 'Ver guardados' : alternative === 'review' ? 'Revisar contactos' : 'Añadir un contacto';
      const action = QP.button(label, hasContacts ? '' : 'primary', () => {
        if (query) { $('contactSearch').value = ''; renderContacts(); }
        else if (connectionFilter !== 'all') { connectionFilter = 'all'; $('contactConnectionFilter').value = 'all'; renderContacts(); }
        else if (alternative) setFilter(alternative);
        else openContactInvitation(action);
      });
      empty.append(action); box.append(empty); return;
    }
    const groups = new Map();
    for (const [value,label] of [[0,'Conectados'],[1,'Conectando'],[2,'Detectados'],[3,'Sin conexión']]) {
      const count = list.filter(p => group(p) === value).length;
      if (!count) continue;
      const section = QP.el('section', 'contact-state-group'); section.dataset.contactState = ['connected','connecting','available','disconnected'][value];
      const heading = QP.el('h2', 'contact-group-title', label); heading.id = 'contact-group-' + value;
      heading.append(' ', QP.el('span', 'contact-count tabular', count));
      section.setAttribute('aria-labelledby', heading.id);
      const rows = QP.el('div', 'contact-state-list'); rows.setAttribute('role','list');
      section.append(heading, rows); box.append(section); groups.set(value, rows);
    }
    for (const p of list) {
      const awaitingReview = needsReview(p);
      const reviewed = reviewedHashes.has(p.certHash);
      const card = QP.el('div', 'contact-card');
      card.dataset.contactKey = p.certHash || p.id;
      card.setAttribute('role', 'listitem');
      card.classList.toggle('needs-review', awaitingReview);
      const title = QP.el('div', 'contact-card-name');
      const identity = QP.identity.createCapsule(p, {snapshot: status, slot: 'contact', showPresence: true, showLatency: true, interactive: !split});
      const copy = QP.el('span', 'contact-identity-copy');
      const name = QP.el('span', 'contact-identity-name');
      name.append(identity.querySelector('.ci-name'));
      if (identity.hasAttribute('data-tor-identity')) {
        const network = QP.el('span', 'contact-identity-network', 'Tor');
        network.setAttribute('aria-hidden', 'true');
        name.append(network);
      }
      const country = QP.el('span', 'contact-location');
      country.hidden = true;
      name.append(country);
      copy.append(name, QP.el('span', 'contact-card-signals'));
      identity.querySelector('.ci-body').append(copy);
      title.append(identity);
      const meta = QP.el('div', 'contact-card-meta');
      if (p.isSaved) copy.append(QP.el('span', 'contact-trust-label', 'Guardado'));
      if (p.udpUnanswered) copy.append(QP.el('span', 'contact-trust-label', 'WAN sin respuesta UDP · reintentando'));
      if (p.hasNameCollision) {
        const warning = QP.el('span', 'badge yellow', 'Mismo nombre · otra identidad');
        warning.title = 'Su certificado es distinto al de un contacto guardado con este nombre.';
        meta.append(warning);
      }
      const actions = QP.el('div', 'contact-card-actions');
      card.append(title);
      if (belongsInReview(p)) copy.append(QP.el('span', 'contact-trust-label',
        awaitingReview ? 'Sin confianza · pendiente de revisión' : reviewed ? 'Sin confianza · revisado' : 'Sin confianza'));
      const selected = card.dataset.contactKey === selectedContact;
      if (split) {
        const select = QP.button('', 'ghost', () => {
          selectedContact = card.dataset.contactKey;
          expandedContact = null;
          renderContacts();
        });
        select.classList.add('contact-select');
        select.setAttribute('aria-label', 'Seleccionar a ' + (p.name || 'contacto'));
        select.setAttribute('aria-controls', detail.id);
        select.setAttribute('aria-pressed', String(selected));
        select.dataset.actionKey = card.dataset.contactKey + ':select';
        card.toggleAttribute('data-selected', selected);
        title.append(select);
      }
      contactSignals(card, p);
      groups.get(group(p)).append(card);
      if (split && !selected) continue;

      const target = split ? detail : card;
      if (split) {
        if (detail.dataset.previousKey !== card.dataset.contactKey) detail.scrollTop = 0;
        detail.dataset.previousKey = card.dataset.contactKey;
        detail.dataset.contactKey = card.dataset.contactKey;
        const state = p.connectionPaused ? 'Desconectado manualmente' : ['Conectado', 'Conectando…', 'Detectado', 'Sin conexión'][group(p)];
        const network = p.isTor || p.networkType === 'Tor' ? 'Tor' : 'WAN';
        const profile = QP.identity.createCapsule(p, {snapshot:status, slot:'contact-detail', showPresence:true, showLatency:true,
          caption:state + ' · ' + network});
        profile.classList.add('contact-detail-profile');
        profile.dataset.actionKey = card.dataset.contactKey + ':identity';
        detail.append(profile);
        if (awaitingReview) detail.append(
          QP.el('p', 'contact-detail-context', 'Sin confianza todavía. Comprueba su identidad antes de decidir.'));
        else if (belongsInReview(p)) {
          const badges = QP.el('div', 'contact-detail-badges');
          badges.append(QP.el('span', 'badge', reviewed ? 'Sin confianza · revisado' : 'Sin confianza'));
          detail.append(badges);
        }
        const activity = QP.el('span', 'contact-detail-activity');
        activity.id = 'contactDetailActivity';
        renderContactActivity(activity, card);
        profile.querySelector('.ci-profile-copy').append(activity);
      }
      if (p.isTrusted && p.isQuicConnected) target.append(QP.adminGuard.remoteBlock(p, card.dataset.contactKey));
      if (p.lastConnectionError && !p.connectionPaused && !p.isQuicConnected && p.connectionState !== 'connecting') target.append(
        QP.el('p', 'contact-error', 'No se pudo establecer la conexión. ' + p.lastConnectionError));
      if (p.isTrusted && p.source === 'offline') {
        target.append(QP.el('p', 'muted', 'Contacto de confianza sin conexión. Usa una nueva invitación para volver a conectar.'));
      } else if (p.isTrusted) {
        const header = split ? actions : QP.el('div', 'contact-quick-actions');
        const settings = addContactSettings(card, header, p, split);
        if (split) {
          target.append(actions, settings);
          if (settings.hidden) {
            const facts = QP.el('dl', 'contact-facts');
            facts.id = 'contactDetailFacts';
            renderContactFacts(facts, p);
            target.append(facts);
          }
        }
        else { title.append(header); card.append(settings); }
      } else if (canReview(p)) {
        actions.append(contactButton('Revisar contacto', 'review', p, true));
        actions.append(contactButton('Confiar en este contacto', 'trust', p));
        if (!reviewed) actions.append(contactButton('No confiar', 'decline', p));
        // The three decisions fit on one line under a phone row; their full names stay accessible.
        if (!split) for (const [index, text] of ['Revisar', 'Confiar'].entries()) actions.children[index].textContent = text;
      } else if (p.connectionState !== 'connecting') actions.append(contactButton('Conectar y revisar', 'connect', p, true));
      if (!p.isTrusted && p.interrogationId) actions.prepend(contactButton('Cancelar búsqueda', 'cancel', p));
      if (meta.childElementCount) target.append(meta);
      if (actions.childElementCount && !actions.isConnected) target.append(actions);
      // Offered where a connection is expected or has failed, not on every passer-by.
      if (p.certHash && !p.isQuicConnected && (p.isSaved || p.lastConnectionError || p.udpUnanswered || p.interrogationId)) {
        const diagnose = contactButton('¿Por qué no conecta?', 'diagnose', p);
        diagnose.classList.add('ghost', 'contact-diagnose');
        target.append(diagnose);
      }
    }
    if (activeContact) {
      const card = [...box.querySelectorAll('[data-contact-key]')].find(row => row.dataset.contactKey === activeContact);
      const controls = [...(card?.querySelectorAll('[data-action-key]') || []),
        ...(detail.dataset.contactKey === activeContact ? detail.querySelectorAll('[data-action-key]') : [])];
      const next = controls.find(control => !control.disabled && control.dataset.actionKey === activeKey) ||
        card?.querySelector(activeKey ? '.contact-select, .contact-settings-toggle' : '.identity-mark');
      (next || $('contactSearch')).focus({preventScroll: true});
    }
  }

  function setFilter(value) {
    filter = ['all', 'saved', 'review'].includes(value) ? value : 'all';
    expandedContact = null;
    $('openUntrustedBtn').hidden = filter === 'review';
    document.querySelectorAll('[data-contact-filter]').forEach(b => {
      b.setAttribute('aria-pressed', String(b.dataset.contactFilter === filter));
    });
    renderContacts();
  }

  async function performContactAction(p, action, button) {
    if (action === 'change-mode') {
      button.disabled = true;
      try { if (await QP.connectionModes.request(p.isTor || p.networkType === 'Tor' ? 'tor' : 'wan')) await performContactAction(p, 'connect', button); }
      finally { button.disabled = false; }
      return;
    }
    if (action === 'cancel') {
      button.disabled = true;
      try { await QP.api('/api/cancel-interrogation', {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({id:p.interrogationId})}); await QP.getStatus(true); }
      catch (error) { QP.toast(error.message, 'error'); button.disabled = false; }
      return;
    }
    if (action === 'review') { reviewContact(p); return; }
    if (action === 'diagnose') { QP.connectionDiagnosis.open(p); return; }
    if (action === 'trust' || action === 'decline') {
      if (!p.certHash || ['trust', 'decline'].some(decision => pending.has(`${p.certHash || p.id}:${decision}`))) return;
      const key = button.dataset.actionKey;
      pending.add(key); renderContacts();
      try {
        await QP.api('/api/peer/trust', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({peerId:p.id, certHash:p.certHash, trust:action === 'trust'})});
        QP.toast(action === 'trust' ? 'Has concedido confianza a este contacto.' : 'Revisión guardada. El contacto permanece sin confianza.');
        await QP.getStatus(true);
      } catch (error) { QP.toast(error.message, 'error'); }
      finally { pending.delete(key); contactSignature = ''; renderContacts(); }
      return;
    }
    const key = button.dataset.actionKey;
    if (pending.has(key)) return;
    pending.add(key); button.disabled = true;
    try {
      if (action === 'disconnect') {
        button.lastChild.textContent = 'Desconectando…';
        await QP.api('/api/disconnect-peer', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({peerId:p.id})});
        QP.toast('Desconectado. Pulsa Conectar para volver a conectarte.');
        await QP.getStatus(true);
        return;
      }
      button.textContent = action === 'save' ? 'Guardando…' : 'Conectando…';
      const path = action === 'save' ? '/api/save-peer' : p.isSaved ? '/api/connect-saved-peer' : p.source === 'live' ? '/api/peer/connect' : '/api/connect-discovered-peer';
      const body = action === 'save' ? { peerId: p.id, save: true, autoConnect: true } : p.isSaved ? { certHash:p.certHash } : p.source === 'live' ? { peerId: p.id } : { certHash: p.certHash, token: p.token };
      await QP.api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
      QP.toast(action === 'save' ? 'Contacto guardado.' : 'Conexión solicitada. El estado se actualizará aquí.');
      await QP.getStatus(true);
    } catch (error) { QP.toast(error.message, 'error'); }
    finally { pending.delete(key); contactSignature = ''; renderContacts(); }
  }

  /** Menú de un contacto (clic derecho), válido en cualquier pantalla. `chat` y `call` quitan lo que esa pantalla ya ofrece. */
  function contactActions(target, {chat = true, call = true} = {}) {
    const key = typeof target === 'string' ? target : target?.certHash || target?.id;
    const p = status && contacts(status).find(item => (item.certHash || item.id) === key || item.id === target?.id);
    if (!p) return [];
    const connected = p.isQuicConnected && !p.connectionPaused, can = QP.capabilities?.capabilities;
    const by = (label, action, icon, more) => { const button = contactButton(label, action, p); return {label, icon, disabled:button.disabled, restoreFocus:false, action:() => button.click(), ...more}; };
    const press = (button, icon) => ({label:button.textContent, icon, disabled:button.disabled, restoreFocus:false, action:() => button.click()});
    const saved = status.savedPeers?.find(item => item.certHash === p.certHash);
    const connecting = !p.connectionPaused && p.connectionState === 'connecting';
    const trusted = p.isTrusted && p.source !== 'offline';
    return [
      {heading:p.name || 'Contacto', detail:p.connectionPaused ? 'Desconectado manualmente' : ['Conectado', 'Conectando…', 'Detectado', 'Sin conexión'][['connected', 'connecting', 'available', 'disconnected'].indexOf(contactState(p))]},
      chat && p.isTrusted && p.id && p.source === 'live' && can?.chat?.available !== false && {label:'Enviar mensaje', icon:'contact-icon-message', restoreFocus:false, action:() => QP.navigate('chat', '/chat.html?peer=' + encodeURIComponent(p.id))},
      call && p.isTrusted && connected && can?.voice?.available !== false && {label:'Llamar', icon:'voice-icon-phone', restoreFocus:false, action:() => { QP.navigate('voice'); QP.emit('focus_voice_peer', {peerId:p.id}); }},
      trusted && connected && by('Desconectar', 'disconnect', 'contact-icon-disconnect'),
      trusted && !connected && (connecting ? p.interrogationId && by('Cancelar búsqueda', 'cancel', 'presence-icon-close') : press(connectionAction(p), 'contact-icon-connect')),
      !p.isTrusted && canReview(p) && by('Revisar contacto', 'review', 'voice-icon-info'),
      !p.isTrusted && canReview(p) && by('Confiar en este contacto', 'trust', 'ui-icon-check'),
      !p.isTrusted && !canReview(p) && !connecting && by('Conectar y revisar', 'connect', 'contact-icon-connect'), '-',
      {label:'Ver identidad', icon:'voice-icon-user', restoreFocus:false, action:() => QP.identity.showDialog(p, document.activeElement)},
      p.isTrusted && by('Diagnosticar conexión', 'diagnose', 'network-icon-wan'),
      p.isTrusted && {label:'Ajustes del contacto', icon:'ui-icon-contact-settings', restoreFocus:false, action:() => {
        selectedContact = expandedContact = p.certHash || p.id;
        QP.navigate('dashboard'); contactSignature = ''; renderContacts();
        document.getElementById('contact-settings-' + selectedContact)?.scrollIntoView({block:'nearest'});
      }},
      {label:'Copiar identificador', icon:'ui-icon-copy', action:() => QP.copy(p.id || p.certHash)}, '-',
      p.isTrusted && !saved && p.source === 'live' && by('Guardar contacto', 'save', 'menu-icon-plus'),
      saved && {label:'Editar conexión', icon:'contact-icon-edit', restoreFocus:false, action:() => openSavedPeerEditor(saved, true)},
      saved && {label:'Eliminar contacto', icon:'contact-icon-delete', danger:true, restoreFocus:false, action:() => deleteSavedPeer(saved)}
    ];
  }

  function reviewContact(p) {
    const dialog = QP.el('dialog', 'contact-review');
    dialog.setAttribute('aria-labelledby', 'reviewContactTitle');
    const heading = QP.el('h2', '', 'Revisar identidad'); heading.id = 'reviewContactTitle';
    dialog.append(heading);
    QP.identity.appendDetails(dialog, p);
    dialog.append(QP.el('p', 'contact-review-permissions', 'Al confiar en este contacto, podrá enviarte mensajes. Las llamadas, la pantalla y la red privada mantienen sus propios permisos.'));
    const actions = QP.el('div', 'dialog-actions');
    const cancel = QP.button('Ahora no', '', () => dialog.close());
    const hasFingerprint = !!QP.identity.normalize(p);
    const decide = async trust => {
      accept.disabled = reject.disabled = cancel.disabled = true;
      try {
        await QP.api('/api/peer/trust', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ peerId: p.id, certHash: p.certHash, trust }) });
        dialog.close();
        QP.toast(trust ? 'Contacto de confianza. Ya puedes enviarle un mensaje.' : 'Revisión guardada. El contacto permanece en Sin confianza.');
        await QP.getStatus(true);
      } catch (error) { QP.toast(error.message, 'error'); accept.disabled = reject.disabled = !hasFingerprint; cancel.disabled = false; }
    };
    const reject = QP.button('No confiar', '', () => decide(false));
    const accept = QP.button('Confiar en este contacto', 'primary', () => decide(true));
    accept.disabled = reject.disabled = !hasFingerprint;
    dialog.append(QP.el('p', 'muted', 'Si eliges «No confiar», el contacto quedará revisado y sin confianza. «Ahora no» conserva el aviso pendiente.'));
    actions.append(cancel, reject, accept); dialog.append(actions); document.body.append(dialog);
    const previous = document.activeElement;
    dialog.addEventListener('close', () => { dialog.remove(); if (previous?.isConnected) previous.focus(); }, { once: true });
    dialog.showModal(); cancel.focus();
  }

  function renderHome(next) {
    status = next;
    reviewedHashes = new Set(next.preferences?.ReviewedUntrustedPeers || []);
    const all = contacts(next);
    clearTimeout(availabilityTimer);
    const now = Date.now();
    const expiries = all.filter(p => !p.isQuicConnected).map(p => Date.parse(p.discoveryAvailableUntilUtc)).filter(time => time > now);
    if (expiries.length) availabilityTimer = setTimeout(() => renderHome(status), Math.min(...expiries) - now + 1);
    const generalCount = all.filter(p => matchesContactFilter(p, 'all')).length;
    const unseen = all.filter(needsReview).length;
    const saved = all.filter(p => p.isSaved).length;
    QP.setText('homeAllFilterCount', generalCount);
    const channels = [next.discovery?.wan || {...next.discovery, serviceRunning:next.wan?.isStarted ?? next.wan?.running}, next.discovery?.tor].filter(c => c?.enabled && c.serviceRunning !== false);
    const relays = channels.reduce((sum,c) => sum + (c.connectedRelays || 0), 0);
    const confirmed = channels.some(c => c.lastAcknowledgedUtc && Date.now() - Date.parse(c.lastAcknowledgedUtc) < 120000);
    QP.setText('homeDiscoveryStatus', !channels.length ? 'Descubrimiento automático desactivado · puedes conectar por código' : relays > 0 ? `Descubrimiento: ${relays} ${relays === 1 ? 'servidor conectado' : 'servidores conectados'} · ${confirmed ? 'anuncio confirmado' : 'esperando confirmación del anuncio'}` : 'Sin servidores de descubrimiento · reintentando');
    QP.setText('homeSavedFilterCount', saved);
    QP.setText('homeContactCount', generalCount);
    QP.setText('homeReviewCount', unseen);
    $('homeReviewCount').classList.toggle('hidden', unseen === 0);
    const reviewFilter = document.querySelector('[data-contact-filter="review"]');
    reviewFilter.classList.toggle('needs-attention', unseen > 0);
    reviewFilter.setAttribute('aria-label', unseen ? `Por revisar, ${unseen} pendientes de revisión` : 'Por revisar');
    $('untrustedAlert').classList.toggle('hidden', unseen === 0);
    QP.setText('untrustedAlertTitle', unseen === 1 ? 'Hay 1 contacto nuevo sin revisar' : `Hay ${unseen} contactos nuevos sin revisar`);
    QP.setText('untrustedNavCount', unseen);
    $('untrustedNavCount').classList.toggle('hidden', unseen === 0);
    const torOnly = next.wan?.desiredEnabled === false && next.tor?.desiredEnabled === true;
    const localIdentity = torOnly ? {id: next.node?.torId, name: next.node?.torProfileName || next.node?.torName || 'Tor', isTor: true} : next.node;
    QP.setText('sidebarNodeName', localIdentity?.name || 'Este dispositivo');
    if (QP.paintAvatar) QP.paintAvatar($('sidebarAvatar'), localIdentity, next);
    else QP.setText('sidebarAvatar', QP.initials(localIdentity?.name || 'QuicNet'));
    renderContacts();
  }

  function connectionChanged(connected) {
    $('connectionNotice').classList.toggle('hidden', connected);
  }

  // Retrofitted focus lifecycle for protocol dialogs (which retain their existing close handlers).
  function setupDialogs() {
    let current = null, previous = null, inerted = [];
    const visible = el => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
    const focusable = el => [...el.querySelectorAll('button, a[href], input, select, textarea, [tabindex="0"]')].filter(x => !x.disabled && visible(x));
    const sync = () => {
      const overlay = [...document.querySelectorAll('.modal-backdrop:not(.hidden), .chat-lightbox:not(.hidden)')].filter(el => el.tagName !== 'DIALOG' && visible(el)).at(-1) || null;
      if (overlay === current) return;
      inerted.forEach(el => el.inert = false); inerted = [];
      if (current && previous?.isConnected) previous.focus({ preventScroll: true });
      current = overlay;
      if (!current) return;
      previous = document.activeElement;
      const card = current.matches('[role="dialog"]') ? current : current.querySelector('.modal-card, .lightbox-dialog') || current;
      card.setAttribute('role', 'dialog'); card.setAttribute('aria-modal', 'true');
      if (!card.hasAttribute('aria-labelledby') && !card.hasAttribute('aria-label')) card.setAttribute('aria-label', card.querySelector('h2')?.textContent || 'Vista previa');
      let branch = current;
      while (branch.parentElement) {
        [...branch.parentElement.children].filter(el => el !== branch && !el.inert && !['SCRIPT','STYLE','LINK'].includes(el.tagName) && !el.classList.contains('toast-host')).forEach(el => { el.inert = true; inerted.push(el); });
        branch = branch.parentElement;
        if (branch === document.body) break;
      }
      const preferred = card.querySelector('[data-dialog-autofocus]');
      card.tabIndex = -1; (preferred && !preferred.disabled && visible(preferred) ? preferred : focusable(card)[0] || card).focus();
    };
    let queued = false;
    new MutationObserver(mutations => {
      if (queued || !mutations.some(m => m.type === 'childList' || m.target.matches?.('.modal-backdrop, .chat-lightbox'))) return;
      queued = true; queueMicrotask(() => { queued = false; sync(); });
    }).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['class'] });
    document.addEventListener('keydown', e => {
      if (!current || document.querySelector('dialog[open]')) return;
      if (e.key === 'Escape') {
        const close = current.querySelector('[id^="close"], [id$="CloseBtn"], [id^="cancel"], [id$="Cancel"], [id$="CancelBtn"], #lightboxCloseBtn');
        if (close) { e.preventDefault(); close.click(); }
      }
      if (e.key === 'Tab') {
        const list = focusable(current); const first = list[0], last = list.at(-1);
        if (!first) { e.preventDefault(); return; }
        if (e.shiftKey && (document.activeElement === first || !list.includes(document.activeElement))) { e.preventDefault(); last.focus(); }
        else if (!e.shiftKey && (document.activeElement === last || !list.includes(document.activeElement))) { e.preventDefault(); first.focus(); }
      }
    });
  }

  document.addEventListener('DOMContentLoaded', async () => {
    const addDialog = $('addContactDialog');
    QP.openContactInvitation = openContactInvitation;
    // A qp:// link can come from any web page: fill in the dialog and wait for the user.
    QP.offerInvitation = hash => {
      let link = '';
      try { link = decodeURIComponent(hash.slice('#invite='.length)); } catch { return; }
      const input = $('tokenInput');
      if (!link || input.readOnly) return;
      openContactInvitation($('contactCodeTrigger'));
      input.value = link;
      input.dispatchEvent(new Event('input', {bubbles:true}));
      $('connectFeedback').textContent = 'Has abierto un enlace de invitación. Pulsa «Buscar contacto» solo si esperabas recibirlo.';
      // Enter must not accept an invitation the user has not read.
      $('closeAddContact').focus({preventScroll:true});
    };
    if (location.hash.startsWith('#invite=')) {
      const hash = location.hash;
      history.replaceState(history.state, '', location.pathname + location.search);
      QP.offerInvitation(hash);
    }
    document.addEventListener('keydown', event => {
      if (event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey || event.isComposing ||
          (event.key.length !== 1 && !['Backspace','Delete'].includes(event.key)) ||
          event.target.closest('input,textarea,select,[contenteditable], [role="textbox"]')) return;
      const receive = addDialog.open && !$('invitationReceive').hidden;
      if (!receive && (QP.currentPage !== 'dashboard' || document.querySelector('dialog[open],.modal-backdrop:not(.hidden),.header-dropdown[open]'))) return;
      if (event.target.closest('button,a,summary,[role="button"]') && (!receive || event.key === ' ')) return;
      const input = $(receive ? 'tokenInput' : 'contactSearch');
      if (input.disabled || input.readOnly || !input.getClientRects().length) return;
      input.focus({preventScroll:true});
      // Let the browser handle IME, editing commands and undo on the newly focused field.
    });
    addDialog.addEventListener('click', e => {
      if (!$('invitationReceive').hidden && !e.target.closest('button,input,textarea,select,label,a,summary') &&
          !window.getSelection()?.toString()) $('tokenInput').focus({preventScroll:true});
    });
    const codeTrigger = $('contactCodeTrigger');
    codeTrigger.addEventListener('click', () => openContactInvitation(codeTrigger));
    const dropdowns = [...document.querySelectorAll('.header-dropdown')];
    document.addEventListener('click', event => {
      for (const menu of dropdowns) if (menu.open && !menu.contains(event.target)) menu.open = false;
    });
    document.addEventListener('keydown', event => {
      if (event.key !== 'Escape' || event.defaultPrevented || document.querySelector('dialog[open]')) return;
      const menu = dropdowns.find(menu => menu.open);
      if (menu) {
        menu.open = false;
        menu.querySelector('summary').focus();
      }
    });
    QP.on('view_changed', () => { for (const menu of dropdowns) menu.open = false; });
    $('closeAddContact').addEventListener('click', () => addDialog.close());
    $('returnFromInvitation').addEventListener('click', () => addDialog.close());
    addDialog.addEventListener('close', () => {
      const origin = invitationOrigin;
      invitationOrigin = null;
      if (!origin?.opener?.isConnected) return;
      if (origin.restore) origin.restore(origin.accepted);
      else origin.opener.focus({ preventScroll: true });
    });
    QP.on('contact_invitation_accepted', origin => {
      if (!origin || origin !== invitationOrigin || !addDialog.open) return;
      origin.accepted = true;
      $('returnFromInvitation').hidden = !origin.restore;
    });
    QP.contactInvitationOrigin = () => invitationOrigin;
    QP.reviewContact = reviewContact;
    QP.contactActions = contactActions;
    $('contactSort').value = ['activity','recent','usage','name'].includes(sort) ? sort : (sort = 'activity');
    $('contactConnectionFilter').addEventListener('change', e => { connectionFilter = e.target.value; renderContacts(); });
    $('contactSort').addEventListener('change', e => { sort = e.target.value; try { localStorage.setItem('quicnet.contactSort.v2', sort); } catch {} renderContacts(); });
    splitContacts.addEventListener('change', renderContacts);
    document.querySelectorAll('[data-contact-filter]').forEach(b => b.addEventListener('click', () => setFilter(b.dataset.contactFilter)));
    document.querySelectorAll('.nav-link').forEach(a => { a.setAttribute('aria-label', a.querySelector('.nav-label').textContent); a.title = a.getAttribute('aria-label'); });
    document.querySelectorAll('.subtab-btn').forEach(b => b.setAttribute('aria-pressed', String(b.classList.contains('active'))));
    document.querySelectorAll('button[title]').forEach(b => { if (!b.hasAttribute('aria-label')) b.setAttribute('aria-label', b.title); });
    document.querySelectorAll('.field').forEach(field => { const label = field.querySelector('label'); const input = field.querySelector('input[id], textarea[id], select[id]'); if (label && input && !label.htmlFor) label.htmlFor = input.id; });
    $('contactSearch').addEventListener('input', renderContacts);
    if (QP.currentPage === 'chat' && new URLSearchParams(location.search).get('peer')) $('chatContainer').classList.add('in-conversation');
    $('openUntrustedBtn').addEventListener('click', () => {
      connectionFilter = 'all';
      $('contactConnectionFilter').value = 'all';
      setFilter('review');
      document.querySelector('[data-contact-filter="review"]').focus({preventScroll:true});
    });
    $('retryConnectionBtn').addEventListener('click', async () => {
      const button = $('retryConnectionBtn'); button.disabled = true;
      try { await QP.getStatus(true); QP.setText('connectionNoticeText', 'Estado actualizado. Recuperando las actualizaciones en directo…'); }
      catch { QP.setText('connectionNoticeText', 'No se puede conectar. Comprueba que QuicNet sigue abierto.'); }
      finally { button.disabled = false; }
    });
    QP.on('status_updated', renderHome);
    QP.on('ws_status', data => connectionChanged(data.connected));
    if (QP.state.status) renderHome(QP.state.status);
    if (QP.isWsConnected) connectionChanged(true);
    setTimeout(() => {
      if (QP.state.status) return;
      const message = 'No se pudieron cargar los contactos. Comprueba que QuicNet está abierto y pulsa Reintentar.';
      $('homeContacts').setAttribute('aria-busy', 'false');
      $('homeContacts').replaceChildren(QP.el('div', 'empty-state', message));
      QP.setText('contactSearchStatus', message);
      connectionChanged(false);
    }, 16000);
    setupDialogs();
  });
})();
