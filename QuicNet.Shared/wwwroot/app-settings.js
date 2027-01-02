(() => {
  const $ = id => document.getElementById(id);
  const features = { messages: 'Mensajes', calls: 'Llamadas', files: 'Archivos', screen: 'Pantalla compartida', system: 'Avisos de la aplicación' };
  const contactFields = { enabled: 'Avisos', popup: 'Ventanas', sound: 'Sonido' };
  const flags = { Enabled: 'enabled', Desktop: 'desktop', InApp: 'inApp', Sound: 'sound', Preview: 'preview', WhileFocused: 'whileFocused', NewContacts: 'newContacts', Dnd: 'doNotDisturb', QuietHours: 'quietHours' };
  let settings, confirmed, retry, loading = false, revision = 0, savedRevision = 0, saving, saveTimer;
  let latestPresence, presenceRevision = 0, testNoticeOpener = null;
  let systemControlsSound = false;
  QP.on('user_presence_changed', value => {
    latestPresence = value; presenceRevision++;
    if (!settings) return;
    for (const saved of [confirmed,retry]) if (saved) {
      saved.notifications.doNotDisturb = value.doNotDisturb;
      saved.notifications.doNotDisturbUntil = value.doNotDisturbUntil || null;
    }
    settings.notifications.doNotDisturb = value.doNotDisturb;
    settings.notifications.doNotDisturbUntil = value.doNotDisturbUntil || null;
    $('noticeDnd').checked = value.doNotDisturb;
    $('noticeDndUntil').value = value.doNotDisturbUntil ? localDate(new Date(value.doNotDisturbUntil)) : '';
    updatePanels();
  });
  function status(text, state = '') { if (state === 'error') QP.reportError?.(new Error(text), 'Ajustes'); $('appBehaviorStatus').textContent = text; $('appBehaviorStatus').dataset.state = state; }
  function showTestNotice(message, title = 'Prueba de notificaciones', opener = document.activeElement) {
    $('notificationTestTitle').textContent = title; $('notificationTestMessage').textContent = message;
    const dialog = $('notificationTestDialog');
    if (!dialog.open) { testNoticeOpener = opener; dialog.showModal(); }
    $('notificationTestClose').focus();
  }
  function restoreTestNoticeFocus() {
    const opener = testNoticeOpener;
    testNoticeOpener = null;
    if (opener?.isConnected && !opener.disabled) opener.focus({preventScroll:true});
  }
  let systemNotice, contactLimit = 30;
  function showDeliveryState() {
    const now = new Date(), clock = time(now.getHours() * 60 + now.getMinutes());
    const start = $('noticeQuietStart').value, end = $('noticeQuietEnd').value;
    const quiet = $('noticeQuietHours').checked && start && end &&
      (start < end ? clock >= start && clock < end : clock >= start || clock < end);
    const until = $('noticeDndUntil').value;
    const dnd = $('noticeDnd').checked && (!until || new Date(until) > now);
    const desktop = $('noticeDesktop').checked;
    const button = $('noticeResume'), warning = $('noticeGlobalWarning');
    function show(title, hint = '', action = '', target = '') {
      if ($('noticeEffective').textContent !== title) $('noticeEffective').textContent = title;
      if (warning.textContent !== hint) warning.textContent = hint;
      warning.hidden = !hint;
      button.hidden = !action;
      button.textContent = action;
      button.onclick = () => {
        const control = $(target);
        if (!control) return;
        if (target === 'noticeEnabled' || target === 'noticeDnd') control.click();
        control.focus();
        control.scrollIntoView({block:'nearest'});
      };
    }
    const custom = Object.values(settings?.notifications.features || {}).filter(item => item && Object.values(item).includes(false)).length;
    $('noticeTypeCount').textContent = custom ? '(' + custom + ' con cambios)' : '';
    if (!$('noticeEnabled').checked) {
      $('outgoingToneQuiet').textContent = 'Tono silenciado porque los avisos están desactivados.';
      return show('Avisos desactivados', 'Se aplica a todos los contactos.', 'Activar', 'noticeEnabled');
    }
    $('outgoingToneQuiet').textContent = dnd ? 'Tono silenciado por No molestar.' : quiet ? 'Tono silenciado por el horario.' : '';
    if (dnd) return show('No molestar', (until ? 'Hasta el ' + new Date(until).toLocaleString('es') + '. ' : '') + 'No molestar silencia también las excepciones.', 'Reactivar avisos', 'noticeDnd');
    if (quiet) return show(start === end ? 'Silencio todo el día' : 'Silencio hasta las ' + end, '', 'Cambiar horario', 'noticeQuietStart');
    if (desktop && systemNotice?.enabled === false && systemNotice.canOpenSettings)
      return show('El sistema bloquea los avisos', '', 'Revisar permisos', systemNotice.canRequestPermission ? 'requestNotificationPermission' : 'openNotificationSettings');
    if (!$('noticeSound').checked || Number($('noticeVolume').value) === 0)
      return show(desktop && systemControlsSound ? 'Timbre silenciado' : 'Sin sonido', '', 'Revisar sonido', $('noticeSound').checked ? 'noticeVolume' : 'noticeSound');
    if (!desktop && !$('noticeInApp').checked) return show('Solo sonido', '', 'Revisar ventanas', 'noticeInApp');
    if (!$('noticeWhileFocused').checked) return show('Avisos en segundo plano', 'Los avisos se silencian mientras usas QuicNet.');
    show('Avisos activos');
  }
  function updatePanels() {
    $('elevatedStartup').disabled = !$('startWithSystem').checked;
    if ($('elevatedStartup').disabled) $('elevatedStartup').checked = false;
    QP.setUnavailable($('elevatedStartup').closest('.set-row'), $('startWithSystem').checked ? '' : 'Inicio con el sistema desactivado',
      'Activa antes que QuicNet se inicie con el sistema.');
    $('noticeDndOptions').hidden = !$('noticeDnd').checked;
    $('noticeQuietOptions').hidden = !$('noticeQuietHours').checked;
    $('notificationBackgroundHelp').hidden = $('runInBackground').checked;
    const nativeSound = systemControlsSound && $('noticeDesktop').checked;
    $('noticeTone').closest('.set-row').hidden = nativeSound;
    $('noticeVolumeLabel').textContent = nativeSound ? 'Volumen del timbre' : 'Volumen';
    $('previewNoticeSound').hidden = nativeSound;
    showDeliveryState();
  }
  function renderSystemStatus(value) {
    systemNotice = value;
    const box = $('notificationSystemStatus');
    systemControlsSound = !!value?.systemControlsSound;
    updatePanels();
    box.hidden = !value?.canOpenSettings;
    if (box.hidden) return;
    $('notificationSystemMessage').textContent = value.message;
    $('requestNotificationPermission').hidden = !value.canRequestPermission;
    box.dataset.state = !value.enabled || !value.soundEnabled ? 'warning' : 'ready';
    $('notificationSystemSoundHelp').hidden = !value.systemControlsSound;
  }
  async function refreshSystemStatus() {
    if (document.hidden || !$('settings-notifications')?.checkVisibility()) return;
    try { renderSystemStatus(await QP.api('/api/notifications/status')); }
    catch { /* Keep the last known state; the connection banner reports outages. */ }
  }
  const labels = new Map();
  const rule = () => ({ enabled: true, popup: true, sound: true });
  function hash(value) {
    if (/^[a-f0-9]{64}$/i.test(value || '')) return value.toUpperCase();
    try { const bytes = atob(value || ''); return bytes.length === 32 ? [...bytes].map(c => c.charCodeAt(0).toString(16).padStart(2, '0')).join('').toUpperCase() : ''; } catch { return ''; }
  }
  function time(minutes) { return String(Math.floor(minutes / 60)).padStart(2, '0') + ':' + String(minutes % 60).padStart(2, '0'); }
  function localDate(date) { return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16); }
  function ruleRow(name, value, changed) {
    const row = QP.el('div', 'notice-rule'); row.append(QP.el('strong', '', name));
    for (const [key, text] of [['enabled', 'Avisos'], ['popup', 'Ventanas'], ['sound', 'Sonido']]) {
      const label = QP.el('label', 'check-line'); const input = document.createElement('input'); input.type = 'checkbox'; input.checked = value[key];
      input.setAttribute('aria-label', text + ': ' + name); input.setAttribute('role', 'switch');
      input.addEventListener('change', () => { value[key] = input.checked; changed?.(); });
      label.append(input, QP.el('span', 'sr-only', text)); row.append(label);
    }
    return row;
  }
  function renderContacts(status = QP.state.status) {
    if (!settings) return;
    const peers = new Map();
    labels.clear();
    for (const peer of [...(status?.savedPeers || []), ...(status?.peers || [])]) {
      const key = hash(peer.certHash); if (!key) continue;
      const merged = {...peers.get(key),...peer};
      labels.set(key, merged.savedName || merged.name || 'Contacto ' + key.slice(0, 8));
      peers.set(key,merged);
    }
    const box = $('noticeContactRules');
    const expanded = new Set([...box.querySelectorAll('details[open]')].map(row => row.dataset.contact));
    const focusedId = box.contains(document.activeElement) ? document.activeElement.id : null;
    const scrollTop = box.scrollTop;
    box.replaceChildren();
    const fold = value => value.normalize('NFD').replace(/\p{M}/gu,'').toLocaleLowerCase('es');
    const query = fold($('noticeContactSearch').value.trim());
    const n = settings.notifications;
    const customized = key => Object.keys(contactFields).some(field => typeof n.contacts[key]?.[field] === 'boolean');
    const keys = [...new Set([...labels.keys(), ...Object.keys(n.contacts)])]
      .sort((a, b) => (labels.get(a) || a).localeCompare(labels.get(b) || b, 'es', {sensitivity: 'base'}));
    const updateCount = () => {
      const count = keys.filter(customized).length;
      $('noticeExceptionsCount').textContent = count ? '(' + count + ')' : '';
      $('noticeContactCount').textContent = `${keys.length} ${keys.length === 1 ? 'contacto' : 'contactos'} · ${count} ${count === 1 ? 'personalizado' : 'personalizados'}`;
    };
    updateCount();
    $('noticeMore').hidden = true;
    const counts = new Map();
    for (const name of labels.values()) counts.set(fold(name), (counts.get(fold(name)) || 0) + 1);
    for (const key of keys) {
      const name = labels.get(key) || 'Contacto ' + key.slice(0, 8);
      const peer = peers.get(key);
      if (query && !fold([name,peer?.name,peer?.deviceName].join(' ')).includes(query)) continue;
      if ($('noticeOnlyCustom').checked && !customized(key)) continue;
      if (box.childElementCount >= contactLimit) { $('noticeMore').hidden = false; break; }
      const row = QP.el('details', 'notice-contact'); row.dataset.contact = key; row.open = expanded.has(key);
      const summary = QP.el('summary', ''); summary.id = 'noticeContact-' + key;
      const avatar = QP.el('span','avatar picker-avatar');
      QP.paintAvatar?.(avatar,{...peer,name});
      avatar.classList.toggle('online', !!peer?.isQuicConnected);
      avatar.setAttribute('aria-hidden','true');
      summary.append(avatar);
      const copy = QP.el('span', 'notice-contact-copy'), state = QP.el('small', '');
      copy.append(QP.el('strong', '', name), state);
      if (counts.get(fold(name)) > 1) copy.append(QP.el('small','',[peer?.deviceName, key.slice(-6)].filter(Boolean).join(' · ')));
      const badge = QP.el('span', 'notice-contact-badge'); summary.append(copy, badge);
      const controls = QP.el('div', 'notice-contact-controls');
      const selects = new Map();
      for (const [field, text] of Object.entries(contactFields)) {
        const label = QP.el('label', 'field'); label.append(QP.el('span', '', text));
        const select = QP.el('select', 'select'); select.id = `noticeContact-${key}-${field}`;
        select.setAttribute('aria-label', text + ': ' + name);
        for (const [value, caption] of [['inherit', ''], ['true', 'Activado'], ['false', 'Desactivado']]) {
          const option = QP.el('option', '', caption); option.value = value; select.append(option);
        }
        select.addEventListener('change', () => {
          const value = {...n.contacts[key]};
          if (select.value === 'inherit') delete value[field]; else value[field] = select.value === 'true';
          if (Object.values(value).some(value => typeof value === 'boolean')) n.contacts[key] = value;
          else delete n.contacts[key];
          refresh(); updateCount();
          if ($('noticeOnlyCustom').checked && !customized(key)) queueMicrotask(() => renderContacts());
        });
        selects.set(field, select); label.append(select); controls.append(label);
      }
      const reset = QP.el('button', 'btn ghost sm', 'Usar todos los predeterminados'); reset.type = 'button';
      reset.addEventListener('click', () => {
        delete n.contacts[key]; refresh(); updateCount(); changed();
        if ($('noticeOnlyCustom').checked) { renderContacts(); $('noticeContactSearch').focus(); }
        else selects.get('enabled').focus();
      });
      const foot = QP.el('div', 'notice-contact-foot');
      foot.append(QP.el('small', '', 'Solo los valores personalizados dejan de seguir los predeterminados.'), reset);
      function refresh() {
        const value = n.contacts[key] || {}, effective = {};
        for (const [field, select] of selects) {
          effective[field] = value[field] ?? n.contactDefaults[field];
          select.options[0].textContent = 'Predeterminado: ' + (n.contactDefaults[field] ? 'sí' : 'no');
          select.value = typeof value[field] === 'boolean' ? String(value[field]) : 'inherit';
        }
        const custom = customized(key);
        badge.textContent = custom ? 'Personalizado' : 'Predeterminados';
        row.dataset.custom = String(custom); reset.disabled = !custom;
        state.textContent = !effective.enabled ? 'Sin avisos' : effective.popup && effective.sound ? 'Ventanas y sonido' :
          effective.popup ? 'Solo ventanas' : effective.sound ? 'Solo sonido' : 'Sin ventanas ni sonido';
      }
      refresh(); row.append(summary, controls, foot); box.append(row);
    }
    if (!box.childElementCount) box.append(QP.el('p', 'muted notice-contact-empty', keys.length ?
      ($('noticeOnlyCustom').checked && !query ? 'Todos tus contactos usan los predeterminados.' : 'No hay contactos que coincidan con estos filtros.') : 'Tus contactos aparecerán aquí cuando los añadas.'));
    if (focusedId) ($(focusedId) || $('noticeContactSearch')).focus({preventScroll: true});
    box.scrollTop = scrollTop;
  }
  function renderContactDefaults() {
    const n = settings.notifications;
    const descriptions = {enabled: 'Permitir avisos de los contactos.', popup: 'Mostrar avisos del sistema y dentro de QuicNet.', sound: 'Reproducir avisos y timbres de llamada.'};
    const box = $('noticeContactDefaults'); box.replaceChildren();
    for (const [key, text] of Object.entries(contactFields)) {
      const label = QP.el('label', 'check-line'), input = document.createElement('input');
      input.type = 'checkbox'; input.id = 'noticeContactDefault-' + key; input.checked = n.contactDefaults[key];
      input.setAttribute('role', 'switch'); input.setAttribute('aria-label', text + ': predeterminado de contactos');
      const copy = QP.el('span', ''); copy.append(QP.el('strong', '', text), QP.el('small', '', descriptions[key]));
      label.append(input, copy); box.append(label);
      input.addEventListener('change', () => { n.contactDefaults[key] = input.checked; renderContacts(); });
    }
  }
  function restore(value) {
    settings = structuredClone(value);
    const focus = document.activeElement?.id;
    $('startWithSystem').checked = settings.startWithSystem; $('runInBackground').checked = settings.runInBackground;
    $('elevatedStartup').checked = !!settings.elevatedStartup;
    for (const [suffix, key] of Object.entries(flags)) $('notice' + suffix).checked = settings.notifications[key];
    const n = settings.notifications;
    $('noticeTone').value = n.tone; $('noticeVolume').value = n.volume; $('noticeVolumeValue').textContent = n.volume + ' %';
    $('noticeQuietStart').value = time(n.quietStart); $('noticeQuietEnd').value = time(n.quietEnd);
    $('noticeDndUntil').value = n.doNotDisturbUntil ? localDate(new Date(n.doNotDisturbUntil)) : '';
    $('noticeFeatureRules').replaceChildren();
    for (const [key, name] of Object.entries(features)) {
      n.features[key] ||= rule(); $('noticeFeatureRules').append(ruleRow(name, n.features[key]));
    }
    renderContactDefaults(); renderContacts(); updatePanels();
    if (focus) $(focus)?.focus({preventScroll:true});
  }
  async function load() {
    if (loading || saving || retry || revision !== savedRevision) return;
    loading = true; $('retryAppBehavior').classList.add('hidden');
    const presenceAtStart = presenceRevision;
    try {
      const response = await QP.api('/api/app/preferences'); settings = response.settings;
      settings.notifications.contactDefaults = {...rule(), ...settings.notifications.contactDefaults};
      settings.notifications.contacts ||= {};
      if (presenceRevision > presenceAtStart && latestPresence) {
        settings.notifications.doNotDisturb = latestPresence.doNotDisturb;
        settings.notifications.doNotDisturbUntil = latestPresence.doNotDisturbUntil || null;
      }
      $('elevatedStartupOption').hidden = !response.startupSupported || !response.elevatedStartupHelp;
      $('elevatedStartupHelp').textContent = response.elevatedStartupHelp || '';
      $('appPlatformHelp').textContent = response.platformHelp;
      $('openBatterySettings').hidden = !response.batteryUsageSupported;
      renderSystemStatus(response.notificationStatus);
      $('appBehaviorFields').disabled = false; $('startWithSystem').disabled = !response.startupSupported;
      QP.setUnavailable($('startWithSystem').closest('.set-row'), response.startupSupported ? '' : 'No disponible en este dispositivo',
        'Este sistema no permite que QuicNet se inicie solo.');
      restore(settings);
      confirmed = structuredClone(settings);
      retry = null;
      status('Cambios automáticos');
    } catch (error) { status(error.message, 'error'); $('retryAppBehavior').classList.remove('hidden'); }
    finally { loading = false; }
  }
  function collect() {
    if (!settings) return false;
    for (const id of ['noticeDndUntil', 'noticeQuietStart', 'noticeQuietEnd']) {
      const active = id === 'noticeDndUntil' ? $('noticeDnd').checked : $('noticeQuietHours').checked;
      if (active && !$(id).checkValidity()) { status('Completa la fecha o la hora para aplicar el cambio.', 'error'); return false; }
    }
    settings.startWithSystem = $('startWithSystem').checked; settings.runInBackground = $('runInBackground').checked;
    if (!$('elevatedStartupOption').hidden) settings.elevatedStartup = $('elevatedStartup').checked;
    for (const [suffix, key] of Object.entries(flags)) settings.notifications[key] = $('notice' + suffix).checked;
    const n = settings.notifications;
    n.volume = Number($('noticeVolume').value); n.tone = $('noticeTone').value;
    const minutes = id => { const [h, m] = $(id).value.split(':').map(Number); return h * 60 + m; };
    if ($('noticeQuietStart').validity.valid) n.quietStart = minutes('noticeQuietStart');
    if ($('noticeQuietEnd').validity.valid) n.quietEnd = minutes('noticeQuietEnd');
    n.doNotDisturbUntil = $('noticeDndUntil').value ? new Date($('noticeDndUntil').value).toISOString() : null;
    return true;
  }
  async function flush() {
    clearTimeout(saveTimer);
    if (!settings) return false;
    if (saving) return saving;
    saving = (async () => {
      while (savedRevision < revision) {
        const submitted = revision, payload = JSON.stringify(settings);
        status('Aplicando cambios…'); $('retryAppBehavior').classList.add('hidden');
        try {
          await QP.api('/api/app/preferences', { method: 'POST', headers: {'Content-Type':'application/json'}, body: payload, signal:AbortSignal.timeout(15000), keepalive: new Blob([payload]).size < 60000 });
          confirmed = JSON.parse(payload);
          savedRevision = submitted;
        } catch (error) {
          if (revision > submitted) continue;
          retry = JSON.parse(payload);
          savedRevision = revision;
          restore(confirmed);
          status('No se ha aplicado el cambio: ' + error.message, 'error');
          $('retryAppBehavior').classList.remove('hidden'); return false;
        }
      }
      status('Todos los cambios aplicados', 'saved'); return true;
    })();
    try { return await saving; } finally { saving = null; }
  }
  function changed(delay = 0) {
    updatePanels();
    if (!collect()) return;
    retry = null;
    revision++; clearTimeout(saveTimer);
    if (delay) { status('Aplicando cambios…'); saveTimer = setTimeout(flush, delay); }
    else flush();
  }
  document.addEventListener('DOMContentLoaded', () => {
    if (!$('appBehaviorForm')) return;
    document.querySelectorAll('#appBehaviorFields input[type=checkbox]').forEach(input => input.setAttribute('role', 'switch'));
    $('appBehaviorForm').addEventListener('submit', event => { event.preventDefault(); changed(); });
    $('appBehaviorForm').addEventListener('change', event => { if (!['noticeContactSearch', 'noticeOnlyCustom', 'outgoingToneEnabled'].includes(event.target.id)) changed(); });
    $('testAppNotification').addEventListener('click', async () => {
      const button = $('testAppNotification'); button.disabled = true;
      try {
        if (!collect() || !await flush()) return;
        const result = await QP.api('/api/notifications/test', {method:'POST'});
        $('noticeTestResult').dataset.error = String(result?.sent === false);
        $('noticeTestResult').textContent = result?.message || 'Prueba enviada.';
        if (result?.sent === false) {
          showTestNotice(result.message, result.reason === 'do_not_disturb' ? 'Estás en modo No molestar' : 'Prueba de notificaciones', button);
          status(result.message, 'warning'); return;
        }
        status(result?.message || 'Prueba enviada.', 'saved');
      } catch (error) {
        $('noticeTestResult').dataset.error = 'true';
        $('noticeTestResult').textContent = error.message;
        status(error.message, 'error');
      }
      finally { button.disabled = false; }
    });
    const testDialog = $('notificationTestDialog');
    function dismissTestNotice(event) {
      event.preventDefault();
      testDialog.close();
      restoreTestNoticeFocus();
    }
    $('notificationTestClose').addEventListener('click', dismissTestNotice);
    testDialog.addEventListener('cancel', dismissTestNotice);
    testDialog.addEventListener('close', () => {
      if (!testDialog.open) restoreTestNoticeFocus();
    });
    $('openNotificationSettings').addEventListener('click', async () => {
      try { await QP.api('/api/notifications/system-settings', {method:'POST'}); }
      catch (error) { showTestNotice(error.message); }
    });
    $('requestNotificationPermission').addEventListener('click', async event => {
      const button = event.currentTarget;
      button.disabled = true;
      try {
        renderSystemStatus(await QP.api('/api/notifications/request-permission', {method:'POST'}));
        if (button.hidden) $('openNotificationSettings').focus();
      } catch (error) { showTestNotice(error.message, 'Permiso de avisos', button); }
      finally { button.disabled = false; }
    });
    window.addEventListener('focus', refreshSystemStatus);
    document.addEventListener('visibilitychange', refreshSystemStatus);
    QP.on('settings_section_changed', ({section}) => { if (section === 'notifications') refreshSystemStatus(); });
    const ringtone = $('notificationRingtonePreview'), ringButton = $('testCallRingtone');
    const previewSound = $('previewNoticeSound');
    const stopRingtone = () => {
      previewSound.textContent = 'Escuchar sonido'; previewSound.setAttribute('aria-pressed','false');
      ringtone.pause(); ringtone.removeAttribute('src'); ringtone.load();
      ringButton.textContent = 'Probar tono de llamada'; ringButton.setAttribute('aria-pressed', 'false');
    };
    for (const control of [ringButton,previewSound]) control.addEventListener('click', async () => {
      if (control.getAttribute('aria-pressed') === 'true') { stopRingtone(); return; }
      stopRingtone();
      const volume = Number($('noticeVolume').value);
      if (volume === 0) { showTestNotice('El volumen está a cero. Súbelo para escuchar la muestra.', 'Volumen silenciado'); return; }
      ringtone.src = '/api/notifications/ringtone?volume=' + volume +
        (control === previewSound ? '&tone=' + encodeURIComponent($('noticeTone').value) : '');
      control.textContent = 'Detener tono'; control.setAttribute('aria-pressed', 'true');
      try { await ringtone.play(); }
      catch (error) { if (error.name !== 'AbortError') { stopRingtone(); showTestNotice('No se pudo reproducir el sonido. Comprueba los altavoces y vuelve a intentarlo.'); } }
    });
    ringtone.addEventListener('ended', stopRingtone);
    ringtone.addEventListener('error', () => {
      if (!ringtone.hasAttribute('src')) return;
      stopRingtone(); showTestNotice('No se pudo cargar el sonido. Vuelve a intentarlo.');
    });
    QP.on('view_changed', () => { if (!document.getElementById('settings-notifications')?.checkVisibility()) stopRingtone(); });
    QP.on('settings_section_changed', ({section}) => { if (section !== 'notifications') stopRingtone(); });
    window.addEventListener('pagehide', stopRingtone);
    $('retryAppBehavior').addEventListener('click', () => {
      if (!settings) return load();
      if (retry) restore(retry);
      changed();
    });
    const filterContacts = () => { contactLimit = 30; renderContacts(); $('noticeContactRules').scrollTop = 0; };
    $('noticeContactSearch').addEventListener('input', filterContacts);
    $('noticeOnlyCustom').addEventListener('change', filterContacts);
    $('noticeMore').addEventListener('click', () => {
      const first = contactLimit;
      contactLimit += 30;
      renderContacts();
      $('noticeContactRules').children[first]?.querySelector('summary')?.focus();
    });
    const refreshDelivery = () => {
      if (settings && !document.hidden && $('settings-notifications')?.checkVisibility()) showDeliveryState();
    };
    setInterval(refreshDelivery, 15000);
    QP.on('settings_section_changed', refreshDelivery);
    $('noticeVolume').addEventListener('input', () => { $('noticeVolumeValue').textContent = $('noticeVolume').value + ' %'; changed(150); });
    document.querySelectorAll('[data-notice-snooze]').forEach(button => button.addEventListener('click', () => {
      const until = new Date();
      if (button.dataset.noticeSnooze === 'tomorrow') {
        until.setDate(until.getDate() + 1);
        until.setHours(8,0,0,0);
      } else until.setTime(until.getTime() + Number(button.dataset.noticeSnooze) * 3600000);
      $('noticeDnd').checked = true;
      $('noticeDndUntil').value = localDate(until);
      changed();
    }));
    $('openBatterySettings').addEventListener('click', async () => {
      const button = $('openBatterySettings');
      button.disabled = true;
      try { await QP.api('/api/app/battery-settings', {method:'POST'}); }
      catch (error) { status(error.message, 'error'); }
      finally { button.disabled = false; }
    });
    $('quitAppBtn').addEventListener('click', async () => {
      if (!await QP.confirmAction({
        title: '¿Salir de QuicNet?',
        message: 'Se desconectarán las sesiones activas de este dispositivo.',
        confirmLabel: 'Salir de QuicNet',
        danger: true
      })) return;
      try { await QP.api('/api/shutdown', { method: 'POST' }); $('appBehaviorStatus').textContent = 'QuicNet se está cerrando.'; }
    catch (error) { $('appBehaviorStatus').textContent = error.message; }
    });
    let contactsKey = '';
    QP.on('status_updated', status => {
      const signature = JSON.stringify([...(status.savedPeers || []), ...(status.peers || [])].map(p => [p.certHash, p.name, p.isQuicConnected, p.avatarHash]));
      if (signature !== contactsKey) { contactsKey = signature; renderContacts(status); }
    });
    const client = window.crypto?.randomUUID?.() || String(Date.now()) + Math.random();
    let lastFocused, activeChat = null, sequence = 0, leaving = false, presenceTimer;
    const reportPresence = (focused, chatPeerId) => QP.api('/api/notifications/presence', { method: 'POST', keepalive: true,
      body: JSON.stringify({ client, focused, chatPeerId, sequence: ++sequence }) }).catch(() => {});
    const presence = (heartbeat = false) => {
      if (leaving) return;
      const focused = !document.hidden && document.hasFocus();
      if (!focused) {
        clearInterval(presenceTimer);
        presenceTimer = undefined;
      } else if (presenceTimer === undefined) {
        presenceTimer = setInterval(() => presence(true), 15000);
      }
      const chatPeerId = focused ? chatNotificationPeer() : null;
      if (!heartbeat && focused === lastFocused && chatPeerId === activeChat) return;
      const previousChat = activeChat;
      lastFocused = focused;
      activeChat = chatPeerId;
      if (activeChat && activeChat !== previousChat) {
        for (const toast of document.querySelectorAll('.toast[data-chat-peer-id]')) {
          if (toast.dataset.chatPeerId === activeChat) toast.remove();
        }
        QP.emit('chat_opened_for_notifications', {peerId:activeChat});
      }
      void reportPresence(focused, chatPeerId);
    };
    QP.on('app_notice', notice => {
      const category = notice.Category || notice.category;
      const chatPeerId = notice.ChatPeerId || notice.chatPeerId;
      if (chatPeerId && chatPeerId === activeChat) return;
      const tag = notice.Tag || notice.tag || '';
      // In the call, the video itself is the news.
      if (tag.startsWith('video:') && QP.currentPage === 'voice') return;
      const title = notice.Title || notice.title, text = notice.Message || notice.message, id = notice.Id || notice.id || '';
      const review = tag.startsWith('review:');
      // Somebody new can wait until the call ends: it stays in the list of notices.
      if (review && QP.currentPage === 'voice') { QP.emit('notice_history', {message:title + ': ' + text, id, category, tag}); return; }
      const label = review ? 'Revisar' : (notice.Call || notice.call) === 'missed' ? 'Ver llamadas' : {messages:'Abrir conversación',calls:'Ver llamada',files:'Ver archivo',screen:'Ver pantalla'}[category] || 'Abrir';
      QP.toast(title + ': ' + text, category === 'error' ? 'error' : '',
        {title, text, label, href:notice.Url || notice.url, chatPeerId, category, tag, noticeId:id, peerId:notice.PeerId || notice.peerId,
          opened:review ? () => $('openUntrustedBtn')?.click() : undefined});
    });
    const updatePresence = () => presence();
    QP.on('view_changed', updatePresence);
    QP.on('chat_conversation_changed', updatePresence);
    QP.on('notification_presence_refresh', () => presence(true));
    window.addEventListener('focus', updatePresence);
    window.addEventListener('blur', updatePresence);
    document.addEventListener('visibilitychange', updatePresence);
    window.matchMedia('(max-width: 680px)').addEventListener('change', updatePresence);
    window.addEventListener('pageshow', () => { leaving = false; presence(true); });
    window.addEventListener('pagehide', () => {
      if (settings && revision !== savedRevision) flush();
      leaving = true;
      clearInterval(presenceTimer);
      presenceTimer = undefined;
      lastFocused = false;
      activeChat = null;
      void reportPresence(false, null);
    });
    presence(); load();
  });
})();
