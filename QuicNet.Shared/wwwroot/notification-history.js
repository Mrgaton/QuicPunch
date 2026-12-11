(() => {
  const opener = document.getElementById('openNotificationHistory');
  const dialog = document.getElementById('notificationHistory');
  const filter = document.getElementById('notificationHistoryFilter');
  const list = document.getElementById('notificationHistoryList');
  const empty = document.getElementById('notificationHistoryEmpty');
  const history = new Map();
  const dateFormat = new Intl.DateTimeFormat(document.documentElement.lang, {
    day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', second: '2-digit'
  });

  function recent() {
    return [...history.values()].sort((left, right) => right.timestamp - left.timestamp || right.sequence - left.sequence);
  }

  let sequence = 0;
  function setUnread(unread) {
    opener.toggleAttribute('data-unread', unread);
    if (unread) opener.setAttribute('aria-description', 'Hay novedades');
    else opener.removeAttribute('aria-description');
  }

  function add({id, type, message, timestamp}) {
    if (typeof message !== 'string' || !message.trim() || (id && history.has(id))) return false;
    const key = id || sequence + 1;
    const date = Date.parse(timestamp);
    history.set(key, {
      key, message: message.slice(0, 2048),
      kind: String(type).toLowerCase() === 'error' ? 'error' : 'notice',
      timestamp: Number.isFinite(date) ? date : Date.now(),
      sequence: ++sequence
    });
    if (history.size > 60) history.delete(recent().at(-1).key);
    return true;
  }

  function render() {
    const entries = recent().filter(entry => filter.value === 'all' || entry.kind === filter.value);
    empty.hidden = entries.length !== 0;
    empty.textContent = {
      all: 'Todavía no hay notificaciones.',
      error: 'No hay errores recientes.',
      notice: 'No hay avisos recientes.'
    }[filter.value];
    list.replaceChildren(...entries.map(entry => {
      const item = QP.el('li');
      item.dataset.kind = entry.kind;
      const meta = QP.el('div');
      const date = new Date(entry.timestamp);
      const time = QP.el('time', '', dateFormat.format(date));
      time.dateTime = date.toISOString();
      meta.append(QP.el('strong', '', entry.kind === 'error' ? 'Error' : 'Aviso'), time);
      item.append(meta, QP.el('p', '', entry.message));
      return item;
    }));
  }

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
    render();
    dialog.showModal();
  });
  filter.addEventListener('change', render);
  dialog.addEventListener('close', () => {
    if (QP.currentPage === 'dashboard') opener.focus({ preventScroll: true });
  });
  QP.on('view_changed', () => {
    if (QP.currentPage !== 'dashboard' && dialog.open) dialog.close();
  });
})();
