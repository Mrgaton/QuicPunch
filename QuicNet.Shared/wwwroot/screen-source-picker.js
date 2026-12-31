// Gallery of displays and windows, ours or of a contact. Resolves with the chosen source id, or 'cancel'.
// getSources gives { sources, initial, message }: a message stands for a source that cannot be chosen from here.
// With onStart the dialog stays open until it finishes; the text it returns, or its error, is shown there.
async function openNativeScreenSourcePicker({ title = '¿Qué quieres compartir?', action = 'Compartir', busy = action, waiting = 'Buscando pantallas y ventanas…',
  previews = true, initialSource, getSources, onSources, onSelection, setCancel, onStart }) {
  const byId = id => document.getElementById(id);
  const modal = byId('screenNativeCaptureModal'), gallery = byId('screenCaptureGallery'), search = byId('screenCaptureSearch');
  const status = byId('screenCaptureStatus'), start = byId('screenNativeCaptureStart'), problem = byId('screenCaptureError');
  const reload = byId('screenCaptureRefresh'), reloadLabel = previews ? 'Actualizar lista' : 'Actualizar pantallas';
  if (!modal || !gallery || !search) throw new Error('No se pudo abrir el selector de captura.');
  const parallel = 4, refreshMs = 2000;
  const cards = new Map(), queue = [], loading = new Map();
  let selected = initialSource, sources = [], message = '', sending = false, closed = false, listing = 0, refreshTimer = null;
  start.disabled = true; start.textContent = action; problem.textContent = '';
  QP.setText('screenNativeCaptureTitle', title);
  gallery.setAttribute('aria-label', previews ? 'Pantallas y ventanas' : 'Pantallas');
  byId('screenCaptureDisplays').hidden = previews;
  modal.toggleAttribute('data-remote', !previews);

  // --- Previews: a few at a time, and only of what is on screen ---
  const visible = new IntersectionObserver(entries => {
    for (const entry of entries) {
      const card = cards.get(entry.target.dataset.sourceId);
      if (!card) continue;
      card.visible = entry.isIntersecting;
      if (card.visible && !card.loaded) request(card);
    }
  }, { root: gallery.parentElement, rootMargin: '120px' });
  function request(card) {
    if (closed || card.failed || loading.has(card.id) || queue.includes(card)) return;
    queue.push(card); next();
  }
  function next() {
    while (!closed && loading.size < parallel && queue.length) {
      const card = queue.shift();
      if (cards.get(card.id) === card && card.visible) load(card);
    }
  }
  function load(card) {
    const image = new Image();
    const finish = success => {
      if (loading.get(card.id) !== cancel) return;
      cancel();
      if (success) {
        image.alt = ''; card.loaded = true;
        card.frame.replaceChildren(image);
      } else if (!card.loaded) {
        card.failed = true;
        card.frame.replaceChildren(QP.el('span', '', card.kind === 'window' ? 'Ventana minimizada o protegida' : 'Sin vista previa'));
      }
      next();
    };
    const deadline = setTimeout(() => finish(false), 8000);
    const cancel = () => { clearTimeout(deadline); image.onload = image.onerror = null; loading.delete(card.id); };
    loading.set(card.id, cancel);
    image.onload = () => finish(image.naturalWidth > 0);
    image.onerror = () => finish(false);
    image.src = '/api/voice/screen-share/preview?source=' + encodeURIComponent(card.id) + '&t=' + Date.now();
  }
  function scheduleRefresh() {
    clearTimeout(refreshTimer);
    refreshTimer = setTimeout(() => {
      if (!document.hidden && !modal.classList.contains('hidden')) for (const card of cards.values()) if (card.visible && card.loaded) request(card);
      scheduleRefresh();
    }, refreshMs);
  }
  function stopPreviews() {
    clearTimeout(refreshTimer); queue.length = 0; visible.disconnect();
    for (const cancel of [...loading.values()]) cancel();
  }

  // --- Gallery ---
  function select(id, focus = false) {
    selected = cards.has(id) ? id : null;
    for (const card of cards.values()) {
      const active = card.id === selected;
      card.button.setAttribute('aria-selected', String(active)); card.button.tabIndex = active ? 0 : -1;
      if (active && focus) { card.button.focus({ preventScroll: true }); card.button.scrollIntoView({ block: 'nearest' }); }
    }
    start.disabled = sending || reload.disabled || !selected && !message;
    onSelection?.(sources.find(source => source.Id === selected) || null);
  }
  function render() {
    const query = search.value.trim().toLocaleLowerCase();
    const matches = sources.filter(source => source.Name.toLocaleLowerCase().includes(query));
    stopPreviews(); cards.clear(); gallery.replaceChildren();
    for (const [title, kind] of [['Pantallas', 'display'], ['Ventanas', 'window']]) {
      const items = matches.filter(source => (source.Kind || 'display') === kind);
      if (!items.length) continue;
      const group = QP.el('div', 'capture-group'), grid = QP.el('div', 'capture-gallery');
      group.setAttribute('role', 'group'); group.setAttribute('aria-label', title);
      for (const source of items) {
        const size = source.Width ? `${source.Width}×${source.Height}` : '';
        const button = QP.el('button', 'capture-source-card'), frame = QP.el('span', 'capture-frame');
        if (!previews) frame.append(screenShape(source));
        button.type = 'button'; button.dataset.sourceId = source.Id; button.title = source.Name;
        button.setAttribute('role', 'option'); button.setAttribute('aria-label', [source.Name, size].filter(Boolean).join(' · '));
        const copy = QP.el('span', 'capture-copy');
        copy.append(QP.el('strong', '', source.Name), QP.el('small', '', size));
        button.append(frame, copy);
        button.onclick = () => select(source.Id);
        button.ondblclick = () => { select(source.Id); if (!start.disabled) start.click(); };
        cards.set(source.Id, { id: source.Id, kind, button, frame, visible: false, loaded: false, failed: false });
        grid.append(button); if (previews) visible.observe(button);
      }
      if (previews) group.append(QP.el('h3', '', title));
      group.append(grid); gallery.append(group);
    }
    search.hidden = !previews || !sources.length;
    status.textContent = matches.length ? '' : message ? message : query ? 'No hay nada con ese nombre.' : 'No se ha encontrado ninguna pantalla ni ventana.';
    select(cards.has(selected) ? selected : cards.keys().next().value);
    if (previews) scheduleRefresh();
  }
  // The screen of a contact is not looked at before it is shared: its shape and size tell one from another.
  function screenShape({ Width, Height, Id, Name }) {
    const shape = QP.el('span', 'capture-shape', Id === 'desktop' ? '' : Name.match(/\d+/)?.[0] || '');
    const ratio = Width > 0 && Height > 0 ? Width / Height : 16 / 9;
    shape.style.width = Math.min(80, 72 * ratio * 9 / 16) + '%';
    shape.style.height = Math.min(72, 80 / ratio * 16 / 9) + '%';
    return shape;
  }
  async function refresh() {
    const version = ++listing;
    reload.disabled = start.disabled = true;
    reload.textContent = 'Actualizando…';
    if (!sources.length) status.textContent = waiting;
    try {
      const data = await getSources();
      if (closed || version !== listing) return;
      sources = data.sources || []; message = data.message || ''; onSources?.(sources);
      if (!selected) selected = data.initial;
      // The primary display is the most common choice, before a desktop made of every monitor.
      if (!sources.some(source => source.Id === selected))
        selected = (sources.find(source => /principal/i.test(source.Name)) || sources.find(source => source.Kind !== 'window') || sources[0])?.Id;
      render();
      // The dialog opens on the empty gallery; the arrows continue from the selected source.
      if (document.activeElement === gallery && selected) select(selected, true);
    } catch (error) { if (!closed && version === listing) status.textContent = 'No se pudieron consultar las pantallas: ' + error.message; }
    finally {
      if (!closed && version === listing) {
        reload.textContent = reloadLabel;
        reload.disabled = false;
        start.disabled = sending || !cards.has(selected) && !message;
      }
    }
  }
  function neighbour(key) {
    const buttons = [...cards.values()].map(card => card.button), current = cards.get(selected)?.button;
    if (!current) return buttons[0];
    const index = buttons.indexOf(current);
    if (key === 'ArrowLeft' || key === 'ArrowRight') return buttons[index + (key === 'ArrowRight' ? 1 : -1)];
    const origin = current.getBoundingClientRect(), down = key === 'ArrowDown';
    return buttons.map(button => ({ button, rect: button.getBoundingClientRect() }))
      .filter(({ rect }) => down ? rect.top > origin.top + 2 : rect.top < origin.top - 2)
      .sort((a, b) => Math.abs(a.rect.top - origin.top) - Math.abs(b.rect.top - origin.top) || Math.abs(a.rect.left - origin.left) - Math.abs(b.rect.left - origin.left))[0]?.button;
  }

  modal.classList.remove('hidden');
  modal.querySelector('.modal-body').scrollTop = 0;
  onSelection?.(null);
  search.value = ''; search.hidden = !previews;
  return new Promise(resolve => {
    async function confirm() {
      if (sending || reload.disabled || !cards.has(selected) && !message) return;
      if (!onStart) { done(selected); return; }
      sending = reload.disabled = start.disabled = true; start.textContent = busy; problem.textContent = '';
      let failure;
      try {
        failure = await onStart(selected);
        if (!failure) { done(selected || 'start'); return; }
        await refresh();
      } catch (error) { failure = error.message; }
      if (closed) return;
      sending = reload.disabled = false; start.textContent = action; problem.textContent = failure;
      start.disabled = !selected && !message;
    }
    const actions = { screenNativeCaptureStart: confirm, screenNativeCaptureCancel: () => done('cancel'),
      screenCaptureRefresh: refresh };
    function keydown(event) {
      if (closed || modal.classList.contains('hidden') || event.isComposing || !modal.contains(event.target)) return;
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); done('cancel'); return; }
      const browsing = event.target === search || gallery.contains(event.target);
      if (!browsing || event.ctrlKey || event.metaKey || event.altKey) return;
      // Typing on a source searches, without a keyboard covering the gallery on a phone.
      if (event.key.length === 1 && event.key !== ' ' && event.target !== search) { search.focus(); return; }
      if (event.key === 'Enter' && selected && !start.disabled) { event.preventDefault(); event.stopPropagation(); void confirm(); }
      if (['ArrowUp', 'ArrowDown'].includes(event.key) || gallery.contains(event.target) && ['ArrowLeft', 'ArrowRight'].includes(event.key)) {
        event.preventDefault(); event.stopPropagation();
        const target = neighbour(event.key);
        if (target) select(target.dataset.sourceId, true);
      }
    }
    function done(choice) {
      if (closed) return;
      closed = true; setCancel(null);
      stopPreviews(); cards.clear(); gallery.replaceChildren(); modal.classList.add('hidden');
      document.removeEventListener('keydown', keydown, true);
      search.oninput = null;
      for (const id of Object.keys(actions)) byId(id).onclick = null;
      resolve(choice);
    }
    setCancel(automatic => {
      if (automatic && sending) return false;
      done('cancel');
      return true;
    });
    document.addEventListener('keydown', keydown, true);
    search.oninput = render;
    for (const [id, action] of Object.entries(actions)) byId(id).onclick = action;
    void refresh();
  });
}
