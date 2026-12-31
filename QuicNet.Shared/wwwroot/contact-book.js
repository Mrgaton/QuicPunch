/* Contactos guardados (Ajustes): compara de un vistazo qué puede hacer cada contacto y si se conecta solo,
   guarda a los conectados que faltan y limpia los que ya no se usan. Cada persona se gestiona en Inicio;
   aquí su menú abre esas mismas acciones (QP.contactActions) en lugar de repetirlas. */
(() => {
  const $ = id => document.getElementById(id);
  const PAGE = 30, SEARCH_FROM = 6;
  const rows = new Map();
  let snapshot = null, limit = PAGE, showHidden = false, unsavedSignature = '';

  const isTor = item => !!(item.isTor || item.networkType === 'Tor' || item.onionAddress);
  const fold = value => String(value || '').normalize('NFD').replace(/\p{M}/gu, '').toLocaleLowerCase('es');
  const nameOf = item => item.name || 'Contacto guardado';
  const post = (path, body) => QP.api(path, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
  const count = (total, one, many) => total === 1 ? '1 ' + one : total + ' ' + many;

  const kind = item => item.needsNewInvitation ? 'old' : item.isTrusted === false ? 'untrusted' : 'trusted';
  const attemptFor = item => (snapshot.activeInterrogations || []).find(entry => entry.certHash === item.certHash);

  /** Lo mismo que dice Inicio de esa persona, en una línea. */
  function stateText(item, live) {
    if (item.needsNewInvitation) return 'De una versión anterior. Añádelo de nuevo para conectar.';
    const tor = isTor(item), text = [];
    if (tor) text.push('Tor');
    if (!QP.peerInConnectionMode(item, snapshot)) text.push(tor ? 'conexión desactivada' : 'Conexión directa desactivada');
    else if (item.connectionPaused) text.push('Desconectado manualmente');
    else if (live?.isQuicConnected) {
      text.push('Conectado');
      if (live.ping > 0) text.push(Math.round(live.ping) + ' ms');
    } else {
      const attempt = attemptFor(item);
      if (attempt || live?.connectionState === 'connecting') text.push('Conectando…', attempt?.probeRounds >= 3 && 'sin respuesta por UDP');
      else {
        const seen = QP.contactDate(item.lastConnectedUtc);
        text.push(QP.isPeerAvailable({...item, ...live}) && 'Detectado', seen ? 'Última conexión: ' + seen : 'Sin conexiones registradas');
      }
    }
    return text.filter(Boolean).join(' · ');
  }

  function createRow(item) {
    const row = QP.el('li', 'saved-contact');
    row.dataset.contactKey = item.certHash;
    const identity = QP.el('div', 'saved-contact-identity');
    row.append(identity);
    const parts = {row, item, identity, kind: kind(item)};
    if (item.needsNewInvitation) {
      const actions = QP.el('div', 'set-actions');
      const again = QP.button('Añadir de nuevo', '', () => QP.openContactInvitation(again));
      actions.append(again, QP.button('Eliminar', 'ghost danger-text', () => deleteSavedPeer(parts.item)));
      row.append(actions);
      return parts;
    }
    if (item.isTrusted === false) {
      parts.access = QP.button('Revisar identidad', 'saved-contact-access', () => review(parts.item));
    } else {
      parts.access = QP.button('', 'saved-contact-access');
      parts.access.dataset.permissions = item.certHash;
      parts.access.setAttribute('aria-haspopup', 'dialog');
      parts.access.append(QuicMenu.icon('ui-icon-shield'), QP.el('span'));
    }
    const field = QP.el('label', 'saved-contact-auto');
    parts.auto = document.createElement('input');
    parts.auto.type = 'checkbox';
    parts.auto.setAttribute('role', 'switch');
    parts.auto.addEventListener('change', async () => {
      parts.saving = true;
      try { await toggleSavedAutoConnect(parts.item.certHash, parts.auto.checked); }
      finally { parts.saving = false; render(QP.state.status); }
    });
    field.append(QP.el('span', '', 'Conexión automática'), parts.auto);
    parts.menu = QP.button('', 'ghost saved-contact-menu');
    parts.menu.append(QuicMenu.icon('voice-icon-more'));
    parts.menu.title = 'Más opciones';
    QuicMenu.attach(parts.menu, () => ({items: QP.contactActions(parts.item), label: nameOf(parts.item), align: 'end'}));
    parts.guard = QP.el('div', 'saved-contact-guard');
    row.append(parts.access, field, parts.menu, parts.guard);
    return parts;
  }

  function updateRow(parts, item, live) {
    parts.item = item;
    const name = nameOf(item), state = stateText(item, live);
    const person = {...item, ...live, name};
    if (!person.isQuicConnected && !person.connectionPaused && attemptFor(item)) person.connectionState = 'connecting';
    const mark = QP.identity.mount(parts.identity, person, {snapshot, showPresence: true, showLatency: true, caption: state});
    const caption = mark.querySelector('.ci-caption');
    if (caption.textContent !== state) caption.textContent = state;
    if (!parts.menu) return;
    parts.menu.setAttribute('aria-label', 'Más opciones de ' + name);
    parts.auto.setAttribute('aria-label', 'Conectar automáticamente con ' + name);
    if (!parts.saving) parts.auto.checked = !!item.autoConnect;
    if (item.isTrusted === false) { parts.access.setAttribute('aria-label', 'Revisar identidad de ' + name); return; }
    const access = QP.permissions.summaryText(item.access) || 'Contacto';
    const label = parts.access.querySelector('span');
    if (label.textContent !== access) label.textContent = access;
    parts.access.setAttribute('aria-label', `Permisos de ${name}: ${access}`);
    // La verificación solo ocupa sitio cuando pide algo: falta, está abierta o se acaban los códigos.
    const verification = item.verification;
    const until = Date.parse(verification?.activeUntilUtc) > Date.now();
    const signature = JSON.stringify([name, access, verification, until, item.access?.needsSetup, item.access?.codeWaived]);
    if (parts.guard.dataset.signature === signature) return;
    parts.guard.dataset.signature = signature;
    const block = QP.adminGuard.summary(item);
    const quiet = block.hidden || verification?.configured && !until && verification.recoveryCodesLeft > 2;
    parts.guard.replaceChildren(...(quiet ? [] : [block]));
  }

  async function review(item) {
    const known = [...(snapshot.peers || []), ...(snapshot.verifiedContacts || [])]
      .find(peer => peer.certHash === item.certHash && peer.identityVerified !== false);
    if (known) { QP.reviewContact({...item, ...known}); return; }
    try {
      await post('/api/connect-saved-peer', {certHash: item.certHash});
      QP.toast('Conectando para comprobar su identidad. Podrás revisarla en cuanto responda.');
    } catch (error) { QP.toast(error.message, 'error'); }
  }

  function render(next) {
    if (!next) return;
    snapshot = next;
    const all = next.savedPeers || [];
    const hidden = all.filter(item => !item.needsNewInvitation && !QP.peerInConnectionMode(item, next));
    if (!hidden.length) showHidden = false;
    const visible = all.filter(item => showHidden || !hidden.includes(item));
    const query = fold($('savedContactSearch').value.trim());
    const found = visible.filter(item => !query || fold([item.name, item.onionAddress, ...(item.addresses || [])].join(' ')).includes(query))
      .sort((a, b) => Number(!!a.needsNewInvitation) - Number(!!b.needsNewInvitation) || nameOf(a).localeCompare(nameOf(b), 'es'));
    const shown = found.slice(0, limit);

    $('savedContactSearch').closest('.search-field').hidden = !query && visible.length < SEARCH_FROM;
    QP.setText('savedContactCount', query ? count(found.length, 'coincidencia', 'coincidencias') : count(visible.length, 'contacto', 'contactos'));
    $('savedContactHead').hidden = !visible.length;
    $('savedContactColumns').hidden = !shown.some(item => !item.needsNewInvitation);
    $('savedPeersEmpty').hidden = shown.length > 0;
    QP.setText('savedPeersEmpty', query ? 'Sin coincidencias. Prueba otro nombre o dirección.'
      : hidden.length ? 'Ningún contacto guardado usa la conexión activa.'
        : 'Todavía no has guardado contactos. Añade uno con su código de invitación.');
    $('moreSavedContacts').hidden = found.length <= limit;
    $('hiddenSavedContacts').hidden = !hidden.length;
    const tor = hidden.length && isTor(hidden[0]);
    QP.setText('hiddenSavedText', `${count(hidden.length, 'contacto usa', 'contactos usan')} ${tor ? 'Tor' : 'la conexión directa'}, que ahora está ${tor ? 'desactivado' : 'desactivada'}.`);
    QP.setText('hiddenSavedToggle', showHidden ? 'Ocultar' : 'Mostrar');
    $('contactCleanup').hidden = !visible.length;

    const body = $('savedPeersBody'), live = new Map((next.peers || []).map(peer => [peer.certHash, peer]));
    const focused = body.contains(document.activeElement) ? document.activeElement : null;
    const wanted = new Map(shown.map(item => [item.certHash, item]));
    for (const [hash, parts] of rows) {
      const item = wanted.get(hash);
      if (item && kind(item) === parts.kind) continue;
      parts.row.remove(); rows.delete(hash);
    }
    shown.forEach((item, index) => {
      let parts = rows.get(item.certHash);
      if (!parts) rows.set(item.certHash, parts = createRow(item));
      updateRow(parts, item, live.get(item.certHash));
      if (body.children[index] !== parts.row) body.insertBefore(parts.row, body.children[index] || null);
    });
    if (focused?.isConnected && document.activeElement !== focused) focused.focus({preventScroll: true});
    renderUnsaved((next.peers || []).filter(peer => peer.isTrusted && !peer.isSaved && peer.isQuicConnected && QP.peerInConnectionMode(peer, next)));
  }

  // De confianza y conectados, pero sin guardar: se pierden al desconectarse.
  function renderUnsaved(peers) {
    $('unsavedContacts').hidden = !peers.length;
    $('saveAllBtn').hidden = peers.length < 2;
    const signature = JSON.stringify(peers.map(peer => [peer.id, peer.certHash, peer.name]));
    if (signature === unsavedSignature) return;
    unsavedSignature = signature;
    $('unsavedPeersBody').replaceChildren(...peers.map(peer => {
      const row = QP.el('li', 'saved-contact is-unsaved'), identity = QP.el('div', 'saved-contact-identity'), actions = QP.el('div', 'set-actions');
      row.dataset.contactKey = peer.certHash;
      QP.identity.mount(identity, peer, {snapshot, showPresence: true, showLatency: true, caption: (isTor(peer) ? 'Tor · ' : '') + 'Conectado'});
      const save = QP.button('Guardar', '', () => change(save, '/api/save-peer', {peerId: peer.id, save: true, autoConnect: true}, 'Contacto guardado.'));
      const untrust = QP.button('Retirar confianza', 'ghost danger-text', () => QP.untrustContact(peer, untrust));
      save.setAttribute('aria-label', 'Guardar a ' + nameOf(peer));
      untrust.setAttribute('aria-label', 'Retirar la confianza a ' + nameOf(peer));
      actions.append(untrust, save);
      row.append(identity, actions);
      return row;
    }));
  }

  async function change(button, path, body, message) {
    button.disabled = true;
    try {
      const result = await post(path, body);
      QP.toast(typeof message === 'function' ? message(result) : message);
      await QP.getStatus(true);
    } catch (error) { QP.toast(error.message, 'error'); }
    finally { button.disabled = false; }
  }

  /** Nadie sale marcado de serie: que alguien tenga el equipo apagado no significa que sobre. */
  async function openCleanup(opener) {
    let offline;
    opener.disabled = true;
    try { ({offline = []} = await post('/api/saved-peers-clear-offline', {})); }
    catch (error) { QP.toast(error.message, 'error'); return; }
    finally { opener.disabled = false; }
    const saved = new Map((snapshot.savedPeers || []).map(item => [item.certHash, item]));
    const time = item => Date.parse(item.lastConnectedUtc) || 0;
    const items = offline.map(entry => saved.get(entry.certHash))
      .filter(item => item && (showHidden || item.needsNewInvitation || QP.peerInConnectionMode(item, snapshot)))
      .sort((a, b) => time(a) - time(b) || nameOf(a).localeCompare(nameOf(b), 'es'));
    if (!items.length) { QP.toast('Todos tus contactos guardados están disponibles ahora. No hay nada que limpiar.'); return; }

    const dialog = QP.el('dialog', 'confirmation-dialog contact-cleanup');
    const heading = QP.el('h2', '', 'Elige qué contactos eliminar');
    heading.id = 'contactCleanupHeading';
    dialog.setAttribute('aria-labelledby', heading.id);
    const list = QP.el('ul', 'contact-cleanup-list');
    list.append(...items.map(item => {
      const row = QP.el('li'), label = QP.el('label'), input = document.createElement('input'), copy = QP.el('span');
      input.type = 'checkbox';
      input.value = item.certHash;
      const seen = QP.contactDate(item.lastConnectedUtc);
      copy.append(QP.el('strong', '', nameOf(item)), QP.el('small', '', (isTor(item) ? 'Tor · ' : '') + (item.needsNewInvitation ? 'De una versión anterior'
        : seen ? 'Última conexión: ' + seen : 'Sin conexiones registradas')));
      label.append(input, copy);
      row.append(label);
      return row;
    }));
    const chosen = () => [...list.querySelectorAll('input:checked')].map(input => input.value);
    const cancel = QP.button('Cancelar', '', () => dialog.close());
    const remove = QP.button('Eliminar', 'danger', async () => {
      const certHashes = chosen();
      remove.disabled = cancel.disabled = true;
      try {
        const {removedCount = 0} = await post('/api/saved-peers-clear-offline', {certHashes});
        dialog.close();
        QP.toast(removedCount === certHashes.length ? count(removedCount, 'contacto eliminado.', 'contactos eliminados.')
          : `${count(removedCount, 'contacto eliminado', 'contactos eliminados')}. El resto se ha conectado mientras elegías y se conserva.`);
        await QP.getStatus(true);
      } catch (error) { QP.toast(error.message, 'error'); remove.disabled = false; }
      finally { cancel.disabled = false; }
    });
    remove.disabled = true;
    list.addEventListener('change', () => {
      const total = chosen().length;
      remove.disabled = !total;
      remove.textContent = total ? 'Eliminar ' + count(total, 'contacto', 'contactos') : 'Eliminar';
    });
    const actions = QP.el('div', 'dialog-actions');
    actions.append(cancel, remove);
    dialog.append(heading, QP.el('p', '', 'Ahora mismo no están conectados. Al eliminarlos pierden la confianza y los permisos, y tendrás que volver a invitarlos.'), list, actions);
    dialog.addEventListener('close', () => { dialog.remove(); if (opener.isConnected) opener.focus({preventScroll: true}); }, {once: true});
    document.body.append(dialog);
    dialog.showModal();
  }

  document.addEventListener('DOMContentLoaded', () => {
    const refilter = () => { limit = PAGE; render(snapshot); };
    $('savedContactSearch').addEventListener('input', refilter);
    $('hiddenSavedToggle').addEventListener('click', () => { showHidden = !showHidden; refilter(); });
    $('moreSavedContacts').addEventListener('click', () => {
      const start = limit;
      limit += PAGE;
      render(snapshot);
      $('savedPeersBody').children[start]?.querySelector('.identity-mark')?.focus();
    });
    $('inviteSavedPeerBtn').addEventListener('click', event => QP.openContactInvitation(event.currentTarget));
    $('addSavedPeerBtn').addEventListener('click', () => openSavedPeerEditor());
    $('saveAllBtn').addEventListener('click', event => change(event.currentTarget, '/api/save-all-peers', {},
      result => count(result.savedCount || 0, 'contacto guardado.', 'contactos guardados.')));
    $('contactCleanupBtn').addEventListener('click', event => void openCleanup(event.currentTarget));
    QP.on('status_updated', render);
    render(QP.state.status);
  });
})();
