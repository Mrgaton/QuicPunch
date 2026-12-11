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
  let copiedInvitationCode = '';
  const belongsInReview = p => p.source !== 'pending' && !p.isTrusted;
  const needsReview = p => belongsInReview(p) && p.reviewEligible === true && !reviewedHashes.has(p.certHash);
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
    for (const attempt of snapshot.activeInterrogations || []) {
      let item = result.get(attempt.certHash);
      if (!item && attempt.certHash) { item = {...attempt, isTrusted:false, isSaved:false, source:'pending'}; result.set(attempt.certHash, item); }
      if (item && !item.isQuicConnected) { item.connectionState = 'connecting'; item.interrogationId = attempt.id; }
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

  function openContactInvitation(opener, { mode = 'receive', restore } = {}) {
    const dialog = $('addContactDialog');
    if (dialog.open) return;
    const share = mode === 'share';
    invitationOrigin = { opener, restore, accepted: false };
    $('invitationShare').hidden = !share;
    $('invitationReceive').hidden = share;
    $('addContactTitle').textContent = share ? 'Compartir mi invitación' : 'Usar una invitación recibida';
    $('invitationManualCopy').hidden = true;
    $('invitationCopyValue').value = '';
    copiedInvitationCode = '';
    renderInvitationFeedback(availableInvitation(status));
    $('returnFromInvitation').hidden = true;
    if (!$('tokenInput').readOnly) {
      $('connectFeedback').textContent = '';
      $('tokenInput').removeAttribute('aria-invalid');
      $('activateTokenTransport').hidden = true;
    }
    dialog.showModal();
    $('connectArea').scrollTop = 0;
    const target = share ? $('shareInvitationBtn') : $('tokenInput');
    (target.disabled ? $('closeAddContact') : target).focus({ preventScroll: true });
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
    return selected === 'review' ? belongsInReview(p) : !belongsInReview(p);
  }

  const contactState = p => p.isQuicConnected ? 'connected' : p.connectionState === 'connecting'
    ? 'connecting' : QP.isPeerAvailable?.(p) ? 'available' : 'disconnected';

  function contactSignals(card, peer) {
    const box = card.querySelector('.contact-card-signals');
    const presence = QP.userPresence?.(peer, status);
    const announced = !peer.isQuicConnected && QP.hasRecentDiscovery(peer);
    const location = peer.isTor || peer.networkType === 'Tor' || peer.activeTransport === 'Tor' ? null : peer.location;
    const signature = JSON.stringify([presence, announced, peer.lastUsedUtc, peer.lastConnectedUtc, peer.locationIsHistorical,
      location?.status, location?.countryCode, location?.country, location?.source, location?.advertised]);
    if (box.dataset.signature === signature) return;
    box.dataset.signature = signature;
    box.replaceChildren();
    if (presence?.state === 'connecting') box.append(QP.el('span', 'contact-connection-signal', presence.label));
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
    return contactButton(peer.lastConnectionError ? 'Reintentar' : 'Conectar', 'connect', peer, true);
  }

  function addContactSettings(card, header, peer) {
    const key = card.dataset.contactKey;
    const open = expandedContact === key;
    const panel = QP.el('div', 'contact-settings');
    panel.id = 'contact-settings-' + key;
    panel.hidden = !open;
    const gear = QP.button('', 'ghost', () => {
      expandedContact = open ? null : key;
      renderContacts();
    });
    const name = peer.name || 'contacto';
    gear.classList.add('contact-settings-toggle');
    gear.title = 'Ajustes del contacto';
    gear.setAttribute('aria-label', 'Ajustes de ' + name);
    gear.setAttribute('aria-controls', panel.id);
    gear.setAttribute('aria-expanded', String(open));
    gear.dataset.actionKey = key + ':settings';
    gear.innerHTML = '<svg class="icon" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"><use href="#ui-icon-contact-settings"></use></svg>';
    header.classList.add('has-settings');
    header.append(gear);

    if (open) {
      const actions = QP.el('div', 'contact-settings-actions');
      if (peer.interrogationId) actions.append(contactButton('Cancelar búsqueda', 'cancel', peer));
      else if (!peer.isQuicConnected && peer.connectionState !== 'connecting') actions.append(connectionAction(peer));
      if (!peer.isSaved && peer.source === 'live') actions.append(contactButton('Guardar contacto', 'save', peer));
      if (actions.childElementCount) panel.append(actions);
      if (peer.isSaved && peer.certHash) {
        const tor = peer.isTor || peer.networkType === 'Tor';
        panel.append(contactSetting(key, 'auto', {
          label: 'Conexión automática',
          description: 'Intenta reconectar cuando el contacto está disponible o se usó recientemente.',
          checked: peer.autoConnect,
          save: checked => toggleSavedAutoConnect(peer.certHash, checked)
        }));
        if (!tor) {
          panel.append(contactSetting(key, 'continuous', {
            label: 'Búsqueda continua por WAN',
            description: peer.autoConnect
              ? 'Reintenta con las direcciones guardadas aunque el descubrimiento esté desactivado.'
              : 'Activa la conexión automática para usar las direcciones guardadas sin descubrimiento.',
            checked: peer.continuousWanSearch && peer.autoConnect,
            disabled: !peer.autoConnect,
            save: checked => toggleSavedAutoConnect(peer.certHash, true, checked)
          }));
        }
        panel.append(contactSetting(key, 'administrator', {
          label: 'Administrador',
          description: 'Concede acceso automático a la cámara, el micrófono, la pantalla y los archivos.',
          checked: peer.profile === 'administrator',
          save: (_, input) => changeSavedAdministrator(peer, input)
        }));
      }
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
    const all = contacts(status);
    const inFilter = all.filter(p => matchesContactFilter(p));
    QP.setText('homeConnectedFilterCount', `Conectados (${inFilter.filter(p => p.isQuicConnected).length})`);
    QP.setText('homeConnectingFilterCount', `Conectando (${inFilter.filter(p => contactState(p) === 'connecting').length})`);
    QP.setText('homeAvailableFilterCount', `Detectados (${inFilter.filter(p => contactState(p) === 'available').length})`);
    const query = $('contactSearch').value.trim().toLocaleLowerCase('es');
    const list = inFilter.filter(p => (!query || `${p.name || ''} ${p.canonicalId || ''}`.toLocaleLowerCase('es').includes(query)) &&
      (connectionFilter === 'all' || contactState(p) === connectionFilter));
    const group = p => ['connected','connecting','available','disconnected'].indexOf(contactState(p));
    const time = p => Date.parse((sort === 'recent' ? null : p.lastUsedUtc) || p.lastConnectedUtc || '') || 0;
    list.sort((a, b) => group(a) - group(b) || (sort === 'usage' ? (b.usageCount || 0) - (a.usageCount || 0) || time(b) - time(a) : ['activity','recent'].includes(sort) ? time(b) - time(a) : 0) || String(a.name || '').localeCompare(String(b.name || ''), 'es') || String(a.certHash || a.id).localeCompare(String(b.certHash || b.id)));
    // Ignore rapidly changing telemetry: keep focus and card position stable during live updates.
    const hasContacts = all.some(p => !belongsInReview(p) || needsReview(p) || filter === 'review');
    const split = splitContacts.matches;
    if (!list.some(p => (p.certHash || p.id) === selectedContact)) selectedContact = list[0]?.certHash || list[0]?.id || null;
    if (!list.some(p => p.isTrusted && (p.certHash || p.id) === expandedContact)) expandedContact = null;
    const signature = JSON.stringify([query, filter, connectionFilter, sort, hasContacts, expandedContact, selectedContact, split,
      status.wan?.isStarted ?? status.wan?.running, status.tor?.isStarted ?? status.tor?.running,
      list.map(p => [p.id, p.certHash, p.name, p.isTrusted, needsReview(p), reviewedHashes.has(p.certHash), p.isSaved, p.isQuicConnected, p.connectionState, p.interrogationId, p.source, p.lastConnectionError, p.hasNameCollision, p.isTor, p.networkType, !!p.onionAddress, p.autoConnect, p.continuousWanSearch, p.profile, status.avatars?.[p.id], status.torAvatars?.[p.id], QP.userPresence?.(p, status)]), [...pending]]);
    if (signature === contactSignature) {
      const byKey = new Map(list.map(p => [p.certHash || p.id, p]));
      for (const card of $('homeContacts').querySelectorAll('[data-contact-key]')) {
        const peer = byKey.get(card.dataset.contactKey);
        if (peer) contactSignals(card, peer);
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
      const action = QP.button(label, '', () => {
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
      if (belongsInReview(p)) meta.append(QP.el('span', `badge ${awaitingReview ? 'yellow' : ''}`,
        awaitingReview ? 'Nuevo · pendiente de revisión' : reviewed ? 'Sin confianza · revisado' : 'Sin confianza'));
      if (p.hasNameCollision) {
        const warning = QP.el('span', 'badge yellow', 'Mismo nombre · otra identidad');
        warning.title = 'Su certificado es distinto al de un contacto guardado con este nombre.';
        meta.append(warning);
      }
      const actions = QP.el('div', 'contact-card-actions');
      card.append(title);
      if (split && belongsInReview(p)) copy.append(QP.el('span', 'contact-trust-label',
        reviewed ? 'Sin confianza · revisado' : 'Sin confianza'));
      const selected = card.dataset.contactKey === selectedContact;
      if (split) {
        const select = QP.button('', 'ghost', () => {
          selectedContact = card.dataset.contactKey;
          expandedContact = null;
          renderContacts();
        });
        select.classList.add('contact-select');
        select.innerHTML = '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#ui-icon-chevron"/></svg>';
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
      let activity;
      if (split) {
        detail.dataset.contactKey = card.dataset.contactKey;
        const profile = QP.identity.createCapsule(p, {snapshot: status, slot: 'contact-detail', showPresence: true, showLatency: true});
        profile.classList.add('contact-detail-profile');
        profile.dataset.actionKey = card.dataset.contactKey + ':identity';
        const badges = QP.el('div', 'contact-detail-badges');
        badges.append(QP.el('span', 'badge' + (p.isQuicConnected ? ' green' : ''),
          ['Conectado', 'Conectando…', 'Detectado', 'Sin conexión'][group(p)]));
        if (belongsInReview(p)) badges.append(QP.el('span', 'badge', reviewed ? 'Sin confianza · revisado' : 'Sin confianza'));
        detail.append(profile, badges);
        if (belongsInReview(p) && p.source === 'live' && !reviewed) detail.append(
          QP.el('p', 'contact-detail-context', 'Revisa este contacto antes de decidir si confías en él.'));
        activity = QP.el('div', 'contact-detail-activity');
        activity.id = 'contactDetailActivity';
        renderContactActivity(activity, card);
      }
      if (p.lastConnectionError && !p.isQuicConnected && p.connectionState !== 'connecting') target.append(
        QP.el('p', 'contact-error', 'No se pudo establecer la conexión. ' + p.lastConnectionError));
      if (p.isTrusted) {
        if (split) {
          const settings = addContactSettings(card, actions, p);
          actions.querySelector('.contact-settings-toggle').append(QP.el('span', '', 'Ajustes'));
          if (p.source === 'live' && p.id && QP.capabilities?.capabilities?.chat?.available !== false) {
            const message = QP.el('a', 'btn primary', 'Mensaje');
            message.href = '/chat.html?peer=' + encodeURIComponent(p.id);
            message.dataset.actionKey = card.dataset.contactKey + ':message';
            actions.prepend(message);
          }
          if (p.id && QP.capabilities?.capabilities?.voice?.available !== false) {
            const call = QP.button('Llamar', '', () => {
              QP.navigate('voice');
              QP.emit('focus_voice_peer', {peerId: p.id});
            });
            call.dataset.actionKey = card.dataset.contactKey + ':call';
            call.disabled = !p.isQuicConnected;
            actions.insertBefore(call, actions.querySelector('.contact-settings-toggle'));
          }
          target.append(actions, settings);
        } else card.append(addContactSettings(card, title, p));
      } else if (p.source === 'live') {
        actions.append(contactButton('Revisar contacto', 'review', p, true));
        actions.append(contactButton('Aceptar contacto', 'trust', p));
        if (!reviewed) actions.append(contactButton('No confiar', 'decline', p));
      } else if (p.connectionState !== 'connecting') actions.append(contactButton('Conectar y revisar', 'connect', p, true));
      if (!p.isTrusted && p.interrogationId) actions.prepend(contactButton('Cancelar búsqueda', 'cancel', p));
      if (meta.childElementCount && (!split || awaitingReview || p.hasNameCollision)) target.append(meta);
      if (actions.childElementCount && !actions.isConnected) target.append(actions);
      if (activity) target.append(activity);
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
      b.classList.toggle('active', b.dataset.contactFilter === filter);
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
    if (action === 'trust' || action === 'decline') {
      if (!p.certHash || ['trust', 'decline'].some(decision => pending.has(`${p.certHash || p.id}:${decision}`))) return;
      const key = button.dataset.actionKey;
      pending.add(key); renderContacts();
      try {
        await QP.api('/api/peer/trust', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({peerId:p.id, trust:action === 'trust'})});
        QP.toast(action === 'trust' ? 'Contacto aceptado. Ya puedes enviarle mensajes.' : 'Revisión guardada. El contacto permanece sin confianza.');
        await QP.getStatus(true);
      } catch (error) { QP.toast(error.message, 'error'); }
      finally { pending.delete(key); contactSignature = ''; renderContacts(); }
      return;
    }
    const key = button.dataset.actionKey;
    if (pending.has(key)) return;
    pending.add(key); button.disabled = true; button.textContent = action === 'save' ? 'Guardando…' : 'Conectando…';
    try {
      const path = action === 'save' ? '/api/save-peer' : p.isSaved ? '/api/connect-saved-peer' : p.source === 'live' ? '/api/peer/connect' : '/api/connect-discovered-peer';
      const body = action === 'save' ? { peerId: p.id, save: true, autoConnect: true } : p.isSaved ? { certHash:p.certHash } : p.source === 'live' ? { peerId: p.id } : { certHash: p.certHash, token: p.token };
      await QP.api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
      QP.toast(action === 'save' ? 'Contacto guardado.' : 'Conexión solicitada. El estado se actualizará aquí.');
      await QP.getStatus(true);
    } catch (error) { QP.toast(error.message, 'error'); }
    finally { pending.delete(key); contactSignature = ''; renderContacts(); }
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
        await QP.api('/api/peer/trust', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ peerId: p.id, trust }) });
        dialog.close();
        QP.toast(trust ? 'Contacto de confianza. Ya puedes enviarle un mensaje.' : 'Revisión guardada. El contacto permanece en Sin confianza.');
        await QP.getStatus(true);
      } catch (error) { QP.toast(error.message, 'error'); accept.disabled = reject.disabled = !hasFingerprint; cancel.disabled = false; }
    };
    const reject = QP.button('No confiar', '', () => decide(false));
    const accept = QP.button('Confiar en este contacto', 'primary', () => decide(true));
    accept.disabled = reject.disabled = !hasFingerprint;
    dialog.append(QP.el('p', 'muted', 'Si eliges «No confiar», la identidad seguirá sin verificar y se marcará como revisada. «Ahora no» conserva el aviso pendiente.'));
    actions.append(cancel, reject, accept); dialog.append(actions); document.body.append(dialog);
    const previous = document.activeElement;
    dialog.addEventListener('close', () => { dialog.remove(); if (previous?.isConnected) previous.focus(); }, { once: true });
    dialog.showModal(); cancel.focus();
  }

  function availableInvitation(snapshot) {
    const active = service => snapshot?.[service]?.isStarted !== false && snapshot?.[service]?.desiredEnabled !== false;
    const node = snapshot?.node;
    if (!node) return null;
    const wan = active('wan') && node.wanToken;
    const token = wan || (active('tor') && node.torToken);
    if (!token) return null;
    return {
      code: /^qp:\/\//i.test(token) ? token : `QP://${token}`,
      name: wan ? node.name : node.torName || 'Contacto Tor',
      id: wan ? node.id : undefined,
      certHash: wan ? node.certHash : node.torCertHash
    };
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
    const invitation = availableInvitation(next);
    QP.setText('homeAllFilterCount', generalCount);
    const channels = [next.discovery?.wan || {...next.discovery, serviceRunning:next.wan?.isStarted ?? next.wan?.running}, next.discovery?.tor].filter(c => c?.enabled && c.serviceRunning !== false);
    const relays = channels.reduce((sum,c) => sum + (c.connectedRelays || 0), 0);
    const confirmed = channels.some(c => c.lastAcknowledgedUtc && Date.now() - Date.parse(c.lastAcknowledgedUtc) < 120000);
    QP.setText('homeDiscoveryStatus', !channels.length ? 'Descubrimiento automático desactivado · puedes conectar por código' : relays > 0 ? `Descubrimiento: ${relays} ${relays === 1 ? 'servidor conectado' : 'servidores conectados'} · ${confirmed ? 'anuncio confirmado' : 'esperando confirmación del anuncio'}` : 'Sin servidores de descubrimiento · reintentando');
    QP.setText('homeSavedFilterCount', saved);
    QP.setText('homeContactCount', generalCount + unseen);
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
    QP.identity.mount($('invitationProfile'), {
      id: invitation ? invitation.id : torOnly ? undefined : next.node?.id,
      name: invitation?.name || (torOnly ? next.node?.torName : next.node?.name) || 'Este dispositivo',
      certHash: invitation?.certHash
    }, {
      snapshot: next, size: 'large', slot: 'invitation', caption: 'Ver huella del certificado'
    });
    const manualCode = $('invitationCopyValue');
    if (manualCode.value && manualCode.value !== invitation?.code) {
      manualCode.value = '';
      $('invitationManualCopy').hidden = true;
    }
    renderInvitationFeedback(invitation);
    renderContacts();
  }

  function renderInvitationFeedback(invitation) {
    const button = $('shareInvitationBtn');
    const copied = !!invitation && copiedInvitationCode === invitation.code;
    if (!copied) copiedInvitationCode = '';
    button.disabled = !invitation;
    if (button.dataset.copied !== String(copied)) {
      button.dataset.copied = String(copied);
      button.querySelector('use').setAttribute('href', copied ? '#ui-icon-check' : '#ui-icon-copy');
    }
    const hint = copied ? 'Invitación copiada. Envíala a la persona que quieras añadir.'
      : invitation ? 'La otra persona necesitará QuicNet para usarla.'
      : 'La invitación aparecerá cuando la red esté lista.';
    if ($('invitationHint').textContent !== hint) QP.setText('invitationHint', hint);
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
    const codeMenu = $('contactCodeMenu');
    const codeTrigger = $('contactCodeTrigger');
    const useCode = mode => {
      codeMenu.open = false;
      codeTrigger.focus();
      openContactInvitation(codeTrigger, {mode});
    };
    $('openShareInvitation').addEventListener('click', () => useCode('share'));
    codeMenu.querySelector('[data-focus-connect]').addEventListener('click', () => useCode('receive'));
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
    $('shareInvitationBtn').addEventListener('click', async () => {
      const invitation = availableInvitation(status);
      if (!invitation) return;
      const origin = invitationOrigin;
      const copied = await QP.copy(invitation.code, {notify:false});
      if (origin !== invitationOrigin || !$('addContactDialog').open || $('invitationShare').hidden ||
          availableInvitation(status)?.code !== invitation.code) return;
      if (copied) {
        copiedInvitationCode = invitation.code;
        $('invitationManualCopy').hidden = true;
        $('invitationCopyValue').value = '';
        renderInvitationFeedback(invitation);
      } else {
        copiedInvitationCode = '';
        renderInvitationFeedback(invitation);
        $('invitationManualCopy').hidden = false;
        $('invitationCopyValue').value = invitation.code;
        $('invitationCopyValue').focus();
        $('invitationCopyValue').select();
      }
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
