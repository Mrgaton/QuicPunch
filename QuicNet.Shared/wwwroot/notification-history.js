(() => {
  const opener = document.getElementById('openNotificationHistory');
  const dialog = document.getElementById('notificationHistory');
  const filter = document.getElementById('notificationHistoryFilter');
  const list = document.getElementById('notificationHistoryList');
  const empty = document.getElementById('notificationHistoryEmpty');
  const row = document.getElementById('notificationHistoryRow');
  const clear = document.getElementById('clearNotifications');
  const undo = document.getElementById('undoNotificationDelete');
  const status = dialog.querySelector('[role="status"]');
  const filters = [...filter.querySelectorAll('button')];
  const history = new Map();
  let selected = 'all';
  let removed = [];
  // Status snapshots replay recent server errors. Remember only opaque IDs, never message text.
  const storageKey = 'quicnet.dismissedErrors';
  const dismissed = new Set();
  try {
    const saved = JSON.parse(sessionStorage.getItem(storageKey) || '[]');
    if (Array.isArray(saved)) saved.slice(-60).forEach(id => dismissed.add(id));
  } catch { /* Storage may be disabled in the web view. */ }

  function rememberDismissals() {
    while (dismissed.size > 60) dismissed.delete(dismissed.values().next().value);
    try { sessionStorage.setItem(storageKey, JSON.stringify([...dismissed])); } catch { /* Keep in memory. */ }
  }

  const dateFormat = new Intl.DateTimeFormat(document.documentElement.lang, {
    day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit'
  });
  const icons = new Map([
    ['calls', ['voice-icon-phone', 'Llamada']],
    ['screen', ['voice-icon-screen', 'Pantalla']],
    ['messages', ['contact-icon-message', 'Mensaje']],
    ['warning', ['notice-icon-warning', 'Advertencia']],
    ['error', ['notice-icon-error', 'Error']],
    ['notice', ['ui-icon-bell', 'Aviso']]
  ]);

  function recent() {
    return [...history.values()].sort((left, right) => right.timestamp - left.timestamp || right.sequence - left.sequence);
  }

  let sequence = 0;
  function setUnread(unread) {
    opener.toggleAttribute('data-unread', unread);
    if (unread) opener.setAttribute('aria-description', 'Hay novedades');
    else opener.removeAttribute('aria-description');
  }

  function add({id, type, category, message, timestamp, tag}) {
    if (typeof message !== 'string' || !message.trim() || (id && (history.has(id) || dismissed.has(id)))) return false;
    // The latest about the same thing is the one that counts.
    if (tag) for (const [key, entry] of history) if (entry.tag === tag) history.delete(key);
    const key = id || sequence + 1;
    const date = Date.parse(timestamp);
    const kind = String(type).toLowerCase() === 'error' ? 'error' : 'notice';
    history.set(key, {
      key, kind, tag, message: message.slice(0, 2048),
      icon: kind === 'error' ? 'error' : type === 'warn' || type === 'warning' ? 'warning' : category,
      timestamp: Number.isFinite(date) ? date : Date.now(),
      sequence: ++sequence
    });
    if (history.size > 60) history.delete(recent().at(-1).key);
    return true;
  }

  function visibleEntries() {
    return recent().filter(entry => selected === 'all' || entry.kind === selected);
  }

  function render() {
    const focused = document.activeElement?.closest('#notificationHistoryList li')?.dataset.sequence;
    const entries = visibleEntries();
    const errors = [...history.values()].filter(entry => entry.kind === 'error').length;
    const counts = {all: history.size, error: errors, notice: history.size - errors};
    for (const button of filters) {
      button.setAttribute('aria-pressed', String(button.value === selected));
      button.querySelector('span').textContent = counts[button.value];
    }
    undo.hidden = !removed.length;
    clear.hidden = !entries.length;
    clear.textContent = {all:'Borrar todo', notice:'Borrar avisos', error:'Borrar errores'}[selected];
    list.hidden = !entries.length;
    empty.hidden = entries.length !== 0;
    empty.textContent = {
      all: 'No hay notificaciones.',
      error: 'No hay errores recientes.',
      notice: 'No hay avisos recientes.'
    }[selected];
    list.replaceChildren(...entries.map((entry, index) => {
      const item = row.content.firstElementChild.cloneNode(true);
      item.dataset.kind = entry.kind;
      item.dataset.sequence = entry.sequence;
      const [symbol, label] = icons.get(entry.icon) || icons.get('notice');
      const icon = item.querySelector('.notice-symbol');
      icon.setAttribute('aria-label', label);
      icon.querySelector('use').setAttribute('href', '#' + symbol);
      if (entry.icon === 'warning') icon.classList.add('is-warning');
      const message = item.querySelector('p');
      message.textContent = entry.message;
      message.id = 'notification-message-' + entry.sequence;
      const date = new Date(entry.timestamp);
      const time = item.querySelector('time');
      time.textContent = dateFormat.format(date);
      time.dateTime = date.toISOString();
      time.title = date.toLocaleString(document.documentElement.lang);
      const remove = item.querySelector('button');
      remove.setAttribute('aria-describedby', message.id);
      remove.addEventListener('click', () => dismiss([entry], index));
      return item;
    }));
    if (focused) list.querySelector('[data-sequence="' + focused + '"] button')?.focus({preventScroll:true});
  }

  function dismiss(entries, index) {
    removed = entries;
    for (const entry of entries) {
      history.delete(entry.key);
      if (entry.kind === 'error' && typeof entry.key === 'string') dismissed.add(entry.key);
    }
    rememberDismissals();
    render();
    status.textContent = entries.length === 1 ? 'Notificación eliminada.' : entries.length + ' notificaciones eliminadas.';
    const next = list.children[index] || list.lastElementChild;
    (next?.querySelector('button') || undo).focus({preventScroll:true});
  }

  clear.addEventListener('click', () => dismiss(visibleEntries()));
  undo.addEventListener('click', () => {
    for (const entry of removed) {
      dismissed.delete(entry.key);
      history.set(entry.key, entry);
    }
    for (const entry of recent().slice(60)) history.delete(entry.key);
    removed = [];
    rememberDismissals();
    render();
    status.textContent = 'Se ha deshecho el borrado.';
    filter.querySelector('[aria-pressed="true"]').focus();
  });

  function addLive(entry) {
    if (!add(entry)) return;
    if (dialog.open) render();
    else setUnread(true);
  }

  function addServerNotice(entry) {
    if (String(entry.type ?? entry.Type).toLowerCase() !== 'error') return false;
    return add({
      id: entry.id ?? entry.Id,
      type: 'error',
      message: entry.message ?? entry.Message,
      timestamp: entry.timestamp ?? entry.Timestamp
    });
  }

  QP.on('notice_history', addLive);
  QP.on('notification', entry => {
    if (!addServerNotice(entry)) return;
    if (dialog.open) render();
    else setUnread(true);
  });
  QP.on('status_updated', status => {
    let changed = false;
    for (const entry of status.notifications || []) changed = addServerNotice(entry) || changed;
    if (changed) {
      if (dialog.open) render();
      else setUnread(true);
    }
  });
  opener.addEventListener('click', () => {
    setUnread(false);
    selected = 'all';
    render();
    dialog.showModal();
    list.scrollTop = 0;
  });
  for (const button of filters) button.addEventListener('click', () => {
    selected = button.value;
    render();
    list.scrollTop = 0;
  });
  dialog.addEventListener('close', () => {
    removed = [];
    status.textContent = '';
    if (QP.currentPage === 'dashboard') opener.focus({ preventScroll: true });
  });
  QP.on('view_changed', () => {
    if (QP.currentPage !== 'dashboard' && dialog.open) dialog.close();
  });
})();
