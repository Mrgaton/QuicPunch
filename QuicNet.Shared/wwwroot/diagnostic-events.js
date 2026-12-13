document.addEventListener('DOMContentLoaded', () => {
  const get = id => document.getElementById(id);
  const box = get('logs'), search = get('logSearch'), category = get('logCategory'), files = get('logFile');
  const levels = { error: 'Error', warn: 'Aviso', info: 'Info' };
  const names = new Map([...category.options].map(option => [option.value, option.text]));
  const levelButtons = [...document.querySelectorAll('.log-levels button')];
  let live = [], snapshot = null, cleared = null, previous = [], sequence = 0;
  let history = false, level = '', page = [], cursors = [0], older = 0;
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

  function terms() { return search.value.trim().toLowerCase().split(/\s+/).filter(Boolean); }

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
    const headline = event.message.split('\n', 1)[0];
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
    const words = terms();
    const filtered = Boolean(words.length || level || category.value);
    get('logReset').hidden = !filtered;
    for (const button of levelButtons) button.setAttribute('aria-pressed', String(button.dataset.level === level));
    get('logLive').setAttribute('aria-pressed', String(!history));
    get('logHistory').setAttribute('aria-pressed', String(history));
    get('logArchive').hidden = !history;
    get('logPause').parentElement.hidden = history;
    get('logPause').textContent = snapshot ? 'Reanudar' : 'Pausar';
    get('logRestore').hidden = history || !cleared;
    get('logOlder').parentElement.hidden = !history || busy || (!older && cursors.length === 1);
    get('logOlder').disabled = !older;
    get('logNewer').disabled = cursors.length === 1;
    const data = history ? page : snapshot || live;
    const first = !history && cleared ? data.findIndex(e => e.id === cleared) + 1 : 0;
    const matches = history ? page : data.slice(first).filter(e =>
      (!level || e.level === level) && (!category.value || e.category === category.value) &&
      words.every(word => e.raw.toLowerCase().includes(word)));
    const visible = matches.slice(-150);
    const status = history ? 'Historial · Página ' + cursors.length : snapshot ? 'En pausa' : 'En directo';
    const count = visible.length < matches.length ? 'Últimos ' + visible.length + ' de ' + matches.length :
      visible.length + (visible.length === 1 ? ' evento' : ' eventos');
    const label = busy ? 'Leyendo el historial…' : status + ' · ' + count;
    if (get('logCount').textContent !== label) get('logCount').textContent = label;
    box.setAttribute('aria-busy', String(busy));
    if (!visible.length) {
      const empty = busy ? 'Buscando eventos…' : notice || (filtered ? 'No hay coincidencias. Prueba con otros filtros.' :
        history ? 'No hay eventos en este archivo.' : cleared ? 'Vista limpia. Los archivos siguen intactos.' : 'Aún no hay eventos.');
      box.replaceChildren(QP.el('p', 'diagnostics-empty', empty));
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
    get('logPause').textContent = 'Reanudar';
    get('logCount').textContent = get('logCount').textContent.replace('En directo', 'En pausa');
  }
  box.addEventListener('scroll', () => {
    if (!history && !snapshot && box.clientHeight && box.scrollHeight - box.scrollTop - box.clientHeight > 48) pause();
  });
  get('logPause').onclick = () => {
    if (!snapshot) pause();
    else { snapshot = null; render(true); }
  };
  get('clearLogsBtn').onclick = () => {
    cleared = live.at(-1)?.id || null;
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
    if (!history && !snapshot && box.getClientRects().length) render();
  }
  function showRecent() {
    cancel();
    history = false;
    snapshot = cleared = null;
    category.value = search.value = level = notice = '';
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
  async function load(refresh = false) {
    cancel();
    const controller = request = new AbortController();
    const query = body => QP.api('/api/diagnostics/history', {method:'POST', headers:{'Content-Type':'application/json'},
      signal:controller.signal, body:JSON.stringify(body)});
    busy = true;
    notice = '';
    page = [];
    older = 0;
    render(true);
    try {
      if (refresh) {
        const list = await query({});
        if (request !== controller) return;
        const prior = files.value;
        const options = (list.files || []).map(key => {
          const [date, part] = key.split('_');
          const label = date.split('-').reverse().join('/') + (part ? ' · Parte ' + (Number(part) + 1) : '');
          return new Option(label, key);
        });
        files.disabled = !options.length;
        files.replaceChildren(...(options.length ? options : [new Option('Sin archivos', '')]));
        if (prior && list.files?.includes(prior)) files.value = prior;
        notice = list.notice || (options.length ? '' : 'Todavía no hay archivos de registro en este equipo.');
      }
      if (!files.value) return;
      const result = await query({file:files.value, before:cursors.at(-1), level, category:category.value, search:terms().join(' ')});
      if (request !== controller) return;
      page = result.entries.map(parse);
      older = result.before;
      notice = result.notice || '';
    } catch (error) {
      if (request === controller) notice = 'No se pudo cargar el historial. Pulsa Actualizar para reintentar.';
    } finally {
      if (request === controller) { busy = false; render(true); }
    }
  }

  function filter(delay = 0) {
    cancel();
    cursors = [0];
    if (!history) { render(true); return; }
    if (!files.value) { load(true); return; }
    if (!delay) { load(); return; }
    busy = true;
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
    cursors = [0];
    load(true);
  };
  get('logRefresh').onclick = () => { cursors = [0]; load(true); };
  get('logOlder').onclick = () => { cursors.push(older); load(); };
  get('logNewer').onclick = () => { cursors.pop(); load(); };
  search.oninput = () => filter(350);
  search.onkeydown = e => { if (e.key === 'Enter' && history) filter(); };
  files.onchange = category.onchange = () => filter();
  for (const button of levelButtons) button.onclick = () => {
    level = level === button.dataset.level ? '' : button.dataset.level;
    filter();
  };
  get('logReset').onclick = () => {
    category.value = search.value = level = '';
    filter();
    search.focus();
  };
});
