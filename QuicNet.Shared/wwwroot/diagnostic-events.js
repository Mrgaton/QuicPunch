document.addEventListener('DOMContentLoaded', () => {
  const get = id => document.getElementById(id);
  const box = get('logs'), search = get('logSearch'), category = get('logCategory'), files = get('logFile');
  const levels = { error: 'Error', warn: 'Aviso', info: 'Info' };
  const names = new Map([...category.options].map(option => [option.value, option.text]));
  const levelButtons = [...document.querySelectorAll('.log-levels button')];
  let live = [], snapshot = null, cleared = null, previous = [], sequence = 0;
  const selectedLevels = new Set();
  let history = false, page = [], cursors = [], older = null, archiveKeys = [], archiveLabel = '';
  let showAll = false, pending = 0;
  let request, timer, notice = '', busy = false;

  function parse(raw) {
    const header = /^\[([\d:.]+)\] \[#([\w-]+)\] \[(error|warn|info)\/(\w+)\] /.exec(raw);
    if (header) return {raw, time:header[1], id:header[2], level:header[3], category:header[4], message:raw.slice(header[0].length)};
    // Older status snapshots can have a second, more precise, timestamp.
    const stamp = /^\[([\d:.]+)\] (?:\[([\d:.]+)\] )?/.exec(raw);
    const message = raw.slice(stamp?.[0].length || 0);
    return {raw, time:stamp?.[2] || stamp?.[1] || '—', id:'local-' + ++sequence, message,
      level:/^\[(WEB )?ERROR\]/i.test(message) ? 'error' : /^\[(WEB )?WARN/i.test(message) ? 'warn' : 'info',
      category:/HELLO|DISCOVERY|NOSTR/i.test(message) ? 'discovery' : /STUN/i.test(message) ? 'stun' : 'system'};
  }

  function terms() {
    // Same literal grammar as DiagnosticLogs.SearchTerm, including pasted typographic quotes.
    const normalized = search.value.replace(/[“”«»]/g, '"');
    const included = [], excluded = [];
    for (const match of normalized.matchAll(/-?(?:"([^"]*)"|[^\s"]+)/g)) {
      const negative = match[0].startsWith('-') && match[0].length > 1;
      const word = match[1] ?? (negative ? match[0].slice(1) : match[0]);
      if (word) (negative ? excluded : included).push(word.toLowerCase());
    }
    return {included, excluded, normalized};
  }

  function highlight(node, text, words) {
    if (!words.length) { node.textContent = text; return; }
    const pattern = new RegExp(words.map(word => word.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|'), 'ig');
    let offset = 0;
    for (const match of text.matchAll(pattern)) {
      node.append(text.slice(offset, match.index), QP.el('mark', '', match[0]));
      offset = match.index + match[0].length;
    }
    node.append(text.slice(offset));
  }

  function rowFor(event, words) {
    const row = QP.el('details', 'log-row');
    row.dataset.level = event.level;
    row.dataset.id = event.id;
    const summary = QP.el('summary');
    const text = QP.el('span', 'log-message');
    const lines = event.message.split('\n');
    const hit = words.length ? lines.findIndex(line => words.some(word => line.toLowerCase().includes(word))) : -1;
    const headline = hit > 0 ? '… ' + lines[hit].trim() : lines[0];
    highlight(text, words.length ? headline : headline.replace(/^\[(?:ERROR|WARN|INFO)\]\s*/i, ''), words);
    const time = QP.el('time'), id = QP.el('code', 'log-id');
    highlight(time, event.time, words);
    highlight(id, '#' + event.id, words);
    summary.append(time, QP.el('span', 'log-severity', levels[event.level]),
      QP.el('span', 'log-group', names.get(event.category) || 'Otros'), text, id);
    row.append(summary);
    row.addEventListener('toggle', () => {
      if (!row.open || !row.isConnected) return;
      if (!history && !snapshot) pause();
      if (row.children.length === 1) {
        const body = QP.el('div', 'log-detail'), full = QP.el('pre');
        highlight(full, event.message, words);
        body.append(full, QP.button('Copiar ID', 'sm ghost', () => QP.copy(event.id)),
          QP.button('Copiar evento', 'sm', () => QP.copy(event.raw)));
        row.append(body);
      }
      const bounds = row.getBoundingClientRect(), viewport = box.getBoundingClientRect();
      if (bounds.bottom > viewport.bottom) box.scrollTop += Math.min(bounds.top - viewport.top, bounds.bottom - viewport.bottom);
    });
    return row;
  }

  function render(reset = false) {
    const {included:words, excluded} = terms();
    const filtered = Boolean(words.length || excluded.length || selectedLevels.size || category.value);
    get('logDiscovery').setAttribute('aria-pressed', String(category.value === 'discovery'));
    get('logReset').hidden = !filtered;
    for (const button of levelButtons) button.setAttribute('aria-pressed', String(button.dataset.level ? selectedLevels.has(button.dataset.level) : !selectedLevels.size));
    get('logLive').setAttribute('aria-pressed', String(!history));
    get('logHistory').setAttribute('aria-pressed', String(history));
    get('logArchive').hidden = !history;
    get('logPause').parentElement.hidden = history;
    get('logPause').textContent = snapshot ? 'Reanudar' : 'Pausar';
    get('logStop').hidden = !history || !busy;
    get('logRefresh').hidden = busy;
    get('logRestore').hidden = history || !cleared;
    get('logOlder').parentElement.hidden = !history || busy || (!older && cursors.length <= 1);
    get('logOlder').disabled = !older;
    get('logNewer').disabled = cursors.length <= 1;
    const data = history ? page : snapshot || live;
    const first = !history && cleared ? data.findIndex(e => e.id === cleared) + 1 : 0;
    const matches = history ? page : data.slice(first).filter(e => {
      if ((selectedLevels.size && !selectedLevels.has(e.level)) || (category.value && e.category !== category.value)) return false;
      const raw = e.id.startsWith('local-') ? '#' + e.id + ' ' + e.raw.toLowerCase() : e.raw.toLowerCase();
      return words.every(word => raw.includes(word)) && excluded.every(word => !raw.includes(word));
    });
    const visible = showAll ? matches : matches.slice(-150);
    get('logShowAll').hidden = history || matches.length <= visible.length;
    const status = history ? [archiveLabel || 'Historial', 'Página ' + cursors.length].join(' · ') :
      snapshot ? 'En pausa' + (pending ? ' · ' + pending + ' nuevos' : '') : 'En directo';
    const count = visible.length < matches.length ? 'Últimos ' + visible.length + ' de ' + matches.length :
      visible.length + (visible.length === 1 ? ' evento' : ' eventos');
    const label = busy ? 'Buscando en el historial…' : status + ' · ' + count;
    if (get('logCount').textContent !== label) get('logCount').textContent = label;
    box.setAttribute('aria-busy', String(busy));
    if (!visible.length) {
      const empty = busy ? 'Buscando eventos…' : notice || (filtered ? 'No hay coincidencias. Prueba con otros filtros.' :
        history ? 'No hay eventos en este archivo.' : cleared ? 'Vista limpia. Los archivos siguen intactos.' : 'Aún no hay eventos.');
      const message = QP.el('p', 'diagnostics-empty', empty);
      if (filtered && !history && !cleared) {
        message.append(QP.button('Buscar en el historial', 'sm ghost', () => get('logHistory').click()));
      }
      box.replaceChildren(message);
      return;
    }
    const keep = new Map(reset ? [] : [...box.children].map(node => [node.dataset.id, node]));
    const ids = new Set(visible.map(e => e.id));
    for (const node of [...box.children]) if (reset || !ids.has(node.dataset.id)) node.remove();
    for (const event of visible) if (!keep.has(event.id)) box.append(rowFor(event, words));
    if (!snapshot || history || reset) box.scrollTop = box.scrollHeight;
  }

  function pause() {
    snapshot = live.slice();
    pending = 0;
    get('logPause').textContent = 'Reanudar';
    get('logCount').textContent = get('logCount').textContent.replace('En directo', 'En pausa');
  }
  box.addEventListener('scroll', () => {
    if (!history && !snapshot && box.clientHeight && box.scrollHeight - box.scrollTop - box.clientHeight > 48) pause();
  });
  get('logPause').onclick = () => {
    if (!snapshot) pause();
    else { snapshot = null; showAll = false; render(true); }
  };
  get('clearLogsBtn').onclick = () => {
    cleared = live.at(-1)?.id || null;
    showAll = false;
    snapshot = null;
    render(true);
  };
  get('logRestore').onclick = () => { cleared = null; render(true); };

  function update(lines) {
    let overlap = Math.min(previous.length, lines.length);
    while (overlap && !previous.slice(-overlap).every((line, i) => line === lines[i])) overlap--;
    if (overlap === lines.length && previous.length) return;
    previous = lines.slice();
    live = live.concat(lines.slice(overlap).map(parse)).slice(-500);
    if (snapshot) pending += lines.length - overlap;
    if (!history && box.getClientRects().length) {
      if (!snapshot) render();
      else get('logCount').textContent = 'En pausa · ' + (pending === 1 ? '1 nuevo' : pending + ' nuevos');
    }
  }
  function showRecent(options = {}) {
    cancel();
    history = false;
    snapshot = cleared = null;
    selectedLevels.clear();
    showAll = false;
    category.value = options.category || '';
    search.value = options.search || '';
    notice = '';
    render(true);
  }
  window.DiagnosticEvents = {update, showRecent};
  new ResizeObserver(() => {
    if (box.clientWidth && !history && !snapshot) render();
  }).observe(box);

  function cancel() {
    clearTimeout(timer);
    request?.abort();
    request = null;
    busy = false;
  }
  function firstPage() {
    cursors = [{index: 0, before: 0}];
    archiveLabel = '';
  }

  async function load(refresh = false) {
    cancel();
    const controller = request = new AbortController();
    const query = body => QP.api('/api/diagnostics/history', {method:'POST', headers:{'Content-Type':'application/json'},
      signal:controller.signal, body:JSON.stringify(body)});
    busy = true;
    notice = '';
    page = [];
    older = null;
    render(true);
    try {
      if (refresh) {
        const list = await query({});
        if (request !== controller) return;
        const prior = files.value;
        archiveKeys = list.files || [];
        const options = archiveKeys.map(key => {
          const [date, part] = key.split('_');
          const label = date.split('-').reverse().join('/') + (part ? ' · Parte ' + (Number(part) + 1) : '');
          return new Option(label, key);
        });
        if (options.length > 1) options.unshift(new Option('Todas las fechas', '*'));
        files.disabled = !options.length;
        files.replaceChildren(...(options.length ? options : [new Option('Sin archivos', '')]));
        if ([...files.options].some(o => prior && o.value === prior)) files.value = prior;
        notice = list.notice || (options.length ? '' : 'Todavía no hay archivos de registro en este equipo.');
      }
      if (!files.value) return;
      const keys = files.value === '*' ? archiveKeys : [files.value];
      const cursor = cursors.at(-1);
      const filters = {level:[...selectedLevels].join(','), category:category.value, search:terms().normalized.trim()};
      // One matching file per page. Bound each scan and let the reader continue on demand.
      for (let i = cursor.index; i < keys.length; i++) {
        const file = keys[i], before = i === cursor.index ? cursor.before : 0;
        archiveLabel = [...files.options].find(option => option.value === file)?.text || file;
        get('logCount').textContent = 'Buscando en ' + archiveLabel + '…';
        older = null;
        const result = await query({file, before, ...filters});
        if (request !== controller) return;
        page = result.entries.map(parse);
        older = result.before ? {index:i, before:result.before} : i + 1 < keys.length ? {index:i + 1, before:0} : null;
        notice = result.notice || '';
        if (page.length || notice || !older) break;
        if (i - cursor.index >= 7) {
          notice = 'Sin coincidencias en estos archivos. Pulsa Anteriores para seguir buscando.';
          break;
        }
      }
    } catch (error) {
      if (request === controller) notice = 'No se pudo cargar el historial. Pulsa Actualizar para reintentar.';
    } finally {
      if (request === controller) { busy = false; render(true); }
    }
  }

  function filter(delay = 0) {
    cancel();
    firstPage();
    if (!history) { render(true); return; }
    if (!files.value) { load(true); return; }
    if (!delay) { load(); return; }
    busy = true;
    older = null;
    page = [];
    render(true);
    timer = setTimeout(load, delay);
  }
  get('logLive').onclick = () => {
    cancel();
    history = false;
    notice = '';
    snapshot = null;
    render(true);
  };
  get('logHistory').onclick = () => {
    history = true;
    firstPage();
    load(true);
  };
  get('logRefresh').onclick = () => { firstPage(); load(true); };
  get('logStop').onclick = () => {
    cancel();
    notice = 'Búsqueda detenida. Pulsa Actualizar para volver a buscar.';
    render(true);
    get('logRefresh').focus();
  };
  get('logShowAll').onclick = () => {
    showAll = true;
    if (!snapshot) pause();
    render(true);
    box.scrollTop = 0;
    box.focus();
  };
  get('logDiscovery').onclick = () => {
    category.value = category.value === 'discovery' ? '' : 'discovery';
    filter();
  };
  get('logOlder').onclick = () => { cursors.push(older); load(); };
  get('logNewer').onclick = () => { cursors.pop(); load(); };
  search.oninput = () => filter(350);
  search.onkeydown = e => { if (e.key === 'Enter' && history) filter(); };
  files.onchange = category.onchange = () => filter();
  for (const button of levelButtons) button.onclick = () => {
    const value = button.dataset.level;
    if (!value) selectedLevels.clear();
    else if (!selectedLevels.delete(value)) selectedLevels.add(value);
    if (selectedLevels.size === Object.keys(levels).length) selectedLevels.clear();
    filter();
  };
  get('logReset').onclick = () => {
    selectedLevels.clear();
    category.value = search.value = '';
    filter();
    search.focus();
  };
});
