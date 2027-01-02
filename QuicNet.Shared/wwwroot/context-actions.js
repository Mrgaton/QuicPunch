/* Qué ofrece el clic derecho (o la pulsación larga) en cada pantalla. El menú se dibuja en context-menu.js.
   Las acciones reutilizan los botones y funciones que ya existen: así comparten permisos, avisos y estados.
   Orden: general, inicio, mensajes, llamadas, ajustes, red privada, disco, velocidad, tablas y registros. */
document.addEventListener('DOMContentLoaded', () => {
  const $ = id => document.getElementById(id);
  const register = QuicMenu.register, controls = QuicMenu.fromControls;
  const press = control => control && {label:'', disabled:control.disabled, restoreFocus:false, action:() => control.click()};
  const shown = control => !!control && !control.hidden && !control.closest('[hidden], .hidden');
  /** Una acción que pulsa un botón de la página; desaparece si el botón no está disponible ahora. */
  const via = (control, label, icon, more) => shown(control) && {...press(control), label, icon, title:control.disabled ? control.title : '', ...more};
  const copy = (label, text) => text && {label, icon:'ui-icon-copy', action:() => QP.copy(String(text).trim())};
  const go = (page, label, icon, url) => ({label, icon, restoreFocus:false, action:() => QP.navigate(page, url)});
  const plain = element => (element?.textContent || '').replace(/\s+/g, ' ').trim();

  // ---- General ----
  const networkModes = () => ({label:'Modo de conexión', icon:'network-icon-wan', items:() => [
    ...[...document.querySelectorAll('#headerNetworkSwitch [data-connection-mode]')].map(button => ({label:plain(button), radio:true,
      checked:button.getAttribute('aria-pressed') === 'true', disabled:button.disabled || button.getAttribute('aria-disabled') === 'true', restoreFocus:false, action:() => button.click()})),
    '-', go('settings', 'Ajustes de conexión', 'ui-icon-contact-settings', '/settings.html?section=connection')]});
  const quiet = () => {
    const dnd = !!QP.state.status?.presence?.doNotDisturb;
    return QP.state.status?.presence && {label:'No molestar', checked:dnd, action:() => $(dnd ? 'presenceAvailable' : 'presenceDnd').click()};
  };
  const invite = () => ({label:'Añadir un contacto', icon:'menu-icon-plus', restoreFocus:false, action:() => $('contactCodeTrigger').click()});
  const places = () => ({label:'Ir a', icon:'menu-icon-open', items:() => [...document.querySelectorAll('.nav-wrap a.nav-link[data-page]')]
    .map(link => ({label:plain(link.querySelector('span:not(.nav-badge)') || link), radio:true, checked:link.dataset.page === QP.currentPage, restoreFocus:false, action:() => link.click()}))});
  // The background of any screen: never an empty menu.
  register('body', element => document.querySelector('dialog[open]') ? [] : [places(), networkModes(), quiet(), '-', invite(),
    {label:'Notificaciones', icon:'menu-icon-read', restoreFocus:false, action:() => $('openNotificationHistory').click()},
    QP.currentPage !== 'settings' && go('settings', 'Ajustes', 'ui-icon-contact-settings')], 'QuicNet');
  register('.nav-wrap .nav-link[data-page]', link => link.dataset.page === 'settings'
    ? [{label:'Abrir Ajustes', icon:'menu-icon-open', restoreFocus:false, action:() => link.click()}, '-', ...settingsSections()]
    : [{label:'Abrir ' + plain(link.querySelector('span:not(.nav-badge)') || link), icon:'menu-icon-open', restoreFocus:false, action:() => link.click()},
      link.dataset.page === 'chat' && {label:'Nueva conversación', icon:'menu-icon-plus', disabled:$('chatNewBtn').hidden, restoreFocus:false, action:() => { QP.navigate('chat'); $('chatNewBtn').click(); }},
      link.dataset.page === 'dashboard' && invite(),
      link.dataset.page === 'voice' && go('settings', 'Ajustes de voz y vídeo', 'ui-icon-contact-settings', '/settings.html?section=media')], 'Navegación');
  register('.header-tools, .topbar', () => [networkModes(), invite(), quiet()], 'Conexión');
  register('#selfPresenceArea', () => {
    const presence = QP.state.status?.presence, node = QP.state.status?.node;
    return [presence && {label:'Disponible', radio:true, checked:!presence.doNotDisturb, action:() => $('presenceAvailable').click()},
      presence && {label:'No molestar', radio:true, checked:!!presence.doNotDisturb, action:() => $('presenceDnd').click()},
      {label:'Opciones de estado…', icon:'contact-icon-options', restoreFocus:false, action:() => $('selfPresenceButton').click()}, '-',
      go('settings', 'Editar mi perfil', 'contact-icon-edit', '/settings.html?section=profile'),
      copy('Copiar mi identificador', node?.id)];
  }, 'Mi perfil');
  register('#notificationHistoryList li', row => [copy('Copiar texto', plain(row.querySelector('p'))),
    via(row.querySelector('.dialog-close'), 'Eliminar', 'contact-icon-delete', {danger:true}), '-', via($('clearNotifications'), 'Borrar todo', 'menu-icon-erase', {danger:true})], 'Notificación');
  register('.toast', toast => [copy('Copiar aviso', toast.firstChild?.textContent), {label:'Cerrar aviso', icon:'presence-icon-close', action:() => toast.remove()}], 'Aviso');
  register('#floatingCall', () => [via($('floatingCallOpen'), 'Abrir llamada', 'voice-icon-expand'), ...room()], 'Llamada en curso');

  // ---- Inicio ----
  register('.contact-card, #homeContactDetail', element => QP.contactActions(element.dataset.contactKey), 'Contacto');
  register('.contact-quick-actions .btn', () => []);
  register('#settings-contacts [data-contact-key]', row => QP.contactActions(row.dataset.contactKey), 'Contacto');
  register('#view-dashboard', () => {
    const choices = (select, label, icon) => ({label, icon, items:() => [...select.options].map(option => ({label:option.textContent, radio:true, checked:option.selected,
      action:() => { select.value = option.value; select.dispatchEvent(new Event('change', {bubbles:true})); }}))});
    return [invite(), {label:'Buscar un contacto', icon:'ui-icon-search', restoreFocus:false, action:() => $('contactSearch').focus()}, '-',
      choices($('contactSort'), 'Ordenar por', 'menu-icon-sort'), choices($('contactConnectionFilter'), 'Mostrar', 'contact-icon-options'), '-', networkModes(), quiet()];
  }, 'Contactos');

  // ---- Mensajes ----
  register('.message-row', row => { const item = renderedMessageItems.get(row); return item ? messageActions(item, row) : []; }, 'Opciones del mensaje');
  register('.dm-peer', row => conversationActions(row.dataset.peerId), 'Conversación');
  register('.dm-sidebar, .dm-list', () => [via($('chatNewBtn'), 'Nueva conversación', 'menu-icon-plus'), invite(),
    {label:'Buscar conversaciones', icon:'ui-icon-search', restoreFocus:false, action:() => $('chatPeerSearch').focus()}], 'Conversaciones');
  register('.conversation-head', () => selectedPeerId ? conversationActions(selectedPeerId, true) : [], 'Conversación');
  register('.conversation-pane', () => {
    if (!selectedPeerId) return [];
    return [{label:'Adjuntar', icon:'chat-icon-attach', disabled:$('attachBtn').disabled, items:attachmentActions},
      {label:'Buscar en la conversación', icon:'ui-icon-search', disabled:$('chatSearchToggleBtn').disabled, restoreFocus:false, action:toggleInChatSearch},
      shown($('chatPinnedBar')) && {label:'Mensajes fijados', icon:'ui-icon-pin', restoreFocus:false, action:() => ChatSocial.showPins()},
      retention(), '-', {label:'Seleccionar todo el texto', icon:'menu-icon-select', restoreFocus:false, action:() => getSelection().selectAllChildren($('messages'))}];
  }, 'Conversación');
  register('#messageInput', () => [{label:'Dictar', icon:'voice-icon-mic', disabled:$('dictateBtn').disabled, restoreFocus:false, action:() => ChatDictation.start()},
    {label:'Insertar emoji', icon:'chat-icon-reaction', disabled:$('emojiBtn').disabled, restoreFocus:false, action:() => EmojiPicker.open()},
    {label:'Adjuntar', icon:'chat-icon-attach', disabled:$('attachBtn').disabled, items:attachmentActions}]);
  function retention() {
    const options = [...document.querySelectorAll('#chatHistoryOptions [data-duration]')];
    return options.length && {label:'Borrado automático', icon:'chat-icon-clock', items:() => options.map(option => ({label:plain(option.querySelector('strong') || option), radio:true,
      checked:option.getAttribute('aria-selected') === 'true', restoreFocus:false, action:() => option.click()}))};
  }
  function conversationActions(peerId, current = peerId === selectedPeerId) {
    const peer = chatTrustedPeers(chatStatus).find(item => item.id === peerId);
    // What concerns the person goes in its own submenu: here the conversation comes first.
    const [heading, ...person] = peer ? QP.contactActions(peer, {chat:false}) : [], split = person.indexOf('-');
    return [heading, !current && {label:'Abrir conversación', icon:'contact-icon-message', restoreFocus:false, action:() => openChatPeer(peerId)},
      unreadChatMessages.get(peerId)?.size && {label:'Marcar como leída', icon:'chat-icon-checks', action:() => { clearChatUnread(peerId); void sendVisibleChatReadReceipts(peerId); }},
      person.slice(0, split), person.length && {label:'Contacto', icon:'voice-icon-user', items:person.slice(split + 1)}, '-',
      current && {label:'Buscar en la conversación', icon:'ui-icon-search', disabled:$('chatSearchToggleBtn').disabled, restoreFocus:false, action:toggleInChatSearch},
      current && retention(), '-',
      peer && {label:'Cambiar nombre local', icon:'contact-icon-edit', restoreFocus:false, action:() => openChatAlias(peerId)},
      peer && {label:'Cerrar conversación', detail:'Conserva el historial', icon:'presence-icon-close', restoreFocus:false, action:() => closeConversation(peerId)},
      {label:'Borrar historial…', icon:'chat-icon-trash', danger:true, restoreFocus:false, action:() => clearConversation(peerId)}].flat();
  }

  // ---- Llamadas ----
  /** Los mismos mandos que la barra inferior de la llamada, con su texto y estado actuales. */
  function room() {
    const items = [['voicePanelMicBtn'], ['voicePanelCameraBtn'], ['voicePanelShareBtn'], ['voicePanelDeafenBtn'], ['voiceScreenSettingsBtn']].map(([id]) => {
      const button = $(id);
      return shown(button) && {...press(button), label:button.title || plain(button), icon:button.querySelector('use')?.getAttribute('href')?.slice(1)};
    });
    return [...items, '-', !$('voiceLeaveBtn').disabled && via($('voiceLeaveBtn'), $('voiceLeaveBtn').title || 'Colgar', 'voice-icon-hangup', {danger:true})];
  }
  const inCall = () => !$('voiceLeaveBtn').disabled;
  register('#view-voice', () => [!inCall() && via($('voiceStartCallBtn'), 'Llamar a un contacto', 'voice-icon-phone'), ...(inCall() ? [via($('voiceDockInvite'), 'Añadir a la llamada', 'voice-icon-users'), '-', ...room()] : []), '-',
    go('settings', 'Ajustes de voz y vídeo', 'voice-icon-settings', '/settings.html?section=media')], 'Llamada');
  register('.voice-contact', row => {
    const peer = QP.findPeer(row.dataset.peerId), call = row.querySelector('.voice-contact-call');
    return [via(call, plain(call), 'voice-icon-phone'), '-', peer && QP.contactActions(peer, {call:false})].flat();
  }, 'Contacto');
  // The menu of a person has volume sliders and live states of its own: right click opens that one.
  register('.voice-participant:not(.voice-self-tile)', (card, {event}) => {
    const menu = card.querySelector('.voice-person-menu');
    if (!shown(menu) || !menu.checkVisibility()) return controls(card);
    if (event && !menu.contains(event.target)) { menu.open = true; menu.querySelector('summary').focus({preventScroll:true}); }
    return true;
  });
  register('.voice-person-popover', () => true);
  register('.screen-tile', tile => {
    const button = (selector, icon, more) => { const control = tile.querySelector(selector); return shown(control) && {...press(control), label:control.title || plain(control), icon, ...more}; };
    const person = tile.querySelector('.voice-person-menu') || document.querySelector(`.voice-participant[data-call-peer-id="${CSS.escape(tile.dataset.streamPeerId || '')}"] .voice-person-menu`);
    return [button('.screen-fullscreen-btn', 'voice-icon-expand'), button('.screen-theater-btn', 'voice-icon-focus'), button('.screen-mute-btn', 'voice-icon-volume'), '-',
      button('.screen-transmission-btn', 'voice-icon-settings'), button('.screen-info-btn', 'voice-icon-info'),
      QP.videoDelay && {label:'Ver retardo', checked:QP.videoDelay.isOpen(tile.dataset.streamPeerId), restoreFocus:false, action:() => QP.videoDelay.toggle(tile.dataset.streamPeerId)},
      tile.classList.contains('is-local-stream') ? button('.screen-tile-actions > .danger', 'voice-icon-stop', {danger:true})
        : person?.checkVisibility() && {label:'Más opciones de ' + (tile.getAttribute('aria-label') || 'esta persona'), icon:'voice-icon-more', restoreFocus:false, action:() => { person.open = true; }}];
  }, 'Vídeo');

  // ---- Ajustes ----
  function settingsSections() {
    return [...document.querySelectorAll('[data-settings-section]')].filter(tab => !tab.hidden).map(tab => ({label:plain(tab), radio:true,
      checked:QP.currentPage === 'settings' && tab.getAttribute('aria-selected') === 'true', restoreFocus:false,
      action:() => QP.currentPage === 'settings' ? tab.click() : QP.navigate('settings', '/settings.html?section=' + tab.dataset.settingsSection)}));
  }
  const name = row => plain(row.querySelector('strong, label, h3, legend, h4')) || 'Ajuste';
  function settingItems(row) {
    const items = [];
    for (const input of row.querySelectorAll('input[type=checkbox]')) if (shown(input)) items.push({label:input.checked ? 'Desactivar' : 'Activar', icon:'ui-icon-check', disabled:input.disabled, action:() => input.click()});
    for (const select of row.querySelectorAll('select')) if (shown(select)) items.push(...[...select.options].filter(option => !option.hidden).map(option => ({label:option.textContent, radio:true, checked:option.selected,
      disabled:select.disabled || option.disabled, action:() => { select.value = option.value; select.dispatchEvent(new Event('input', {bubbles:true})); select.dispatchEvent(new Event('change', {bubbles:true})); }})));
    for (const radio of row.querySelectorAll('input[type=radio]')) if (shown(radio)) items.push({label:plain(radio.closest('label')) || radio.value, radio:true, checked:radio.checked, disabled:radio.disabled, action:() => radio.click()});
    items.push('-', ...controls(row));
    const value = row.querySelector('input[readonly], code, .mono');
    if (value) items.push('-', copy('Copiar valor', value.value ?? value.textContent));
    return items.length > 1 ? [{heading:name(row)}, ...items] : [];
  }
  register('.set-row, .connection-switch-row', settingItems, 'Ajuste');
  register('#view-settings', () => [{label:'Ir a la sección', icon:'contact-icon-options', items:settingsSections}, '-', networkModes(), quiet()], 'Ajustes');

  // ---- Red privada ----
  register('.vpn-zone-card', card => [via(card.querySelector('.vpn-zone-open'), 'Abrir zona', 'menu-icon-open'), '-',
    copy('Copiar la IP de este equipo', card.querySelector('dd.mono')?.textContent.replace('—', '')), copy('Copiar la subred', card.querySelector('.vpn-zone-subnet')?.textContent)], 'Zona');
  register('.vpn-zone-device', row => {
    const address = row.querySelector('.vpn-zone-actions button');
    return [{heading:plain(row.querySelector('strong'))}, {...press(address), label:'Copiar IP', detail:plain(address), icon:'ui-icon-copy'}, '-', ...controls(row).slice(1)];
  }, 'Dispositivo');
  register('.vpn-zone-option', row => [{heading:name(row)}, ...controls(row)], 'Ajuste de la zona');
  register('#vpnZoneDetail', detail => controls(detail, '.vpn-zone-back, .vpn-zone-detail-ip button, .vpn-tabs button, .vpn-zone-device-head button'), 'Zona');
  register('#view-vpn', () => [via($('vpnCreateZone'), 'Crear zona', 'menu-icon-plus'), via($('vpnJoinZone'), 'Unirme a una zona', 'contact-icon-connect'), via($('vpnImportZone'), 'Importar archivo', 'chat-icon-document')], 'Red privada');

  // ---- Disco virtual ----
  register('.disk-share', row => [via(row.querySelector('.disk-name'), 'Abrir', 'disk-icon-folder'), '-',
    ...(row.dataset.selected === 'true' ? controls($('diskActions')) : []), '-', copy('Copiar nombre', plain(row.querySelector('strong'))), copy('Copiar ubicación', plain(row.querySelector('.disk-root')))], 'Acceso compartido');
  register('#diskFiles > *', row => row.matches('p') ? [] : [via(row.querySelector('.disk-folder-name'), 'Abrir carpeta', 'disk-icon-folder'), ...controls(row, 'button:not(.disk-folder-name), a.btn'), '-', copy('Copiar nombre', row.querySelector('strong, .disk-name')?.textContent)], 'Archivo');
  register('#view-virtual-disk', () => [
    via($('diskUploadLabel'), 'Subir archivos', 'disk-icon-share'), via($('diskFolderUploadLabel'), 'Subir una carpeta', 'disk-icon-folder'), via($('diskMkdir'), 'Nueva carpeta', 'menu-icon-plus'), via($('diskUp'), 'Subir un nivel', 'ui-icon-back'), '-',
    via($('diskExplore'), 'Compartir carpeta o unidad', 'disk-icon-folder'), via($('diskPickFolder'), 'Compartir carpeta', 'disk-icon-folder'), via($('diskShareToggle'), plain($('diskShareToggleLabel')), 'disk-icon-share'), '-',
    via($('diskRefresh'), 'Actualizar', 'ui-icon-retry')], 'Disco virtual');

  // ---- Prueba de velocidad ----
  function speedResult() {
    const value = id => plain($(id)).replace(/^—$/, '');
    const lines = [['Bajada', 'speedTestMetricDownload'], ['Subida', 'speedTestMetricUpload'], ['Latencia en reposo', 'speedTestMetricIdleRtt'], ['Latencia con tráfico', 'speedTestMetricRtt']]
      .map(([label, id]) => [label, value(id)]).filter(([, text]) => text);
    return lines.length ? lines.map(line => line.join(': ')).join('\n') : '';
  }
  register('#view-speedtest', () => [via($('startSpeedTestBtn'), 'Iniciar prueba', 'chat-icon-play'), via($('cancelSpeedTestBtn'), 'Cancelar prueba', 'presence-icon-close', {danger:true}), copy('Copiar resultado', speedResult()), '-',
    !$('clearSpeedTestHistoryBtn').disabled && via($('clearSpeedTestHistoryBtn'), 'Limpiar historial', 'menu-icon-erase', {danger:true})], 'Prueba de velocidad');

  // ---- Tablas y registros ----
  register('.data-table tbody tr', row => {
    const cells = [...row.cells].filter(cell => !cell.querySelector('button, select, input')).map(plain).filter(Boolean);
    if (row.querySelector('.empty-cell')) return [];
    const details = row.querySelector('.speed-history-details');
    return [...(details ? [via(details, 'Ver mediciones', 'voice-icon-info')] : controls(row)), '-', cells.length && copy('Copiar fila', cells.join('\t'))];
  }, 'Fila');
  register('.log-row', row => [{label:row.open ? 'Ocultar detalles' : 'Ver detalles', icon:'voice-icon-info', action:() => { row.open = !row.open; }}, copy('Copiar evento', row.innerText.replace(/\s*\n\s*/g, ' · '))], 'Evento');
});
